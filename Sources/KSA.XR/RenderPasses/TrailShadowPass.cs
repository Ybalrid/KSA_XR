using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Rendering;
using RenderCore;

namespace KSA.XR.RenderPasses
{
	internal sealed class TrailShadowPass
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, VolumetricTrailShadowCascades> Cascades =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, VolumetricTrailShadowCascades>("_shadowCascades");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, Celestial?> PreparedParent =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, Celestial?>("_preparedParent");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, int> PreparedFrameIndex =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, int>("_preparedFrameIndex");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, ByteSize> ParamsOffset =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, ByteSize>("_preparedParamsDynamicOffset");
			internal static readonly AccessTools.FieldRef<VolumetricTrailRenderer, MappedMemory> ParamsMemory =
				AccessTools.FieldRefAccess<VolumetricTrailRenderer, MappedMemory>("_paramsMemory");
		}

		internal readonly record struct Maps(RenderImage? MomentsA, RenderImage? MomentsB,
			VkImage ImageA, VkImage ImageB, int GenerationA, int GenerationB)
		{
			internal bool InReadLayout => MomentsA?.GetState(0).Layout == VkImageLayout.General &&
				MomentsB?.GetState(0).Layout == VkImageLayout.General;

			internal bool Covers(int cascades, int resolution) =>
				cascades > 0 && cascades <= VolumetricTrailShadowCascades.MAX_SHADOW_CASCADES && resolution > 0 &&
				MomentsA is { } a && MomentsB is { } b && a.ArrayLayers >= cascades && b.ArrayLayers >= cascades &&
				a.Width == resolution && a.Height == resolution && b.Width == resolution && b.Height == resolution;

			internal void MakeReadable(CommandBuffer commandBuffer)
			{
				if (MomentsA is not { } a || MomentsB is not { } b || InReadLayout) return;
				commandBuffer.PipelineBarrier2(a, ImageBarrierInfo.Presets.StorageReadFc);
				commandBuffer.PipelineBarrier2(b, ImageBarrierInfo.Presets.StorageReadFc);
			}
		}

		internal static Maps GetMaps(VolumetricTrailRenderer desktop)
		{
			if (!TrailShadowPassPatches.Installed) return default;
			var cascades = NativeFields.Cascades(desktop);
			return cascades.MomentsA is { } a && cascades.MomentsB is { } b && a.Image.VkHandle != 0 && b.Image.VkHandle != 0
				? new(a, b, a.Image, b.Image, a.Generation, b.Generation) : default;
		}

		private readonly record struct Sample(VolumetricTrailRenderer Desktop, Celestial Parent, CommandBuffer CommandBuffer,
			ulong GameFrame, int ResourceFrame, Maps Images, double3 ParentInDesktop, VolumetricTrailData Data, int HandleA, int HandleB);

		private Sample? sample;

		internal void Clear() => sample = null;

		internal void Capture(VolumetricTrailRenderer desktop, CommandBuffer commandBuffer, IViewport viewport, Celestial? parent, int frameIndex)
		{
			sample = null;
			if (!viewport.IsMain() || parent == null || !PreparedFor(desktop, parent, frameIndex)) return;

			var images = GetMaps(desktop);
			var data = Parameters(desktop);
			if (!images.Covers(data.ShadowCascadeCount, data.ShadowCascadeResolution) || !images.InReadLayout) return;

			ref var lighting = ref GlobalShaderBindings.LightingData(viewport.ShaderSlot);
			if (lighting.TrailShadowCascadeCount != data.ShadowCascadeCount || lighting.TrailShadowMomentsHandleA < 0 ||
				lighting.TrailShadowMomentsHandleB < 0) return;

			// The desktop call has finished recording the cascade writes and its
			// native barrier to fragment and compute reads on this command buffer.
			sample = new(desktop, parent, commandBuffer, Program.FrameNumber, frameIndex, images,
				viewport.GetCamera().GetPositionEgo(parent), data, lighting.TrailShadowMomentsHandleA, lighting.TrailShadowMomentsHandleB);
		}

		internal void PublishEyeLighting(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			ref var lighting = ref GlobalShaderBindings.LightingData(viewport.ShaderSlot);
			lighting.TrailShadowCascadeCount = 0;
			var camera = viewport.GetCamera();
			if (!TryGetSample(commandBuffer, camera.NearbyCelestial, frameIndex, out var current)) return;

			var data = RebaseCascades(current.Data, camera.GetPositionEgo(current.Parent) - current.ParentInDesktop);
			lighting.TrailShadowCascadeCount = data.ShadowCascadeCount;
			lighting.TrailShadowMomentsHandleA = current.HandleA;
			lighting.TrailShadowMomentsHandleB = current.HandleB;
			lighting.TrailShadowMomentBias = data.ShadowMomentBias;
			lighting.TrailShadowLightRight = new float4(data.ShadowLightRight.XYZ, data.ShadowCascadeResolution);
			lighting.TrailShadowLightUp = data.ShadowLightUp;
			lighting.TrailShadowLightDirection = data.ShadowLightDirection;
			lighting.TrailShadowCascadeCenters = data.ShadowCascadeCenters;
			lighting.TrailShadowCascadeDepthRanges = data.ShadowCascadeDepthRanges;
		}

		internal void ApplyToVolume(VolumetricTrailPass.EyeRenderer eye, CommandBuffer commandBuffer, IViewport viewport, Celestial parent, int frameIndex)
		{
			if (eye.ShadowMaps.MomentsA == null || !PreparedFor(eye, parent, frameIndex)) return;
			if (!TryGetSample(commandBuffer, parent, frameIndex, out var current) || eye.ShadowMaps != current.Images)
			{
				// Raymarch descriptors still bind the images on frames with zero cascades.
				// KSA may skip its desktop shadow pass before the arrays' first use.
				eye.ShadowMaps.MakeReadable(commandBuffer);
				return;
			}

			var data = RebaseCascades(current.Data, viewport.GetCamera().GetPositionEgo(parent) - current.ParentInDesktop);
			ref var parameters = ref Parameters(eye);
			parameters.ShadowCascadeCount = data.ShadowCascadeCount;
			parameters.ShadowCascadeResolution = data.ShadowCascadeResolution;
			parameters.ShadowMomentBias = data.ShadowMomentBias;
			parameters.ShadowLightRight = data.ShadowLightRight;
			parameters.ShadowLightUp = data.ShadowLightUp;
			parameters.ShadowLightDirection = data.ShadowLightDirection;
			parameters.ShadowCascadeCenters = data.ShadowCascadeCenters;
			parameters.ShadowCascadeDepthRanges = data.ShadowCascadeDepthRanges;
		}

		private bool TryGetSample(CommandBuffer commandBuffer, Celestial? parent, int frameIndex, out Sample current)
		{
			current = sample.GetValueOrDefault();
			return sample.HasValue && current.GameFrame == Program.FrameNumber && current.ResourceFrame == frameIndex &&
				current.CommandBuffer.VkHandle == commandBuffer.VkHandle && ReferenceEquals(current.Parent, parent) &&
				current.Images == GetMaps(current.Desktop);
		}

		private static bool PreparedFor(VolumetricTrailRenderer renderer, Celestial parent, int frameIndex) =>
			ReferenceEquals(NativeFields.PreparedParent(renderer), parent) && NativeFields.PreparedFrameIndex(renderer) == frameIndex;

		private static ref VolumetricTrailData Parameters(VolumetricTrailRenderer renderer) =>
			ref NativeFields.ParamsMemory(renderer).Offset(NativeFields.ParamsOffset(renderer)).As<VolumetricTrailData>();

		private static VolumetricTrailData RebaseCascades(VolumetricTrailData data, double3 parentDelta)
		{
			// The same parent is expressed relative to each camera. Its difference
			// translates the centers into the eye origin without rotating the light basis.
			for (int i = 0; i < data.ShadowCascadeCount; ++i)
			{
				var center = data.ShadowCascadeCenters[i];
				var position = new double3(center.X, center.Y, center.Z) + parentDelta;
				data.ShadowCascadeCenters[i] = new float4(float3.Pack(position, Pack.Float.Truncate), center.W);
			}
			return data;
		}
	}

	internal static class TrailShadowPassPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.trail-shadows");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(TrailShadowPass.NativeFields).TypeHandle);
				harmony.Patch(Target(typeof(VolumetricTrailRenderer), "CreateFrameResources", []), transpiler: Hook(nameof(BindDesktopMaps)));
				harmony.Patch(Target(typeof(Program), "RenderGame", [typeof(AcquiredFrame), typeof(double)]),
					transpiler: Hook(nameof(CaptureAfterShadowPass)));
				harmony.Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]),
					prefix: Hook(nameof(PublishEyeLighting)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR trail shadow patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(TrailShadowPassPatches), name));

		private static void PublishEyeLighting(CommandBuffer __0, IViewport __1, int __2)
		{
			if (ModInit.openxr is { } xr && xr.TryGetStereoEye(__1, out _, out _))
				xr.VolumetricTrails.Shadows.PublishEyeLighting(__0, __1, __2);
		}

		private static void RecordDesktopShadows(VolumetricTrailRenderer desktop, CommandBuffer commandBuffer,
			IViewport viewport, Celestial? parent, int frameIndex)
		{
			desktop.PrepareAndRenderShadowCascades(commandBuffer, viewport, parent, frameIndex);
			ModInit.openxr?.VolumetricTrails.CaptureShadows(desktop, commandBuffer, viewport, parent, frameIndex);
		}

		private static RenderImage GetMomentsA(VolumetricTrailRenderer renderer) =>
			(renderer as VolumetricTrailPass.EyeRenderer)?.ShadowMaps.MomentsA ?? TrailShadowPass.NativeFields.Cascades(renderer).MomentsA;

		private static RenderImage GetMomentsB(VolumetricTrailRenderer renderer) =>
			(renderer as VolumetricTrailPass.EyeRenderer)?.ShadowMaps.MomentsB ?? TrailShadowPass.NativeFields.Cascades(renderer).MomentsB;

		private static IEnumerable<CodeInstruction> CaptureAfterShadowPass(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var prepare = Target(typeof(VolumetricTrailRenderer), nameof(VolumetricTrailRenderer.PrepareAndRenderShadowCascades),
				[typeof(CommandBuffer), typeof(IViewport), typeof(Celestial), typeof(int)]);
			var end = Target(typeof(GpuProfiler), nameof(GpuProfiler.EndFrame), [typeof(CommandBuffer)]);
			int index = codes.FindIndex(code => code.Calls(prepare));
			if (index < 0 || codes.FindIndex(code => code.Calls(end)) <= index || codes.Count(code => code.Calls(prepare)) != 1)
				throw new InvalidOperationException("Expected desktop trail shadows before the end of the game command buffer.");
			codes[index].opcode = OpCodes.Call;
			codes[index].operand = AccessTools.DeclaredMethod(typeof(TrailShadowPassPatches), nameof(RecordDesktopShadows));
			return codes;
		}

		private static IEnumerable<CodeInstruction> BindDesktopMaps(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var cascades = AccessTools.DeclaredField(typeof(VolumetricTrailRenderer), "_shadowCascades");
			Replace(nameof(VolumetricTrailShadowCascades.MomentsA), nameof(GetMomentsA));
			Replace(nameof(VolumetricTrailShadowCascades.MomentsB), nameof(GetMomentsB));
			return codes;

			void Replace(string property, string replacement)
			{
				var getter = AccessTools.PropertyGetter(typeof(VolumetricTrailShadowCascades), property);
				int index = codes.FindIndex(code => code.Calls(getter));
				if (index < 2 || !codes[index - 2].IsLdarg(0) || !codes[index - 1].LoadsField(cascades) ||
					codes.Count(code => code.Calls(getter)) != 1)
					throw new InvalidOperationException($"Expected one native trail raymarch binding for {property}.");
				codes[index - 1].opcode = OpCodes.Nop;
				codes[index - 1].operand = null;
				codes[index].opcode = OpCodes.Call;
				codes[index].operand = AccessTools.DeclaredMethod(typeof(TrailShadowPassPatches), replacement);
			}
		}
	}
}
