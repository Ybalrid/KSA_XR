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
	internal sealed class OpaquePartPrepass
	{
		internal static class Native
		{
			// Use the same normal, roughness and reverse-Z depth clears as KSA.
			internal static readonly Action<CommandBuffer, PrePassData> BeginRendering =
				(AccessTools.DeclaredMethod(typeof(PrePassRenderer), "BeginRendering", [typeof(CommandBuffer), typeof(PrePassData)])
					?? throw new MissingMethodException(typeof(PrePassRenderer).FullName, "BeginRendering"))
					.CreateDelegate<Action<CommandBuffer, PrePassData>>();
		}

		private Renderer? renderer;
		private PrePassRenderer? owner;
		private MultiRenderTarget? template;
		private (PrePassData Left, PrePassData Right)? eyes;
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => eyes.HasValue;

		internal void Prepare(Renderer currentRenderer, IViewport? left, IViewport? right)
		{
			preparedFrame = null;
			if (failed || left == null || right == null ||
				Program.Instance.PrePassRenderer is not { OpaquePrePassData.Target: { } source } currentOwner ||
				PartModelRenderer.PrePassData.Pipeline.VkHandle == 0 || PartModelRenderer.PrePassData.PipelineDynamic.VkHandle == 0)
				return;

			var leftSize = left.Size;
			var rightSize = right.Size;
			var samples = source.Samples;
			if (leftSize.X <= 0 || leftSize.Y <= 0 || rightSize.X <= 0 || rightSize.Y <= 0) return;

			if (eyes is not { } pair || !ReferenceEquals(renderer, currentRenderer) || !ReferenceEquals(owner, currentOwner) ||
				!ReferenceEquals(template, source) ||
				!Matches(pair.Left.Target, leftSize, samples) || !Matches(pair.Right.Target, rightSize, samples))
			{
				try
				{
					ReleaseWhenIdle();
					eyes = CreateTargets(currentRenderer, source, samples, leftSize, rightSize);
					renderer = currentRenderer;
					owner = currentOwner;
					template = source;
				}
				catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
				{
					failed = true;
					Logger.error($"XR opaque part prepass targets could not be prepared. {error}");
					return;
				}
			}

			preparedFrame = Program.FrameNumber;
		}

		private static (PrePassData Left, PrePassData Right) CreateTargets(Renderer renderer, MultiRenderTarget source,
			VkSampleCountFlags samples, int2 leftSize, int2 rightSize)
		{
			if (source.ColorImage is not [{ } normals, { } roughness] || source.DepthImage is not { } depth)
				throw new InvalidOperationException("KSA's opaque prepass needs normal, roughness and depth images.");

			VkFormat[] formats = [normals.Format, roughness.Format];
			var left = Create("XR Left opaque part prepass", leftSize);
			try { return (left, Create("XR Right opaque part prepass", rightSize)); }
			catch
			{
				left.Dispose();
				throw;
			}

			// PrePassData.Build would allocate at the window extent. Only the
			// formats and sample count come from KSA's desktop pipeline target.
			PrePassData Create(string name, int2 size) => new(name)
			{
				Target = new MultiRenderTarget(renderer, name, new VkExtent2D(size.X, size.Y), formats,
					depth.Format, 1, samples, inPreserveMultisampleAttachments: true)
			};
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
				!viewport.HasAny(ViewportOptionFlags.RenderPartModels) || (uint)frameIndex >= (uint)renderer!.MaxFramesInFlight)
				return;

			var data = eye == 0 ? pair.Left : pair.Right;
			var size = viewport.Size;
			if (!ReferenceEquals(template, owner!.OpaquePrePassData.Target) || !Matches(data.Target, size, template!.Samples) ||
				(Program.CompositeViewportSizeOverride is { } viewportOverride && viewportOverride != size)) return;

			Native.BeginRendering(commandBuffer, data);
			try
			{
				// Both pipelines use dynamic viewport/scissor. The native draw sets them
				// from RenderedViewport and binds that view's shader slot and part data.
				PartModelRenderer.PrePassData.WriteCommands(commandBuffer, viewport, frameIndex);
			}
			finally { data.Target.EndRendering(commandBuffer); }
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
			if (eyes is { } pair)
			{
				pair.Left.Dispose();
				pair.Right.Dispose();
			}
			eyes = null;
			renderer = null;
			owner = null;
			template = null;
			preparedFrame = null;
			failed = false;
		}
	}

	internal static class OpaquePartPrepassPatches
	{
		internal static bool Installed { get; private set; }
		internal static bool Enabled => Installed && ModInit.ui?.RecordOpaquePartPrepass == true;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.opaquePartPrepass");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(OpaquePartPrepass.Native).TypeHandle);
				var render = AccessTools.DeclaredMethod(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					?? throw new MissingMethodException(typeof(Program).FullName, "RenderViewport");
				harmony.Patch(render, transpiler: Hook(nameof(InsertPrepass)));
				harmony.Patch(AccessTools.DeclaredMethod(typeof(PrePassRenderer), nameof(PrePassRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR opaque part prepass patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(OpaquePartPrepassPatches), name));

		private static void Release(PrePassRenderer __instance) => ModInit.openxr?.PartPrepass.Release(__instance);

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (Enabled && ModInit.openxr is { } xr) xr.PartPrepass.Record(xr, commandBuffer, viewport, frameIndex);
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
				new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OpaquePartPrepassPatches), nameof(Record)))]);
			return codes;
		}
	}
}
