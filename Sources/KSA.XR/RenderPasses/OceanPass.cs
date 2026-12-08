using System.Reflection;
using System.Reflection.Emit;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Atmosphere.Rendering;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using KSA.Rendering.Water.Rendering;
using RenderCore;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class OceanPass
	{
		internal sealed class WaveFrame
		{
			internal Camera Camera = null!;
			internal bool Recorded;
		}

		internal sealed class EyeRenderer(Renderer renderer, RenderTarget target, OceanRenderer source,
			RenderTarget colorCopy, WaveFrame waveFrame, OceanFFT? borrowedWaves)
			: OceanRenderer(renderer, renderer.MaxFramesInFlight, target, sunShadow(source), atmosphere(source),
				planet(source), clouds(source), cloudShadows(source), Program.Instance.TextureSystem, colorCopy)
		{
			private static readonly AccessTools.FieldRef<OceanRenderer, SunShadowTechnique> sunShadow = Field<SunShadowTechnique>("_sunShadow");
			private static readonly AccessTools.FieldRef<OceanRenderer, AtmosphereRenderer> atmosphere = Field<AtmosphereRenderer>("_atmosphereRenderer");
			private static readonly AccessTools.FieldRef<OceanRenderer, PlanetRenderer> planet = Field<PlanetRenderer>("_planetRenderer");
			private static readonly AccessTools.FieldRef<OceanRenderer, CloudRenderer> clouds = Field<CloudRenderer>("_cloudRenderer");
			private static readonly AccessTools.FieldRef<OceanRenderer, CloudShadowsRenderer> cloudShadows = Field<CloudShadowsRenderer>("_cloudShadowsRenderer");
			private static readonly AccessTools.FieldRef<OceanRenderer, RenderTarget> renderTarget = Field<RenderTarget>("_target");
			private static readonly AccessTools.FieldRef<OceanRenderer, OceanFFT> fft = Field<OceanFFT>("_oceanFFT");

			// This initializer runs before the base constructor asks for wave images.
			internal OceanFFT? BorrowedWaves { get; } = borrowedWaves;
			internal WaveFrame WaveFrame { get; } = waveFrame;
			internal OceanFFT Waves => fft(this);
			internal VkExtent2D Extent => renderTarget(this).Extent;

			private static AccessTools.FieldRef<OceanRenderer, T> Field<T>(string name) =>
				AccessTools.FieldRefAccess<OceanRenderer, T>(name);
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
			private readonly RenderTarget colorCopy;
			internal EyeRenderer Ocean { get; }

			internal EyeResources(Renderer renderer, IViewport viewport, OceanRenderer source, WaveFrame waveFrame, OceanFFT? borrowedWaves)
			{
				target = viewport.OffscreenTarget;
				color = target.ColorImage ?? throw new InvalidOperationException("XR ocean needs resolved color.");
				depth = target.DepthImage ?? throw new InvalidOperationException("XR ocean needs resolved depth.");
				if (color.Format != Program.Instance.ColorFormat || color.Samples != VkSampleCountFlags._1Bit ||
					depth.Samples != VkSampleCountFlags._1Bit || color.Width != depth.Width || color.Height != depth.Height ||
					color.Width != viewport.Width || color.Height != viewport.Height)
					throw new InvalidOperationException("XR ocean needs matching, viewport-sized resolved color and depth.");

				colorImage = color.Image;
				depthImage = depth.Image;
				colorGeneration = color.Generation;
				depthGeneration = depth.Generation;
				colorCopy = new RenderTarget(renderer, $"XR ocean {viewport.Id} color copy", target.Extent,
					color.Format, VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
				try
				{
					Utils.PrimeRenderImageAndWait(renderer, colorCopy.ColorImage!, ImageBarrierInfo.Presets.StorageReadWriteFc);
					Ocean = new EyeRenderer(renderer, target, source, colorCopy, waveFrame, borrowedWaves);
				}
				catch
				{
					colorCopy.Dispose();
					throw;
				}
			}

			internal bool Matches(IViewport viewport) => ReferenceEquals(target, viewport.OffscreenTarget) &&
				ReferenceEquals(color, target.ColorImage) && colorGeneration == color.Generation && colorImage.VkHandle == color.Image.VkHandle &&
				ReferenceEquals(depth, target.DepthImage) && depthGeneration == depth.Generation && depthImage.VkHandle == depth.Image.VkHandle;

			internal void Record(Celestial body, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
			{
				// The secondary opaque pass leaves these as attachments. Match the
				// native ocean's copy descriptors and atmosphere LUT states.
				var barriers = new BarrierBatch(stackalloc VkImageMemoryBarrier2[2]);
				barriers.Add(color, ImageBarrierInfo.Presets.SampledReadVfc, 0, false, true);
				barriers.Add(depth, ImageBarrierInfo.Presets.SampledReadVfc, 0, false, true);
				barriers.SubmitAndFlush(commandBuffer);
				var atmosphere = Program.PlanetAtmosphereRenderer;
				atmosphere.TransitionLuts(commandBuffer, ImageBarrierInfo.Presets.StorageReadF);
				Program.SetViewport(commandBuffer);
				Ocean.Render(body, commandBuffer, viewport, frameIndex);
				atmosphere.TransitionLuts(commandBuffer, ImageBarrierInfo.Presets.StorageWriteC);
			}

			public void Dispose()
			{
				Ocean.Dispose();
				colorCopy.Dispose();
			}
		}

		private readonly EyeResources?[] eyes = new EyeResources?[2];
		private readonly WaveFrame waveFrame = new();
		private Celestial? preparedBody;
		private ulong preparedFrame;
		private bool failed;

		internal bool HasResources => eyes[0] != null || eyes[1] != null;

		internal void Prepare(OpenXR xr)
		{
			preparedBody = null;
			if (failed || !GameSettings.ShowOcean() || xr.GetEyeViewport(0) is not { } left ||
				xr.GetEyeViewport(1) is not { } right || !xr.TryGetStereoEye(left, out _, out _) ||
				!xr.TryGetStereoEye(right, out _, out _)) return;

			var source = Program.GetOceanRenderer();
			var camera = Program.MainViewport.GetCamera();
			if (source == null || camera.NearbyCelestial is not { } body ||
				!source._celestialToOceanRenderData.ContainsKey(body.Hash)) return;

			try
			{
				if (eyes[0]?.Matches(left) != true || eyes[1]?.Matches(right) != true)
				{
					var renderer = Program.GetRenderer();
					if (HasResources)
					{
						renderer.Device.WaitIdle();
						Clear();
					}
					eyes[0] = new EyeResources(renderer, left, source, waveFrame, null);
					try
					{
						eyes[1] = new EyeResources(renderer, right, source, waveFrame, eyes[0]!.Ocean.Waves);
					}
					catch (Exception error) when (error is not VkResultError)
					{
						Clear();
						throw;
					}
					Logger.message($"Allocated XR ocean targets for {left.Size} and {right.Size} with shared waves.");
				}

				waveFrame.Camera = camera;
				waveFrame.Recorded = false;
				preparedBody = body;
				preparedFrame = Program.FrameNumber;
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR ocean preparation failed. {error}");
			}
		}

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (preparedBody is { } body) GetPreparedEye(xr, viewport)?.Record(body, commandBuffer, viewport, frameIndex);
		}

		internal void RecordUnderwater(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (preparedBody is not { } body || !body.IsBillboarded() ||
				GetPreparedEye(xr, viewport) is not { } resources || Program.GetOceanRenderer() is not { } source) return;

			var ocean = resources.Ocean;
			ocean.UnderwaterExtinctionScale = source.UnderwaterExtinctionScale;
			ocean.UnderwaterInscatterScale = source.UnderwaterInscatterScale;
			// The native pass transitions the resolved images for compute. Bloom,
			// the overlays and the final composite transition them for their own reads.
			ocean.RenderUnderwater(body, commandBuffer, viewport, frameIndex);
		}

		private EyeResources? GetPreparedEye(OpenXR xr, IViewport viewport) =>
			preparedFrame == Program.FrameNumber && xr.TryGetStereoEye(viewport, out int eye, out _) &&
			eyes[eye] is { } resources && resources.Matches(viewport) ? resources : null;

		internal void Clear()
		{
			preparedBody = null;
			failed = false;
			// The right renderer's descriptors borrow the left renderer's FFT images
			// and samplers. Retire that borrower before destroying the wave data.
			for (int eye = eyes.Length - 1; eye >= 0; --eye)
			{
				eyes[eye]?.Dispose();
				eyes[eye] = null;
			}
		}
	}

	internal static class OceanPassPatches
	{
		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.ocean");
			try
			{
				var ocean = typeof(OceanRenderer);
				var constructor = AccessTools.DeclaredConstructor(ocean,
					[typeof(Renderer), typeof(int), typeof(RenderTarget), typeof(SunShadowTechnique), typeof(AtmosphereRenderer),
					typeof(PlanetRenderer), typeof(CloudRenderer), typeof(CloudShadowsRenderer), typeof(GpuTextureSystem), typeof(RenderTarget)])
					?? throw new MissingMethodException(ocean.FullName, ".ctor");
				harmony.Patch(constructor, transpiler: Hook(nameof(UseEyeResources)));
				Patch(ocean, "BuildScreenCopyResources", [], transpiler: nameof(UseEyeResources));
				Patch(ocean, "BuildUnderwaterResources", [], transpiler: nameof(UseEyeResources));
				Patch(ocean, nameof(OceanRenderer.Render), [typeof(Celestial), typeof(CommandBuffer), typeof(IViewport), typeof(int)],
					transpiler: nameof(UseEyeResources));
				Patch(ocean, "PerformRendering", [typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(OceanRenderData),
					typeof(CubeMesh), typeof(Celestial), typeof(bool)], transpiler: nameof(UseEyeResources));
				Patch(ocean, nameof(OceanRenderer.Dispose), [], prefix: nameof(Release), transpiler: nameof(UseEyeResources));
				Patch(ocean, nameof(OceanRenderer.RebuildFrameResources), [], prefix: nameof(Release));
				Patch(typeof(Program), "OnPreRender", [typeof(double)], postfix: nameof(Prepare));
				var renderViewport = AccessTools.DeclaredMethod(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					?? throw new MissingMethodException(typeof(Program).FullName, "RenderViewport");
				var insertOcean = Hook(nameof(InsertOcean))!;
				// Both transpilers insert immediately after the resolve. Insert the
				// underwater call last so it records before bloom.
				insertOcean.after = ["KSA_XR.bloom"];
				harmony.Patch(renderViewport, transpiler: insertOcean);
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR ocean patches could not be installed. {error}");
				return false;
			}

			void Patch(Type type, string name, Type[] parameters, string? prefix = null, string? postfix = null, string? transpiler = null)
			{
				var method = AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);
				harmony.Patch(method, Hook(prefix), Hook(postfix), Hook(transpiler));
			}
		}

		private static HarmonyMethod? Hook(string? name) =>
			name == null ? null : new HarmonyMethod(AccessTools.DeclaredMethod(typeof(OceanPassPatches), name));

		private static void Prepare(FrameAcquireResult __result)
		{
			if (__result.Result == FrameResult.Success && !Program.RendererRebuildNeeded && ModInit.openxr is { } xr)
				xr.Ocean.Prepare(xr);
		}

		private static void Release(OceanRenderer __instance)
		{
			if (ReferenceEquals(__instance, Program.GetOceanRenderer()))
				ModInit.openxr?.Ocean.Clear();
		}

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr)
				xr.Ocean.Record(xr, commandBuffer, viewport, frameIndex);
		}

		private static void RecordUnderwater(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr) xr.Ocean.RecordUnderwater(xr, commandBuffer, viewport, frameIndex);
		}

		private static VkExtent2D Extent(Renderer renderer, OceanRenderer ocean) =>
			ocean is OceanPass.EyeRenderer eye ? eye.Extent : renderer.Extent;

		private static OceanFFT CreateWaves(Renderer renderer, int frameCount, VkSampler point, VkSampler linear, VkSampler repeat, OceanRenderer ocean) =>
			ocean is OceanPass.EyeRenderer { BorrowedWaves: { } borrowed } ? borrowed : new OceanFFT(renderer, frameCount, point, linear, repeat);

		private static void DisposeWaves(OceanFFT waves, OceanRenderer ocean)
		{
			if (ocean is not OceanPass.EyeRenderer { BorrowedWaves: not null })
				waves.Dispose();
		}

		private static Camera WaveCamera(IViewport viewport, OceanRenderer ocean) =>
			ocean is OceanPass.EyeRenderer eye ? eye.WaveFrame.Camera : viewport.GetCamera();

		private static void GenerateWaves(OceanFFT waves, CommandBuffer commandBuffer, IViewport viewport, int frameIndex,
			float speed, float direction, float directionality, float fetch, float depth, float gravity, OceanRenderer ocean)
		{
			var waveFrame = (ocean as OceanPass.EyeRenderer)?.WaveFrame;
			if (waveFrame?.Recorded == true) return;
			waves.GenerateWaveData(commandBuffer, viewport, frameIndex, speed, direction, directionality, fetch, depth, gravity);
			if (waveFrame != null) waveFrame.Recorded = true;
		}

		private static VkDescriptorSet CloudShadowSet(CloudShadowsRenderer shadows, Celestial body, OceanRenderer ocean)
		{
			// The native screen shadow work follows the eyes. Use the existing
			// clear cloud-shadow volume and its matching dynamic UBO for the eyes.
			if (ocean is not OceanPass.EyeRenderer) return shadows.GetDescriptorSet(body);
			return UnshadowedClouds.Data(shadows).CloudShadowDescriptorSet;
		}

		private static class UnshadowedClouds
		{
			internal static readonly AccessTools.FieldRef<CloudShadowsRenderer, CloudShadowRenderData> Data =
				AccessTools.FieldRefAccess<CloudShadowsRenderer, CloudShadowRenderData>("_noShadowData");
		}

		private static IEnumerable<CodeInstruction> UseEyeResources(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			var fft = typeof(OceanFFT);
			switch (__originalMethod.Name)
			{
				case ".ctor":
					Replace(AccessTools.DeclaredConstructor(fft, [typeof(Renderer), typeof(int), typeof(VkSampler), typeof(VkSampler), typeof(VkSampler)]),
						nameof(CreateWaves), 1);
					break;
				case nameof(OceanRenderer.Dispose):
					Replace(AccessTools.DeclaredMethod(fft, nameof(OceanFFT.Dispose)), nameof(DisposeWaves), 1);
					break;
				case nameof(OceanRenderer.Render):
					var camera = AccessTools.DeclaredMethod(typeof(IViewport), nameof(IViewport.GetCamera));
					var position = AccessTools.PropertyGetter(typeof(Transform3D), nameof(Transform3D.PositionEcl));
					// Only the tangent frame reads PositionEcl immediately after
					// GetCamera. Geometry, culling and billboard rotation use the eye.
					Replace(camera, nameof(WaveCamera), 1, i => i + 1 < codes.Count && codes[i + 1].Calls(position));
					Replace(AccessTools.DeclaredMethod(fft, nameof(OceanFFT.GenerateWaveData)), nameof(GenerateWaves), 1);
					break;
				case "PerformRendering":
					Replace(AccessTools.DeclaredMethod(typeof(CloudShadowsRenderer), nameof(CloudShadowsRenderer.GetDescriptorSet)),
						nameof(CloudShadowSet), 1);
					break;
				default:
					Replace(AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent)), nameof(Extent), 2);
					break;
			}
			return codes;

			void Replace(MethodBase? original, string replacement, int count, Func<int, bool>? check = null)
			{
				int matched = 0;
				for (int i = 0; original != null && i < codes.Count; ++i)
				{
					var code = codes[i];
					if (!Equals(code.operand, original) || (check != null && !check(i))) continue;
					++matched;
					var load = new CodeInstruction(OpCodes.Ldarg_0);
					load.labels.AddRange(code.labels);
					load.blocks.AddRange(code.blocks);
					codes[i] = CodeInstruction.Call(typeof(OceanPassPatches), replacement);
					codes.Insert(i++, load);
				}
				if (matched != count)
					throw new InvalidOperationException($"Unexpected calls to {original?.Name ?? replacement} in {__originalMethod.Name}.");
			}
		}

		private static IEnumerable<CodeInstruction> InsertOcean(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var endRendering = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.EndRendering),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			var showAtmosphere = AccessTools.DeclaredMethod(typeof(GameSettings), nameof(GameSettings.ShowAtmosphere));
			int index = codes.FindIndex(code => code.Calls(endRendering)) + 1;
			if (index == 0 || index >= codes.Count || !codes[index].Calls(showAtmosphere) ||
				codes[index].labels.Count != 0 || codes[index].blocks.Count != 0)
				throw new InvalidOperationException("Expected opaque rendering to end immediately before the atmosphere check.");

			var resolve = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.ResolveAttachments), [typeof(CommandBuffer), typeof(bool)]);
			int resolveIndex = codes.FindIndex(code => code.Calls(resolve));
			if (resolveIndex < index + 4 || codes.Count(code => code.Calls(resolve)) != 1 ||
				!codes[resolveIndex - 4].IsLdarg(2) || !codes[resolveIndex - 3].Calls(AccessTools.PropertyGetter(typeof(IViewport), nameof(IViewport.OffscreenTarget))) ||
				!codes[resolveIndex - 2].IsLdarg(1) || !codes[resolveIndex - 1].LoadsConstant(1))
				throw new InvalidOperationException("Expected a final resolve of the eye scene color and depth before underwater composition.");

			codes.InsertRange(resolveIndex + 1, [new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
				new CodeInstruction(OpCodes.Ldarg_3), CodeInstruction.Call(typeof(OceanPassPatches), nameof(RecordUnderwater))]);
			codes.InsertRange(index, [new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2),
				new CodeInstruction(OpCodes.Ldarg_3), CodeInstruction.Call(typeof(OceanPassPatches), nameof(Record))]);
			return codes;
		}
	}
}
