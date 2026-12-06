using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Atmosphere.Rendering;
using KSA.Atmosphere.Rendering.ShaderStructs;
using KSA.Rendering;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class CloudShadowPass : IDisposable
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Program, PlanetTransparenciesRenderer?> Transparencies =
				AccessTools.FieldRefAccess<Program, PlanetTransparenciesRenderer?>("_planetTransparenciesRenderer");
			internal static readonly AccessTools.FieldRef<Program, CloudShadowsRenderer?> Desktop =
				AccessTools.FieldRefAccess<Program, CloudShadowsRenderer?>("_cloudShadowsRenderer");
			internal static readonly AccessTools.FieldRef<CloudRenderer, RenderImage?> Noise =
				AccessTools.FieldRefAccess<CloudRenderer, RenderImage?>("_worleyNoise3dTarget");
			internal static readonly AccessTools.FieldRef<CloudShadowRenderData, MappedMemory> DynamicData =
				AccessTools.FieldRefAccess<CloudShadowRenderData, MappedMemory>("_dynamicShadowDataMemory");
			internal static readonly Func<CloudShadowsRenderer, Celestial, CloudShadowRenderData?> ShadowData =
				(AccessTools.DeclaredMethod(typeof(CloudShadowsRenderer), "GetShadowData", [typeof(Celestial)])
					?? throw new MissingMethodException(typeof(CloudShadowsRenderer).FullName, "GetShadowData"))
					.CreateDelegate<Func<CloudShadowsRenderer, Celestial, CloudShadowRenderData?>>();
		}

		internal readonly record struct CloudInputs(CloudShadowsRenderer Desktop, AtmosphericBody Body, CloudLayerRenderData[] Layers,
			RenderImage Noise, int NoiseGeneration, CloudShadowRenderData DesktopData, GameSettings.CloudShadows Quality);

		internal readonly record struct VolumeSample(AtmosphericBody Body, int ResourceFrame, CommandBuffer CommandBuffer,
			double3 DesktopOriginEcl, int Handle, float4x4 DesktopToVolume, float4 Origin, float BottomRadius, float TopRadius)
		{
			internal void Apply(int shaderSlot, double3 eyeOriginEcl)
			{
				var delta = eyeOriginEcl - DesktopOriginEcl;
				var rebasedOrigin = new double3(Origin.X, Origin.Y, Origin.Z) - delta;
				ref var lighting = ref GlobalShaderBindings.LightingData(shaderSlot);
				lighting.EgoToCloudShadowVolume = float4x4.CreateTranslation(float3.Pack(delta, Pack.Float.Truncate)) * DesktopToVolume;
				lighting.CloudShadowVolumeOrigin = new(float3.Pack(rebasedOrigin, Pack.Float.Truncate), Origin.W);
				lighting.CloudShadowBottomRadius = BottomRadius;
				lighting.CloudShadowTopRadius = TopRadius;
				lighting.CloudShadowVolumeHandle = Handle;
			}
		}

		private readonly record struct CloudSample(ulong GameFrame, int ResourceFrame, CommandBuffer CommandBuffer,
			int DesktopSlot, double3 DesktopOriginEcl, DynamicShadowDataArray Uniforms);

		internal CloudInputs Inputs { get; }
		private readonly CloudShadowsRenderer eyeRenderer;
		private readonly CloudShadowRenderData eyeData;
		private readonly int frameCount;
		private CloudSample? sample;

		internal static CloudInputs? FindInputs(Program program, IViewport? viewport)
		{
			if (viewport == null || !viewport.HasAny(ViewportOptionFlags.RenderClouds) ||
				viewport.GetCamera().NearbyCelestial is not AtmosphericBody { RenderClouds: true } body ||
				NativeFields.Transparencies(program)?.GetCloudRenderer() is not { } clouds ||
				!clouds._planetToCloudRenderData.TryGetValue(body.Hash, out var layers) ||
				layers.Length is 0 or > CloudShadowsRenderer.MAX_CLOUD_SHADOWS_PER_PLANET ||
				NativeFields.Noise(clouds) is not { } noise || noise.Image.VkHandle == 0 ||
				NativeFields.Desktop(program) is not { } desktop || NativeFields.ShadowData(desktop, body) is not { } desktopData)
				return null;

			return new(desktop, body, layers, noise, noise.Generation, desktopData, GameSettings.Current.Graphics.CloudShadows);
		}

		internal CloudShadowPass(Renderer renderer, PrePassData prepass, CloudInputs inputs)
		{
			Inputs = inputs;
			frameCount = renderer.MaxFramesInFlight;
			// The native constructor sizes both screen targets and the downscale
			// dispatch from the supplied prepass depth. It owns their bindings.
			eyeRenderer = new(renderer, frameCount, prepass);
			try
			{
				// Each eye needs its own dynamic UBO. The cloud textures and noise
				// in the planet descriptor come from the existing cloud renderer.
				eyeRenderer.PopulatePlanets(new() { [inputs.Body.Hash] = inputs.Layers }, inputs.Noise);
				eyeData = NativeFields.ShadowData(eyeRenderer, inputs.Body)
					?? throw new InvalidOperationException("KSA did not create the eye's cloud-shadow data.");
			}
			catch
			{
				eyeRenderer.Dispose();
				throw;
			}
		}

		internal bool AppliesTo(IViewport viewport) => viewport.HasAny(ViewportOptionFlags.RenderClouds) &&
			ReferenceEquals(viewport.GetCamera().NearbyCelestial, Inputs.Body);

		internal void Capture(CloudShadowsRenderer desktop, KeyHash body, int frameIndex, CloudLayerRenderData[] layers, int shaderSlot,
			CommandBuffer commandBuffer, IViewport viewport)
		{
			if (!ReferenceEquals(desktop, Inputs.Desktop) || !body.Equals(Inputs.Body.Hash) ||
				!ReferenceEquals(layers, Inputs.Layers) ||
				!ReferenceEquals(NativeFields.ShadowData(desktop, Inputs.Body), Inputs.DesktopData) ||
				Inputs.NoiseGeneration != Inputs.Noise.Generation || (uint)frameIndex >= (uint)frameCount)
				return;

			sample = new(Program.FrameNumber, frameIndex, commandBuffer, shaderSlot, viewport.GetCamera().PositionEcl,
				Uniforms(Inputs.DesktopData, frameIndex));
		}

		internal void Render(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, VolumeSample? volume)
		{
			if (sample is not { } ready || ready.GameFrame != Program.FrameNumber || ready.ResourceFrame != frameIndex ||
				ready.CommandBuffer.VkHandle != commandBuffer.VkHandle || !AppliesTo(viewport)) return;

			ref var eyeUniforms = ref Uniforms(eyeData, frameIndex);
			eyeUniforms = ready.Uniforms;
			// The shader reconstructs positions relative to this eye. Convert
			// them to the desktop cloud origin before the native cloud transform.
			var eyeOrigin = viewport.GetCamera().PositionEcl;
			var toDesktopOrigin = double4x4.CreateTranslation(eyeOrigin - ready.DesktopOriginEcl);
			for (int layer = 0; layer < Inputs.Layers.Length; ++layer)
				eyeUniforms[layer].WorldToCloud = float4x4.Pack(toDesktopOrigin * Inputs.Layers[layer].GetWorldToCloud(ready.DesktopSlot));

			// Use the desktop's selected density volume for KSA's near-field blend.
			// Its native barriers make the volume readable in this command buffer.
			if (volume is { } source && ReferenceEquals(source.Body, Inputs.Body) &&
				source.ResourceFrame == frameIndex && source.CommandBuffer.VkHandle == commandBuffer.VkHandle)
				source.Apply(viewport.ShaderSlot, eyeOrigin);

			// Native recording publishes both screen handles into this eye's
			// lighting UBO and leaves the shadow image ready for scene shading.
			eyeRenderer.RenderScreenShadows(commandBuffer, viewport, frameIndex);
		}

		private static ref DynamicShadowDataArray Uniforms(CloudShadowRenderData data, int frameIndex)
		{
			var memory = NativeFields.DynamicData(data).Offset(frameIndex * CloudShadowRenderData.DynamicUboStride);
			return ref memory.As<DynamicShadowDataArray>();
		}

		public void Dispose() => eyeRenderer.Dispose();
	}

	internal static class CloudShadowPassPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.cloudShadows");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(CloudShadowPass.NativeFields).TypeHandle);
				var render = AccessTools.DeclaredMethod(typeof(CloudRenderer), nameof(CloudRenderer.RenderWithCompute),
					[typeof(AtmosphericBody), typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int),
						typeof(VkDescriptorSet), typeof(VkDescriptorSet), typeof(Brutal.ByteSize), typeof(bool).MakeByRefType()])
					?? throw new MissingMethodException(typeof(CloudRenderer).FullName, nameof(CloudRenderer.RenderWithCompute));
				var updateVolume = AccessTools.DeclaredMethod(typeof(CloudRenderer), nameof(CloudRenderer.UpdateShadowVolume),
					[typeof(AtmosphericBody), typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					?? throw new MissingMethodException(typeof(CloudRenderer).FullName, nameof(CloudRenderer.UpdateShadowVolume));
				harmony.Patch(render, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(CloudShadowPassPatches), nameof(InsertCapture))));
				harmony.Patch(updateVolume, postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(CloudShadowPassPatches), nameof(CaptureVolume))));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR screen-space cloud shadow patch could not be installed. {error}");
				return Installed = false;
			}
		}

		private static void UpdateAndCapture(CloudShadowsRenderer desktop, KeyHash body, int frameIndex, CloudLayerRenderData[] layers,
			int shaderSlot, CommandBuffer commandBuffer, IViewport viewport)
		{
			desktop.UpdateCloudShadowsDynamicData(body, frameIndex, layers, shaderSlot);
			if (ReferenceEquals(Program.MainViewport, viewport) && viewport.ShaderSlot == shaderSlot && ModInit.openxr is { } xr)
				xr.ScenePrepass.CaptureCloudShadows(desktop, body, frameIndex, layers, shaderSlot, commandBuffer, viewport);
		}

		private static void CaptureVolume(AtmosphericBody __0, CommandBuffer __1, IViewport __2, int __3, bool __result)
		{
			if (__result && ModInit.openxr is { } xr && ReferenceEquals(__2, Program.MainViewport))
				xr.ScenePrepass.CaptureCloudShadowVolume(__0, __1, __2, __3);
		}

		private static IEnumerable<CodeInstruction> InsertCapture(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var update = AccessTools.DeclaredMethod(typeof(CloudShadowsRenderer), nameof(CloudShadowsRenderer.UpdateCloudShadowsDynamicData),
				[typeof(KeyHash), typeof(int), typeof(CloudLayerRenderData[]), typeof(int)]);
			int index = codes.FindIndex(code => code.Calls(update));
			if (index < 0 || codes.Count(code => code.Calls(update)) != 1)
				throw new InvalidOperationException("Expected one cloud-shadow uniform update in KSA's cloud rendering.");

			var commandBuffer = new CodeInstruction(OpCodes.Ldarg_2);
			var call = codes[index];
			commandBuffer.labels.AddRange(call.labels);
			commandBuffer.blocks.AddRange(call.blocks);
			call.labels.Clear();
			call.blocks.Clear();
			codes.InsertRange(index, [commandBuffer, new(OpCodes.Ldarg_3)]);
			call.opcode = OpCodes.Call;
			call.operand = AccessTools.DeclaredMethod(typeof(CloudShadowPassPatches), nameof(UpdateAndCapture));
			return codes;
		}
	}
}
