using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class OpaquePrepass
	{
		internal static class Native
		{
			// Use the same normal, roughness and reverse-Z depth clears as KSA.
			internal static readonly Action<CommandBuffer, PrePassData> BeginRendering =
				(AccessTools.DeclaredMethod(typeof(PrePassRenderer), "BeginRendering", [typeof(CommandBuffer), typeof(PrePassData)])
					?? throw new MissingMethodException(typeof(PrePassRenderer).FullName, "BeginRendering"))
					.CreateDelegate<Action<CommandBuffer, PrePassData>>();
		}

		private sealed class EyeResources : IDisposable
		{
			internal readonly PrePassData Prepass;
			internal readonly AmbientOcclusionPass Occlusion;

			internal EyeResources(PrePassData prepass)
			{
				Prepass = prepass;
				try { Occlusion = new(prepass); }
				catch
				{
					prepass.Dispose();
					throw;
				}
			}

			public void Dispose()
			{
				try { Occlusion.Dispose(); }
				finally { Prepass.Dispose(); }
			}
		}

		private Renderer? renderer;
		private PrePassRenderer? owner;
		private MultiRenderTarget? template;
		private (EyeResources Left, EyeResources Right)? eyes;
		private GameSettings.AmbientOcclusionQuality aoQuality;
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => eyes.HasValue;

		internal void Prepare(Renderer currentRenderer, IViewport? left, IViewport? right)
		{
			preparedFrame = null;
			if (!GameSettings.ShowAmbientOcclusion())
			{
				if (HasResources || failed) ReleaseWhenIdle();
				return;
			}

			if (failed || left == null || right == null ||
				Program.Instance.PrePassRenderer is not { OpaquePrePassData.Target: { } source } currentOwner ||
				PartModelRenderer.PrePassData.Pipeline.VkHandle == 0 || PartModelRenderer.PrePassData.PipelineDynamic.VkHandle == 0)
				return;

			var leftSize = left.Size;
			var rightSize = right.Size;
			var samples = source.Samples;
			var quality = GameSettings.Current.Graphics.AmbientOcclusionQuality;
			if (leftSize.X <= 0 || leftSize.Y <= 0 || rightSize.X <= 0 || rightSize.Y <= 0) return;

			if (eyes is not { } pair || !ReferenceEquals(renderer, currentRenderer) || !ReferenceEquals(owner, currentOwner) ||
				!ReferenceEquals(template, source) || aoQuality != quality ||
				!Matches(pair.Left.Prepass.Target, leftSize, samples) || !Matches(pair.Right.Prepass.Target, rightSize, samples))
			{
				try
				{
					ReleaseWhenIdle();
					eyes = CreateTargets(currentRenderer, source, samples, leftSize, rightSize);
					renderer = currentRenderer;
					owner = currentOwner;
					template = source;
					aoQuality = quality;
				}
				catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
				{
					failed = true;
					Logger.error($"XR prepass and ambient occlusion resources could not be prepared. {error}");
					return;
				}
			}

			preparedFrame = Program.FrameNumber;
		}

		private static (EyeResources Left, EyeResources Right) CreateTargets(Renderer renderer, MultiRenderTarget source,
			VkSampleCountFlags samples, int2 leftSize, int2 rightSize)
		{
			if (source.ColorImage is not [{ } normals, { } roughness] || source.DepthImage is not { } depth)
				throw new InvalidOperationException("KSA's opaque prepass needs normal, roughness and depth images.");

			VkFormat[] formats = [normals.Format, roughness.Format];
			var left = Create("XR Left opaque prepass", leftSize);
			try { return (left, Create("XR Right opaque prepass", rightSize)); }
			catch
			{
				left.Dispose();
				throw;
			}

			// PrePassData.Build would allocate at the window extent. Only the
			// formats and sample count come from KSA's desktop pipeline target.
			EyeResources Create(string name, int2 size) => new(new PrePassData(name)
			{
				Target = new MultiRenderTarget(renderer, name, new VkExtent2D(size.X, size.Y), formats,
					depth.Format, 1, samples, inPreserveMultisampleAttachments: true)
			});
		}

		private static bool Matches(MultiRenderTarget target, int2 size, VkSampleCountFlags samples)
		{
			var extent = target.Extent;
			return extent.Width == size.X && extent.Height == size.Y && target.Samples == samples;
		}

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (preparedFrame != Program.FrameNumber || eyes is not { } pair ||
				!xr.TryGetStereoEye(viewport, out int eye, out _) || !ReferenceEquals(Program.RenderedViewport, viewport) ||
				(uint)frameIndex >= (uint)renderer!.MaxFramesInFlight)
				return;

			var resources = eye == 0 ? pair.Left : pair.Right;
			var data = resources.Prepass;
			var size = viewport.Size;
			if (!ReferenceEquals(template, owner!.OpaquePrePassData.Target) || !Matches(data.Target, size, template!.Samples) ||
				(Program.CompositeViewportSizeOverride is { } viewportOverride && viewportOverride != size)) return;

			ref var camera = ref GlobalShaderBindings.CameraData(viewport.ShaderSlot);
			Native.BeginRendering(commandBuffer, data);
			try { DrawOpaqueGeometry(commandBuffer, viewport, frameIndex, camera); }
			finally { data.Target.EndRendering(commandBuffer); }
			resources.Occlusion.Render(commandBuffer, camera);
		}

		internal VkDescriptorSet GetAmbientOcclusionSet(int eye) =>
			preparedFrame == Program.FrameNumber && eyes is { } pair
				? (eye == 0 ? pair.Left : pair.Right).Occlusion.GetSamplingSet()
				: default;

		private static void DrawOpaqueGeometry(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, in UboCameraData camera)
		{
			var terrain = viewport.HasAny(ViewportOptionFlags.RenderTerrain) ? Program.GetPlanetRenderer() : null;
			if (terrain != null)
			{
				var viewData = terrain.ViewportData(viewport);
				bool renderedInPrePass = viewData.RenderedInPrePass;
				// The color pass can use depth-equal only when terrain has written
				// to its depth attachment. This draw writes to the eye prepass target.
				try { terrain.RenderPrePass(commandBuffer, viewport, frameIndex); }
				finally { viewData.RenderedInPrePass = renderedInPrePass; }
			}

			if (viewport.HasAny(ViewportOptionFlags.RenderPartModels))
				PartModelRenderer.PrePassData.WriteCommands(commandBuffer, viewport, frameIndex);
			StaticObjectRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);
			GenericMeshRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);
			SplineRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);

			if (Program.Instance.SuperMeshRenderSystem is { } meshes)
			{
				meshes.SetCamMatrices(camera.View, camera.Projection);
				meshes.RenderOpaquePrePass(viewport, commandBuffer);
			}
			terrain?.RenderClutterDepthNormalPrePass(commandBuffer, viewport, frameIndex);
		}

		internal void ReleaseWhenIdle()
		{
			if (HasResources) renderer!.Device.WaitIdle();
			Clear();
		}

		// Program.Dispose waits for the device before disposing its prepass renderer.
		internal void Release(PrePassRenderer disposed)
		{
			if (ReferenceEquals(owner, disposed)) Clear();
		}

		internal void Clear()
		{
			var released = eyes;
			eyes = null;
			renderer = null;
			owner = null;
			template = null;
			preparedFrame = null;
			failed = false;
			if (released is { } pair)
			{
				try { pair.Left.Dispose(); }
				finally { pair.Right.Dispose(); }
			}
		}
	}

	internal static class OpaquePrepassPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.opaquePrepass");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(OpaquePrepass.Native).TypeHandle);
				var render = AccessTools.DeclaredMethod(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					?? throw new MissingMethodException(typeof(Program).FullName, "RenderViewport");
				harmony.Patch(render, transpiler: Hook(nameof(InsertPrepass)));
				harmony.Patch(AccessTools.DeclaredMethod(typeof(PrePassRenderer), nameof(PrePassRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR opaque prepass patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(OpaquePrepassPatches), name));

		private static void Release(PrePassRenderer __instance) => ModInit.openxr?.ScenePrepass.Release(__instance);

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (AmbientOcclusionPatches.Installed && ModInit.openxr is { } xr) xr.ScenePrepass.Record(xr, commandBuffer, viewport, frameIndex);
		}

		private static IEnumerable<CodeInstruction> InsertPrepass(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var transition = AccessTools.DeclaredMethod(typeof(AtmosphereRenderer), nameof(AtmosphereRenderer.TransitionLuts),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo)]);
			int index = Enumerable.Range(1, codes.Count - 2).SingleOrDefault(i => codes[i - 1].Calls(transition) &&
				codes[i].IsLdarg(2) && codes[i + 1].LoadsConstant((long)ViewportOptionFlags.RenderTerrain));
			if (index == 0)
				throw new InvalidOperationException("Expected the LUT transition before the secondary viewport's terrain depth gate.");

			// Record in the native eye command buffer, before either the optional
			// clutter depth pass or the opaque color pass begins rendering.
			var first = new CodeInstruction(OpCodes.Ldarg_1);
			first.labels.AddRange(codes[index].labels);
			first.blocks.AddRange(codes[index].blocks);
			codes[index].labels.Clear();
			codes[index].blocks.Clear();
			codes.InsertRange(index, [first, new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
				new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OpaquePrepassPatches), nameof(Record)))]);
			return codes;
		}
	}
}
