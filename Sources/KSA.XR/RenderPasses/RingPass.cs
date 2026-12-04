using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Rings.Rendering;
using KSA.Rendering.Rings.Rendering.ShaderStructs;
using RenderCore;
using RingBody = KSA.PlanetTransparenciesRenderer.PlanetWithTransparencyInstance;
using Renderer = Core.Renderer;

namespace KSA_XR.RenderPasses
{
	using KSA.XR;

	internal sealed class RingPass
	{
		internal sealed class EyeRenderer(Renderer renderer, RenderTarget target, RenderTarget transparency, RenderTarget transmittance)
			: PlanetaryRingsRenderer(renderer, renderer.MaxFramesInFlight, target, target,
				Program.Instance.TextureSystem, transparency, transmittance)
		{
			private static readonly AccessTools.FieldRef<PlanetaryRingsRenderData, MappedMemory> uniforms =
				AccessTools.FieldRefAccess<PlanetaryRingsRenderData, MappedMemory>("_memory");

			internal void KeepDust(int frameCount)
			{
				// These uniforms belong to the eye. Keep the dust visible at the
				// distances where the desktop fades it into individual rocks.
				foreach (var data in PlanetToRingsRenderData.Values)
				{
					var memory = uniforms(data);
					for (int frame = 0; frame < frameCount; ++frame)
					{
						var frameMemory = memory.Offset(frame * PlanetaryRingsRenderData.RingShaderDataStride);
						frameMemory.As<RingShaderData>().VolumetricFadeToMeshes = 0;
					}
				}
			}
		}

		private sealed class EyeResources : IDisposable
		{
			private readonly RenderTarget target;
			private readonly RenderImage color;
			private readonly RenderImage depth;
			private readonly VkImage colorImage;
			private readonly VkImage depthImage;
			private readonly int colorGeneration;
			private readonly int depthGeneration;
			private readonly RenderTarget transparency;
			private readonly RenderTarget transmittance;
			internal readonly EyeRenderer Rings;

			internal EyeResources(Renderer renderer, IViewport viewport)
			{
				target = viewport.OffscreenTarget;
				if (target.ColorImage is not { } sceneColor || target.DepthImage is not { } sceneDepth ||
					sceneColor.Format != Program.Instance.ColorFormat || sceneColor.Samples != VkSampleCountFlags._1Bit ||
					sceneDepth.Samples != VkSampleCountFlags._1Bit || sceneColor.Width != viewport.Width || sceneColor.Height != viewport.Height ||
					sceneDepth.Width != viewport.Width || sceneDepth.Height != viewport.Height || viewport.Width < 2 || viewport.Height < 2)
					throw new InvalidOperationException("XR rings need matching, viewport-sized resolved color and depth.");

				color = sceneColor;
				depth = sceneDepth;
				colorImage = color.Image;
				depthImage = depth.Image;
				colorGeneration = color.Generation;
				depthGeneration = depth.Generation;

				// The single-sample compute variants composite into scene color. The native
				// pipeline layout still binds the unused desktop transparency images.
				var placeholderSize = new VkExtent2D(4, 4);
				RenderTarget? transparencyTarget = null, transmittanceTarget = null;
				EyeRenderer? ringRenderer = null;
				try
				{
					transparencyTarget = new RenderTarget(renderer, $"XR rings {viewport.Id} transparency", placeholderSize,
						color.Format, VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
					transmittanceTarget = new RenderTarget(renderer, $"XR rings {viewport.Id} transmittance", placeholderSize,
						VkFormat.B10G11R11UfloatPack32, VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
					Utils.PrimeRenderImageAndWait(renderer, transparencyTarget.ColorImage!, ImageBarrierInfo.Presets.StorageReadWriteC);
					Utils.PrimeRenderImageAndWait(renderer, transmittanceTarget.ColorImage!, ImageBarrierInfo.Presets.StorageReadWriteC);
					ringRenderer = new EyeRenderer(renderer, target, transparencyTarget, transmittanceTarget);
					ringRenderer.KeepDust(renderer.MaxFramesInFlight);
					Rings = ringRenderer;
					transparency = transparencyTarget;
					transmittance = transmittanceTarget;
				}
				catch
				{
					ringRenderer?.Dispose();
					transmittanceTarget?.Dispose();
					transparencyTarget?.Dispose();
					throw;
				}
			}

			internal bool Matches(IViewport viewport) => ReferenceEquals(target, viewport.OffscreenTarget) &&
				ReferenceEquals(color, target.ColorImage) && colorGeneration == color.Generation && colorImage.VkHandle == color.Image.VkHandle &&
				ReferenceEquals(depth, target.DepthImage) && depthGeneration == depth.Generation && depthImage.VkHandle == depth.Image.VkHandle;

			public void Dispose()
			{
				Rings.Dispose();
				transmittance.Dispose();
				transparency.Dispose();
			}
		}

		private readonly EyeResources?[] eyes = new EyeResources?[2];
		private PlanetaryRingsRenderer? source;
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => eyes[0] != null || eyes[1] != null;

		internal void Prepare(OpenXR xr, PlanetaryRingsRenderer desktop, List<RingBody> planets)
		{
			preparedFrame = null;
			if ((failed && ReferenceEquals(desktop, source)) || !GameSettings.ShowRings() || !GameSettings.ShowAtmosphere() ||
				xr.GetEyeViewport(0) is not { } left || xr.GetEyeViewport(1) is not { } right ||
				!xr.TryGetStereoEye(left, out _, out _) || !xr.TryGetStereoEye(right, out _, out _)) return;

			var leftCamera = left.GetCamera();
			var rightCamera = right.GetCamera();
			if (!planets.Any(body => body.HasRings && desktop.PlanetToRingsRenderData.ContainsKey(body.Celestial.Hash) &&
				(IsVisible(leftCamera, body.Celestial) || IsVisible(rightCamera, body.Celestial)))) return;

			try
			{
				if (!ReferenceEquals(desktop, source) || eyes[0]?.Matches(left) != true || eyes[1]?.Matches(right) != true)
				{
					var renderer = Program.GetRenderer();
					if (HasResources) renderer.Device.WaitIdle();
					Clear();
					source = desktop;
					var leftResources = new EyeResources(renderer, left);
					try
					{
						eyes[1] = new EyeResources(renderer, right);
						eyes[0] = leftResources;
					}
					catch (Exception error) when (error is not VkResultError)
					{
						leftResources.Dispose();
						throw;
					}
					Logger.message($"Allocated XR ring renderers for {left.Size} and {right.Size}.");
				}
				preparedFrame = Program.FrameNumber;
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR planetary ring preparation failed. {error}");
			}
		}

		private static bool IsVisible(Camera camera, Celestial body) =>
			!PlanetTransparenciesRenderer.CullCheck(camera, body, camera.GetPositionEgo(body).Length());

		private EyeResources? ForViewport(OpenXR xr, IViewport viewport) =>
			preparedFrame == Program.FrameNumber && xr.TryGetStereoEye(viewport, out int eye, out _) &&
			eyes[eye] is { } resources && resources.Matches(viewport) ? resources : null;

		internal PlanetaryRingsRenderer? ForTransparencies(OpenXR xr, IViewport viewport, PlanetaryRingsRenderer desktop) =>
			ReferenceEquals(source, desktop) ? ForViewport(xr, viewport)?.Rings : null;

		// KSA waits for the device before rebuilding or disposing the desktop rings.
		internal void Release(PlanetaryRingsRenderer desktop)
		{
			if (ReferenceEquals(desktop, source)) Clear();
		}

		internal void Clear()
		{
			preparedFrame = null;
			source = null;
			failed = false;
			for (int eye = 0; eye < eyes.Length; ++eye)
			{
				eyes[eye]?.Dispose();
				eyes[eye] = null;
			}
		}
	}

	internal static class RingPassPatches
	{
		private static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Program, PlanetTransparenciesRenderer> Transparencies =
				AccessTools.FieldRefAccess<Program, PlanetTransparenciesRenderer>("_planetTransparenciesRenderer");
			internal static readonly AccessTools.FieldRef<PlanetTransparenciesRenderer, PlanetaryRingsRenderer> Rings =
				AccessTools.FieldRefAccess<PlanetTransparenciesRenderer, PlanetaryRingsRenderer>("_ringsRenderer");
			internal static readonly AccessTools.FieldRef<PlanetTransparenciesRenderer, bool> RingsCreated =
				AccessTools.FieldRefAccess<PlanetTransparenciesRenderer, bool>("_ringRendererCreated");
			internal static readonly AccessTools.FieldRef<PlanetTransparenciesRenderer, List<RingBody>> Bodies =
				AccessTools.FieldRefAccess<PlanetTransparenciesRenderer, List<RingBody>>("_planetsWithTransparencies");
		}

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.rings");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(NativeFields).TypeHandle);
				RuntimeHelpers.RunClassConstructor(typeof(RingPass.EyeRenderer).TypeHandle);
				var rings = typeof(PlanetaryRingsRenderer);
				Type[] targets = [typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget)];
				Patch(rings, "BuildFrameResources", [.. targets, typeof(bool)], transpiler: nameof(UseEyeTargets));
				Patch(rings, "CreateMeshRenderingResources", [typeof(bool)], prefix: nameof(UseMeshResources));
				Patch(rings, "DisposeMeshRenderingResources", [], prefix: nameof(UseMeshResources));
				Patch(rings, nameof(PlanetaryRingsRenderer.RebuildFrameResources), targets, prefix: nameof(Release));
				Patch(rings, nameof(PlanetaryRingsRenderer.Dispose), [], prefix: nameof(Release));
				Patch(typeof(Program), "OnPreRender", [typeof(double)], postfix: nameof(Prepare));
				Patch(typeof(PlanetTransparenciesRenderer), "RenderTransparencies",
					[typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int), typeof(Celestial), typeof(bool)],
					transpiler: nameof(SelectRingsForView));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR planetary ring patches could not be installed. {error}");
				return false;
			}

			void Patch(Type type, string name, Type[] parameters, string? prefix = null, string? postfix = null, string? transpiler = null)
			{
				var method = AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);
				harmony.Patch(method, Hook(prefix), Hook(postfix), Hook(transpiler));
			}
		}

		private static HarmonyMethod? Hook(string? name) =>
			name == null ? null : new HarmonyMethod(AccessTools.DeclaredMethod(typeof(RingPassPatches), name));

		private static void Prepare(Program __instance, FrameAcquireResult __result)
		{
			if (__result.Result == FrameResult.Success && !Program.RendererRebuildNeeded && ModInit.openxr is { } xr &&
				NativeFields.Transparencies(__instance) is { } renderer && NativeFields.RingsCreated(renderer))
				xr.Rings.Prepare(xr, NativeFields.Rings(renderer), NativeFields.Bodies(renderer));
		}

		private static void Release(PlanetaryRingsRenderer __instance) => ModInit.openxr?.Rings.Release(__instance);

		// The stock mesh culler sizes its unchecked instance outputs using desktop
		// resolution and aspect. The XR renderers only need disk and dust resources.
		private static bool UseMeshResources(PlanetaryRingsRenderer __instance) => __instance is not RingPass.EyeRenderer;

		private static PlanetaryRingsRenderer? SelectRenderer(bool desktopEnabled, PlanetTransparenciesRenderer renderer,
			IViewport viewport, bool secondary)
		{
			if (!secondary) return desktopEnabled ? NativeFields.Rings(renderer) : null;
			return ModInit.openxr is { } xr && NativeFields.RingsCreated(renderer) ?
				xr.Rings.ForTransparencies(xr, viewport, NativeFields.Rings(renderer)) : null;
		}

		private static VkExtent2D Extent(Renderer renderer, PlanetaryRingsRenderer rings, RenderTarget target) =>
			rings is RingPass.EyeRenderer ? target.Extent : renderer.Extent;

		private static VkSampleCountFlags TransparencySamples(PlanetaryRingsRenderer rings) =>
			rings is RingPass.EyeRenderer ? VkSampleCountFlags._1Bit : GameSettings.GetSampleCount();

		private static IEnumerable<CodeInstruction> UseEyeTargets(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var extent = AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent));
			var samples = AccessTools.DeclaredMethod(typeof(GameSettings), nameof(GameSettings.GetSampleCount));
			if (codes.Count(code => code.Calls(extent)) != 2 || codes.Count(code => code.Calls(samples)) != 1)
				throw new InvalidOperationException("Expected two ring target extents and one compute specialization sample count.");

			for (int index = codes.Count - 1; index >= 0; --index)
			{
				if (codes[index].Calls(extent))
				{
					codes[index].opcode = OpCodes.Call;
					codes[index].operand = AccessTools.DeclaredMethod(typeof(RingPassPatches), nameof(Extent));
					InsertBefore(codes, index, [new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1)]);
				}
				else if (codes[index].Calls(samples))
				{
					codes[index].operand = AccessTools.DeclaredMethod(typeof(RingPassPatches), nameof(TransparencySamples));
					InsertBefore(codes, index, [new(OpCodes.Ldarg_0)]);
				}
			}
			return codes;
		}

		private static IEnumerable<CodeInstruction> SelectRingsForView(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = instructions.ToList();
			var rendererType = typeof(PlanetTransparenciesRenderer);
			var created = AccessTools.DeclaredField(rendererType, "_ringRendererCreated");
			var rings = AccessTools.DeclaredField(rendererType, "_ringsRenderer");
			var nearSide = AccessTools.DeclaredMethod(typeof(PlanetaryRingsRenderer), nameof(PlanetaryRingsRenderer.RenderRingNearSideAndVolumetrics));
			var farSide = AccessTools.DeclaredMethod(typeof(PlanetaryRingsRenderer), nameof(PlanetaryRingsRenderer.RenderRingFarSide));
			int gate = codes.FindIndex(code => code.LoadsField(created));
			if (gate < 0 || gate + 3 >= codes.Count || !codes[gate + 1].Branches(out var join) || !codes[gate + 2].LoadsConstant(0) ||
				!codes[gate + 3].IsStloc() || join == null || !codes[gate + 3].labels.Contains(join.Value))
				throw new InvalidOperationException("Expected the desktop ring flag to feed the transparency pass's ring gate.");

			int[] loads = Enumerable.Range(gate + 4, codes.Count - gate - 4).Where(i => codes[i].LoadsField(rings)).ToArray();
			if (loads.Length != 2 || loads[1] + 6 >= codes.Count || !codes[loads[0] + 6].Calls(farSide) || !codes[loads[1] + 6].Calls(nearSide) ||
				loads.Any(i => !codes[i - 1].IsLdarg(0) || codes[i].labels.Count != 0 || codes[i].blocks.Count != 0))
				throw new InvalidOperationException("Expected ring renderer loads before the far-side and near-side draws.");

			var selected = generator.DeclareLocal(typeof(PlanetaryRingsRenderer));
			foreach (int index in loads.Reverse())
			{
				codes[index - 1].opcode = OpCodes.Ldloc;
				codes[index - 1].operand = selected;
				codes.RemoveAt(index);
			}
			// Keep the native secondary flags for clouds and transparency layouts.
			// Only the ring enable value and the ring renderer change per viewport.
			InsertBefore(codes, gate + 3, [new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_S, (byte)6),
				CodeInstruction.Call(typeof(RingPassPatches), nameof(SelectRenderer)), new(OpCodes.Dup), new(OpCodes.Stloc, selected),
				new(OpCodes.Ldnull), new(OpCodes.Cgt_Un)]);
			return codes;
		}

		private static void InsertBefore(List<CodeInstruction> codes, int index, CodeInstruction[] inserted)
		{
			inserted[0].labels.AddRange(codes[index].labels);
			inserted[0].blocks.AddRange(codes[index].blocks);
			codes[index].labels.Clear();
			codes[index].blocks.Clear();
			codes.InsertRange(index, inserted);
		}
	}
}
