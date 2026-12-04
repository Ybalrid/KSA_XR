using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Rendering;
using RenderCore;
using Renderer = Core.Renderer;
using UpscalingContext = KSA.Atmosphere.Rendering.CloudRenderer.VolumetricTrailUpscalingContext;

namespace KSA_XR.RenderPasses
{
	using KSA.XR;

	internal sealed class ExplosionPass
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Program, VolumetricTrailRenderer?> Desktop =
				AccessTools.FieldRefAccess<Program, VolumetricTrailRenderer?>("_volumetricTrailRenderer");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, CloudRenderer?> Clouds =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, CloudRenderer?>("_cloudRenderer");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, VkSampler> PointSampler =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, VkSampler>("_pointClampSampler");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, VkSampler> LinearSampler =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, VkSampler>("_linearClampSampler");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, int> LastDraw =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, int>("_lastUpscaledFrameIndex");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, PlumeTrailSegmentsManager> PlumeTrails =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, PlumeTrailSegmentsManager>("_plumeTrailSegmentsManager");
			internal static readonly AccessTools.FieldRef<ExplosionVolumeManager, ExplosionVolumeStore> Store =
				AccessTools.FieldRefAccess<ExplosionVolumeManager, ExplosionVolumeStore>("_store");
			internal static readonly Action<VolumetricTrailRenderer> GrowReferences =
				AccessTools.DeclaredMethod(typeof(VolumetricTrailRenderer), "GrowSegmentReferenceLists", Type.EmptyTypes)
					.CreateDelegate<Action<VolumetricTrailRenderer>>();
		}

		internal sealed class EyeRenderer(Renderer renderer, IViewport viewport, VolumetricTrailRenderer desktop,
			CloudRenderer clouds, RenderImage depth, RenderImage mask)
			: VolumetricTrailRenderer(renderer, renderer.MaxFramesInFlight, viewport.OffscreenTarget,
				NativeFields.PointSampler(desktop), NativeFields.LinearSampler(desktop), Program.PlanetAtmosphereRenderer, clouds)
		{
			private readonly RenderTarget target = viewport.OffscreenTarget;
			private readonly int depthGeneration = depth.Generation;
			private readonly int maskGeneration = mask.Generation;
			private readonly VkImage depthImage = depth.Image;
			private readonly VkImage maskImage = mask.Image;
			private Dictionary<ExplosionVolume, ExplosionVolume> previous = new(ReferenceEqualityComparer.Instance);
			private Dictionary<ExplosionVolume, ExplosionVolume> current = new(ReferenceEqualityComparer.Instance);

			internal ulong? RecordedFrame { get; set; }

			internal bool Matches(IViewport view, RenderImage? currentMask) =>
				ReferenceEquals(target, view.OffscreenTarget) && ReferenceEquals(depth, target.DepthImage) &&
				depthGeneration == depth.Generation && depthImage.VkHandle == depth.Image.VkHandle &&
				ReferenceEquals(mask, currentMask) && maskGeneration == mask.Generation && maskImage.VkHandle == mask.Image.VkHandle;

			internal void UpdateVolumes(ExplosionVolumeStore active, Celestial? parent)
			{
				var store = NativeFields.Store(ExplosionVolumes);
				store.Clear();
				for (int i = 0; i < active.Count; ++i)
				{
					var source = active[i];
					if (source.Parent != parent) continue;

					// KSA's upload builder advances motion history on each volume. Keep
					// that state on the eye's copy and share the simulated shape for reading.
					if (!previous.TryGetValue(source, out var copy))
						copy = new ExplosionVolume();
					copy.Parent = source.Parent;
					copy.PositionCcf = source.PositionCcf;
					copy.VelocityCcf = source.VelocityCcf;
					copy.SpawnTime = source.SpawnTime;
					copy.LifeSeconds = source.LifeSeconds;
					copy.GlowSeconds = source.GlowSeconds;
					copy.RadiusScale = source.RadiusScale;
					copy.Intensity = source.Intensity;
					copy.AmbientPressurePa = source.AmbientPressurePa;
					copy.Expansion = source.Expansion;
					copy.NoiseSeed = source.NoiseSeed;
					copy.Template = source.Template;
					copy.Shape = source.Shape;
					store.Add(copy);
					current.Add(source, copy);
				}
				(previous, current) = (current, previous);
				current.Clear();
			}
		}

		private readonly EyeRenderer?[] eyes = new EyeRenderer?[2];
		private VolumetricTrailRenderer? source;
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => eyes[0] != null || eyes[1] != null;

		internal void Prepare(OpenXR xr, VolumetricTrailRenderer desktop)
		{
			preparedFrame = null;
			if ((failed && ReferenceEquals(source, desktop)) || !GameSettings.ShowExplosions() ||
				!desktop.ExplosionVolumes.CanRender || desktop.ExplosionVolumes.ActiveVolumeCount == 0 ||
				NativeFields.Clouds(desktop) is not { } clouds || clouds.GetVolumetricTrailMaskTarget() is not { } mask ||
				xr.GetEyeViewport(0) is not { } left || xr.GetEyeViewport(1) is not { } right ||
				!xr.TryGetStereoEye(left, out _, out _) || !xr.TryGetStereoEye(right, out _, out _))
				return;

			try
			{
				if (!ReferenceEquals(source, desktop) || eyes[0]?.Matches(left, mask) != true || eyes[1]?.Matches(right, mask) != true)
				{
					var renderer = Program.GetRenderer();
					if (HasResources) renderer.Device.WaitIdle();
					Clear();
					source = desktop;
					var leftRenderer = CreateEye(renderer, desktop, clouds, left, mask);
					try
					{
						eyes[1] = CreateEye(renderer, desktop, clouds, right, mask);
						eyes[0] = leftRenderer;
					}
					catch (Exception error) when (error is not VkResultError)
					{
						leftRenderer.Dispose();
						throw;
					}
					Logger.message($"Allocated XR explosion renderers for {left.Size} and {right.Size}.");
				}

				var volumes = NativeFields.Store(desktop.ExplosionVolumes);
				PrepareEye(eyes[0]!, left, volumes);
				PrepareEye(eyes[1]!, right, volumes);
				preparedFrame = Program.FrameNumber;
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR explosion preparation failed. {error}");
			}
		}

		private static EyeRenderer CreateEye(Renderer renderer, VolumetricTrailRenderer desktop, CloudRenderer clouds, IViewport viewport, RenderImage mask)
		{
			if (viewport.OffscreenTarget.DepthImage is not { } depth || depth.Samples != VkSampleCountFlags._1Bit ||
				depth.Width != viewport.Width || depth.Height != viewport.Height || depth.Image.VkHandle == 0)
				throw new InvalidOperationException("XR explosions need viewport-sized resolved depth.");
			var eye = new EyeRenderer(renderer, viewport, desktop, clouds, depth, mask);
			// An empty plume manager still defaults to volumetric mode and can trigger
			// shadow cascade work. The eye manager only uploads explosion volumes.
			NativeFields.PlumeTrails(eye).RenderMode = PlumeTrailSegmentsManager.PlumeTrailRenderMode.Lines;
			return eye;
		}

		private static void PrepareEye(EyeRenderer renderer, IViewport viewport, ExplosionVolumeStore volumes)
		{
			NativeFields.GrowReferences(renderer);
			renderer.UpdateVolumes(volumes, viewport.GetCamera().NearbyCelestial);
		}

		private EyeRenderer? ForViewport(OpenXR xr, IViewport viewport, Celestial parent) =>
			preparedFrame == Program.FrameNumber && source is { } desktop &&
			xr.TryGetStereoEye(viewport, out int eye, out _) && eyes[eye] is { } renderer &&
			renderer.ExplosionVolumes.ActiveVolumeCount > 0 && viewport.GetCamera().NearbyCelestial == parent &&
			renderer.Matches(viewport, NativeFields.Clouds(desktop)?.GetVolumetricTrailMaskTarget()) ? renderer : null;

		internal bool CanRender(OpenXR xr, IViewport viewport, Celestial parent) => ForViewport(xr, viewport, parent) != null;

		internal bool Render(OpenXR xr, VolumetricTrailRenderer desktop, CommandBuffer commandBuffer, IViewport viewport, Celestial parent,
			int frameIndex, VkDescriptorSet luts, VkDescriptorSet atmosphere, ByteSize offset, UpscalingContext upscaling)
		{
			if (!ReferenceEquals(source, desktop) || ForViewport(xr, viewport, parent) is not { } eye ||
				eye.RecordedFrame == Program.FrameNumber) return false;

			eye.RecordedFrame = Program.FrameNumber;
			// A KSA resource slot can repeat across skipped XR frames.
			NativeFields.LastDraw(eye) = -1;
			eye.PrepareAndRenderShadowCascades(commandBuffer, viewport, parent, frameIndex);
			return eye.RenderWithUpscaling(commandBuffer, viewport, parent, frameIndex, luts, atmosphere, offset, upscaling);
		}

		internal void Release(VolumetricTrailRenderer desktop)
		{
			if (ReferenceEquals(desktop, source)) Clear();
		}

		// Both the native renderer lifecycle and XR teardown wait for the device.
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

	internal static class ExplosionPassPatches
	{
		private delegate bool DrawTrailsOnly(PlanetTransparenciesRenderer renderer, CommandBuffer commandBuffer, IViewport viewport,
			int frameIndex, int frameNumber, Celestial parent, RenderTarget target, bool skipTransparencies, ref bool firstPlanet);

		private static readonly Type[] drawArgs = [typeof(CommandBuffer), typeof(IViewport), typeof(Celestial), typeof(int),
			typeof(VkDescriptorSet), typeof(VkDescriptorSet), typeof(ByteSize), typeof(UpscalingContext)];
		private static Func<PlanetTransparenciesRenderer, CommandBuffer, IViewport, int, int, Celestial, bool, bool> renderTransparencies = null!;
		private static DrawTrailsOnly renderTrailsOnly = null!;
		private static Action<PlanetTransparenciesRenderer, CommandBuffer, RenderTarget, bool> endComputeWrites = null!;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.explosions");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ExplosionPass.NativeFields).TypeHandle);
				var trails = typeof(VolumetricTrailRenderer);
				var clouds = typeof(CloudRenderer);
				var transparencies = typeof(PlanetTransparenciesRenderer);
				var resources = AccessTools.Inner(clouds, "ViewportResources") ?? throw new MissingMemberException(clouds.FullName, "ViewportResources");
				renderTransparencies = Target(transparencies, "RenderTransparencies",
					[typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int), typeof(Celestial), typeof(bool)])
					.CreateDelegate<Func<PlanetTransparenciesRenderer, CommandBuffer, IViewport, int, int, Celestial, bool, bool>>();
				renderTrailsOnly = Target(transparencies, nameof(PlanetTransparenciesRenderer.RenderVolumetricTrails),
					[typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int), typeof(Celestial), typeof(RenderTarget),
					typeof(bool), typeof(bool).MakeByRefType()]).CreateDelegate<DrawTrailsOnly>();
				endComputeWrites = Target(transparencies, "EndComputeWrites", [typeof(CommandBuffer), typeof(RenderTarget), typeof(bool)])
					.CreateDelegate<Action<PlanetTransparenciesRenderer, CommandBuffer, RenderTarget, bool>>();

				var constructor = AccessTools.DeclaredConstructor(trails, [typeof(Renderer), typeof(int), typeof(RenderTarget),
					typeof(VkSampler), typeof(VkSampler), typeof(AtmosphereRenderer), clouds]) ?? throw new MissingMethodException(trails.FullName, ".ctor");
				harmony.Patch(constructor, transpiler: Hook(nameof(SkipEyeRegistration)));

				Type[] volumeArgs = [typeof(CommandBuffer), resources, typeof(Celestial), typeof(int),
					typeof(VkDescriptorSet), typeof(VkDescriptorSet), typeof(ByteSize)];
				harmony.Patch(Target(clouds, "RenderVolumetricTrailsWithUpscaling", volumeArgs), transpiler: Hook(nameof(EnableEyeVolumes)));
				harmony.Patch(Target(clouds, nameof(CloudRenderer.RenderVolumetricTrailsOnly), [typeof(Celestial), typeof(CommandBuffer),
					typeof(IViewport), typeof(int), typeof(int), typeof(VkDescriptorSet), typeof(VkDescriptorSet), typeof(ByteSize)]),
					transpiler: Hook(nameof(EnableEyeVolumes)));
				harmony.Patch(Target(clouds, "RenderVolumetricTrails", volumeArgs), transpiler: Hook(nameof(RouteVolumeDraw)));
				var routeTransparencies = Hook(nameof(RouteEyeTransparencies));
				routeTransparencies.priority = Priority.Last; // Ocean and exhaust match the original atmosphere calls.
				harmony.Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]),
					transpiler: routeTransparencies);
				harmony.Patch(Target(typeof(Program), "OnPreRender", [typeof(double)]), postfix: Hook(nameof(Prepare)));
				harmony.Patch(Target(trails, nameof(VolumetricTrailRenderer.RebuildFrameResources), [typeof(RenderTarget)]), postfix: Hook(nameof(Release)));
				harmony.Patch(Target(trails, nameof(VolumetricTrailRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR explosion patches could not be installed. {error}");
				return false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(ExplosionPassPatches), name));

		private static void Prepare(Program __instance, FrameAcquireResult __result)
		{
			if (__result.Result == FrameResult.Success && !Program.RendererRebuildNeeded && ModInit.openxr is { } xr &&
				ExplosionPass.NativeFields.Desktop(__instance) is { } desktop)
				xr.Explosions.Prepare(xr, desktop);
		}

		private static void Release(VolumetricTrailRenderer __instance) => ModInit.openxr?.Explosions.Release(__instance);

		private static Celestial? GetExplosionParent(IViewport viewport)
		{
			return ModInit.openxr is { } xr && xr.TryGetStereoEye(viewport, out _, out _) &&
				viewport.GetCamera().NearbyCelestial is { } parent && xr.Explosions.CanRender(xr, viewport, parent) ? parent : null;
		}

		private static bool ShowAtmosphereOrExplosions(IViewport viewport) =>
			GameSettings.ShowAtmosphere() || GetExplosionParent(viewport) != null;

		private static void RecordEyeTransparencies(PlanetTransparenciesRenderer renderer, CommandBuffer commandBuffer,
			IViewport viewport, int frameIndex, int frameNumber)
		{
			var parent = GetExplosionParent(viewport);
			if (GameSettings.ShowAtmosphere())
			{
				if (parent == null)
					renderer.RenderAtmosphereAndClouds(commandBuffer, viewport, frameIndex, frameNumber);
				else
					renderTransparencies(renderer, commandBuffer, viewport, frameIndex, frameNumber, parent, true);
			}
			else if (parent != null)
			{
				// The native atmosphere block has already transitioned the eye depth.
				// Use the standalone draw with secondary targets, including its barriers.
				var target = viewport.OffscreenTarget;
				bool firstPlanet = true;
				renderTrailsOnly(renderer, commandBuffer, viewport, frameIndex, frameNumber, parent, target, true, ref firstPlanet);
				endComputeWrites(renderer, commandBuffer, target, firstPlanet);
			}
		}

		private static void RegisterDesktopRenderer(CloudRenderer clouds, VolumetricTrailRenderer renderer)
		{
			if (renderer is not ExplosionPass.EyeRenderer)
				clouds.SetVolumetricTrailRenderer(renderer);
		}

		private static bool AllowVolumes(IViewport viewport, Celestial parent) =>
			viewport.IsMain() || (ModInit.openxr is { } xr && xr.Explosions.CanRender(xr, viewport, parent));

		private static bool RecordVolumes(VolumetricTrailRenderer renderer, CommandBuffer commandBuffer, IViewport viewport,
			Celestial parent, int frameIndex, VkDescriptorSet luts, VkDescriptorSet atmosphere, ByteSize offset, UpscalingContext upscaling) =>
			viewport.IsMain()
				? renderer.RenderWithUpscaling(commandBuffer, viewport, parent, frameIndex, luts, atmosphere, offset, upscaling)
				: ModInit.openxr is { } xr && xr.Explosions.Render(xr, renderer, commandBuffer, viewport, parent, frameIndex, luts, atmosphere, offset, upscaling);

		private static IEnumerable<CodeInstruction> SkipEyeRegistration(IEnumerable<CodeInstruction> instructions) =>
			ReplaceCall(instructions, Target(typeof(CloudRenderer), nameof(CloudRenderer.SetVolumetricTrailRenderer), [typeof(VolumetricTrailRenderer)]),
				nameof(RegisterDesktopRenderer));

		private static IEnumerable<CodeInstruction> RouteVolumeDraw(IEnumerable<CodeInstruction> instructions) =>
			ReplaceCall(instructions, Target(typeof(VolumetricTrailRenderer), nameof(VolumetricTrailRenderer.RenderWithUpscaling), drawArgs),
				nameof(RecordVolumes));

		private static IEnumerable<CodeInstruction> RouteEyeTransparencies(IEnumerable<CodeInstruction> instructions)
		{
			var atmosphere = Target(typeof(PlanetTransparenciesRenderer), nameof(PlanetTransparenciesRenderer.RenderAtmosphereAndClouds),
				[typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int)]);
			var codes = ReplaceCall(instructions, atmosphere, nameof(RecordEyeTransparencies)).ToList();
			var eyeTransparencies = AccessTools.DeclaredMethod(typeof(ExplosionPassPatches), nameof(RecordEyeTransparencies));
			int drawIndex = codes.FindIndex(code => code.Calls(eyeTransparencies));
			var showAtmosphere = Target(typeof(GameSettings), nameof(GameSettings.ShowAtmosphere), []);
			var gate = codes.Where(code => code.Calls(showAtmosphere)).ToArray();
			if (gate.Length != 1 || gate[0].labels.Count != 0 || gate[0].blocks.Count != 0)
				throw new InvalidOperationException("Expected one secondary atmosphere gate after the opaque draw.");

			int gateIndex = codes.IndexOf(gate[0]);
			var beginRendering = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.BeginRendering));
			var endRendering = Target(typeof(RenderTarget), nameof(RenderTarget.EndRendering),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			var depthSampledRead = AccessTools.DeclaredField(typeof(ImageBarrierInfo.Presets), nameof(ImageBarrierInfo.Presets.DepthSampledReadC));
			var lastScope = codes.Take(drawIndex).LastOrDefault(code => code.Calls(beginRendering) || code.Calls(endRendering));
			if (drawIndex <= gateIndex || lastScope?.Calls(endRendering) != true ||
				!codes.Skip(gateIndex + 1).Take(drawIndex - gateIndex - 1).Any(code => code.LoadsField(depthSampledRead)))
				throw new InvalidOperationException("Expected the secondary atmosphere draw after opaque rendering and a resolved depth transition.");

			gate[0].operand = AccessTools.DeclaredMethod(typeof(ExplosionPassPatches), nameof(ShowAtmosphereOrExplosions));
			codes.Insert(gateIndex, new CodeInstruction(OpCodes.Ldarg_2));
			return codes;
		}

		private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions, MethodInfo native, string replacement)
		{
			var codes = instructions.ToList();
			var matches = codes.Where(code => code.Calls(native)).ToArray();
			if (matches.Length != 1)
				throw new InvalidOperationException($"Expected one call to {native.Name} for XR explosions.");
			matches[0].opcode = OpCodes.Call;
			matches[0].operand = AccessTools.DeclaredMethod(typeof(ExplosionPassPatches), replacement);
			return codes;
		}

		private static IEnumerable<CodeInstruction> EnableEyeVolumes(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			var resources = AccessTools.Inner(typeof(CloudRenderer), "ViewportResources");
			var isMain = AccessTools.DeclaredField(resources, "IsMain") ?? throw new MissingFieldException("ViewportResources.IsMain");
			var viewport = AccessTools.DeclaredField(resources, "Viewport") ?? throw new MissingFieldException("ViewportResources.Viewport");
			var matches = codes.Where(code => code.LoadsField(isMain)).ToArray();
			if (matches.Length != 1 || viewport.FieldType != typeof(IViewport))
				throw new InvalidOperationException($"Expected one native viewport gate in {__originalMethod.Name}.");

			var gate = matches[0];
			gate.operand = viewport;
			codes.InsertRange(codes.IndexOf(gate) + 1,
				[new CodeInstruction(__originalMethod.Name == nameof(CloudRenderer.RenderVolumetricTrailsOnly) ? OpCodes.Ldarg_1 : OpCodes.Ldarg_3),
				CodeInstruction.Call(typeof(ExplosionPassPatches), nameof(AllowVolumes))]);
			return codes;
		}
	}
}
