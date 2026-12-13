using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using KSA.Rendering.Lighting.Rendering.ShaderStructs;
using KSA.Rendering.Lighting.ShaderStructs;
using NativeLights = Brutal.Collections.NativeList<KSA.Rendering.Lighting.Light>;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class ClusteredLightPass : IDisposable
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<ClusteredLightSystem, NativeLights> Lights =
				AccessTools.FieldRefAccess<ClusteredLightSystem, NativeLights>("_lightCollection");
			internal static readonly AccessTools.FieldRef<ClusteredLightSystem, VkDescriptorSet> SecondarySet =
				AccessTools.FieldRefAccess<ClusteredLightSystem, VkDescriptorSet>("<SecondaryDescriptorSet>k__BackingField");
			internal static readonly AccessTools.FieldRef<ClusteredLightSystem, LightShadowData[]> ShadowData =
				AccessTools.FieldRefAccess<ClusteredLightSystem, LightShadowData[]>("_shadowData");
			internal static readonly AccessTools.FieldRef<ClusteredLightSystem, ClusteredLightSystemSettings> Settings =
				AccessTools.FieldRefAccess<ClusteredLightSystem, ClusteredLightSystemSettings>("_settings");
		}

		internal readonly record struct ShadowSample(LightSystemShadowMap Atlas, double3 Origin, ulong Frame,
			int FrameIndex, CommandBuffer CommandBuffer)
		{
			internal bool Matches(ClusteredLightSystem source, CommandBuffer commandBuffer, int frameIndex) =>
				Frame == Program.FrameNumber && FrameIndex == frameIndex && CommandBuffer.Equals(commandBuffer) &&
				ReferenceEquals(Atlas, source.ShadowMap) && HasLocalShadows(source);
		}

		internal ClusteredLightSystem Source { get; }
		private readonly ClusteredLightSystem lighting;
		private readonly PrePassData prepass;
		private VkDescriptorSet? savedSecondarySet;

		internal ClusteredLightPass(PrePassData prepass, ClusteredLightSystem source)
		{
			Source = source;
			this.prepass = prepass;
			var previous = ClusteredLightPassPatches.EyePrepass;
			ClusteredLightPassPatches.EyePrepass = prepass;
			try
			{
				var program = Program.Instance;
				lighting = new(program, program.TextureSystem, source.Settings.SamplerHandle);
			}
			finally { ClusteredLightPassPatches.EyePrepass = previous; }
		}

		internal bool NeedsPrepass(IViewport viewport) =>
			ReferenceEquals(Program.LightSystem, Source) && !Source.Lights.IsEmpty &&
			viewport.LightMode == ViewportLightMode.Forward && viewport.GetCamera().FramebufferSize == viewport.Size;

		internal static bool HasLocalShadows(ClusteredLightSystem source) =>
			ClusteredLightSystem.EnableShadows && source.ShadowMap is { AtlasSize: > 1, RegisteredShadowCount: > 0 };

		internal void Render(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, ShadowSample? shadows)
		{
			var eyeOrigin = viewport.GetCamera().PositionEcl;
			int shadowCount = PrepareShadows(commandBuffer, frameIndex, eyeOrigin, shadows);

			// KSA has already gathered the current desktop light list in camera-relative ECL.
			// Rebase before native packing so the positions and depth bins use the eye camera.
			var delta = Program.MainViewport.GetCamera().PositionEcl - eyeOrigin;
			lighting.ClearLights();
			var eyeLights = NativeFields.Lights(lighting);
			foreach (var sourceLight in Source.Lights)
			{
				var light = sourceLight;
				light.Position += delta;
				if (light.ShadowIndex >= (uint)shadowCount) light.ShadowIndex = Light.INVALID_SHADOW_INDEX;
				eyeLights.Add(light);
			}

			var previous = ClusteredLightPassPatches.EyePrepass;
			ClusteredLightPassPatches.EyePrepass = prepass;
			try { lighting.UpdateRenderResources(viewport, frameIndex); }
			finally { ClusteredLightPassPatches.EyePrepass = previous; }

			// These descriptors use the depth-only layout in KSA's compute pipelines.
			commandBuffer.PipelineBarrier2(prepass.DepthTextureForSampling,
				new ImageBarrierInfo(VkImageLayout.DepthReadOnlyOptimal, VkAccessFlags2.ShaderReadBit, VkPipelineStageFlags2.ComputeShaderBit));
			commandBuffer.PipelineBarrier2(prepass.NormalTextureForSampling, ImageBarrierInfo.Presets.SampledReadC);
			lighting.DispatchComputePasses(commandBuffer, viewport, frameIndex);

			// The secondary set has the same layout as the full lighting set. Switch
			// the handle for the remaining draws of this viewport. The recorded
			// commands and the eye's uniform slot keep their values through submission.
			savedSecondarySet = Source.SecondaryDescriptorSet;
			NativeFields.SecondarySet(Source) = lighting.DescriptorSet;
			GlobalShaderBindings.LightingData(viewport.ShaderSlot).HasLightPrePass = 1;
		}

		private int PrepareShadows(CommandBuffer commandBuffer, int frameIndex, double3 eyeOrigin, ShadowSample? shadows)
		{
			var atlas = lighting.ShadowMap;
			int shadowCount = 0;
			if (shadows is { } sample && sample.Matches(Source, commandBuffer, frameIndex))
			{
				shadowCount = CopyShadowData(sample, eyeOrigin);
				if (shadowCount > 0) atlas = sample.Atlas;
			}
			if (shadowCount == 0) atlas.EnsureReadyForSampling(commandBuffer);

			ref var settings = ref NativeFields.Settings(lighting);
			var desktopSettings = Source.Settings;
			settings.SamplerHandle = desktopSettings.SamplerHandle;
			settings.Bias = desktopSettings.Bias;
			settings.TextureHandle = atlas.TextureHandle;
			settings.AtlasSize = atlas.AtlasSize;
			settings.AtlasTexelSize = 1f / atlas.AtlasSize;
			return shadowCount;
		}

		private int CopyShadowData(ShadowSample sample, double3 eyeOrigin)
		{
			var source = NativeFields.ShadowData(Source);
			int count = sample.Atlas.RegisteredShadowCount;
			if (count > source.Length) return 0;

			// The native transient buffer and compute binding reserve the full shadow
			// table even with shadows disabled. Grow the CPU table used by its upload.
			ref var destination = ref NativeFields.ShadowData(lighting);
			if (destination.Length < count) Array.Resize(ref destination, source.Length);

			// Match the atlas's desktop ECL origin before applying each light VP.
			// BRUTAL uses row vectors. Subtract the origins in double precision.
			var translation = float4x4.CreateTranslation(float3.Pack(eyeOrigin - sample.Origin, Pack.Float.Truncate));
			for (int i = 0; i < count; ++i)
			{
				var data = source[i];
				data.ShadowMatrix0 = translation * data.ShadowMatrix0;
				data.ShadowMatrix1 = translation * data.ShadowMatrix1;
				data.ShadowMatrix2 = translation * data.ShadowMatrix2;
				data.ShadowMatrix3 = translation * data.ShadowMatrix3;
				destination[i] = data;
			}
			return count;
		}

		internal void RestoreBinding()
		{
			if (savedSecondarySet is not { } native) return;
			NativeFields.SecondarySet(Source) = native;
			savedSecondarySet = null;
		}

		public void Dispose()
		{
			RestoreBinding();
			lighting.Dispose();
		}
	}

	internal static class ClusteredLightPassPatches
	{
		internal static bool Installed { get; private set; }

		// Native allocation and light packing both run synchronously on the render thread.
		[ThreadStatic] internal static PrePassData? EyePrepass;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.clusteredLights");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ClusteredLightPass.NativeFields).TypeHandle);
				var system = typeof(ClusteredLightSystem);
				var constructor = AccessTools.DeclaredConstructor(system, [typeof(RenderCore.IGlobalRenderSystem), typeof(GpuTextureSystem), typeof(int)])
					?? throw new MissingMethodException(system.FullName, ".ctor");
				harmony.Patch(constructor, transpiler: Hook(nameof(UseEyeInputs)));
				harmony.Patch(Target(system, "CreateLightPrePassImages", []), transpiler: Hook(nameof(UseEyeExtent)));
				harmony.Patch(Target(system, nameof(ClusteredLightSystem.PackLightsAndShadows), [typeof(Camera)]),
					transpiler: Hook(nameof(ReuseShadowIndices)));
				harmony.Patch(Target(system, nameof(ClusteredLightSystem.RenderShadowPass), [typeof(CommandBuffer), typeof(IViewport), typeof(int)]),
					postfix: Hook(nameof(CaptureShadows)));
				harmony.Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]),
					finalizer: Hook(nameof(RestoreBinding)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR clustered lighting patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) =>
			new(AccessTools.DeclaredMethod(typeof(ClusteredLightPassPatches), name)
				?? throw new MissingMethodException(typeof(ClusteredLightPassPatches).FullName, name));

		private static void RestoreBinding(IViewport __1)
		{
			if (ModInit.openxr is not { } xr) return;
			int eye = xr.GetRecordingEyeIndex(__1);
			if (eye >= 0) xr.ScenePrepass.RestoreClusteredLighting(eye);
		}

		private static void CaptureShadows(ClusteredLightSystem __instance, CommandBuffer __0, IViewport __1, int __2) =>
			ModInit.openxr?.ScenePrepass.CaptureLocalShadows(__instance, __0, __1, __2);

		private static VkExtent2D GetExtent(Renderer renderer) => EyePrepass?.Extent ?? renderer.Extent;
		private static PrePassData GetOpaquePrepass(PrePassRenderer renderer) => EyePrepass ?? renderer.OpaquePrePassData;
		private static bool EnableShadows() => EyePrepass == null && ClusteredLightSystem.EnableShadows;

		private static IEnumerable<CodeInstruction> UseEyeInputs(IEnumerable<CodeInstruction> instructions)
		{
			var codes = UseEyeExtent(instructions).ToList();
			var source = AccessTools.DeclaredField(typeof(PrePassRenderer), nameof(PrePassRenderer.OpaquePrePassData));
			var matches = codes.Where(code => code.LoadsField(source)).ToArray();
			if (matches.Length != 5)
				throw new InvalidOperationException($"Expected five opaque prepass bindings in the clustered light constructor, found {matches.Length}.");

			var target = Target(typeof(ClusteredLightPassPatches), nameof(GetOpaquePrepass), [typeof(PrePassRenderer)]);
			foreach (var code in matches)
			{
				code.opcode = OpCodes.Call;
				code.operand = target;
			}
			ReplaceShadowSetting(codes, 3);
			return codes;
		}

		private static IEnumerable<CodeInstruction> UseEyeExtent(IEnumerable<CodeInstruction> instructions)
		{
			var original = AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent));
			var replacement = Target(typeof(ClusteredLightPassPatches), nameof(GetExtent), [typeof(Renderer)]);
			return ReplaceCalls(instructions, original, replacement, 1);
		}

		private static void ClearShadowIndex(ref Light light)
		{
			if (EyePrepass == null) light.ShadowIndex = Light.INVALID_SHADOW_INDEX;
		}

		private static IEnumerable<CodeInstruction> ReuseShadowIndices(IEnumerable<CodeInstruction> instructions)
		{
			// Skip atlas registration during the eye pack, retaining the validated
			// desktop index already present on each copied light.
			var codes = ReplaceShadowSetting(instructions, 1);
			var field = AccessTools.DeclaredField(typeof(Light), nameof(Light.ShadowIndex));
			var resets = Enumerable.Range(1, codes.Count - 1).Where(i => codes[i].StoresField(field) &&
				codes[i - 1].LoadsConstant(unchecked((int)Light.INVALID_SHADOW_INDEX))).ToArray();
			if (resets.Length != 1)
				throw new InvalidOperationException($"Expected one local light shadow index reset, found {resets.Length}.");

			int reset = resets[0];
			codes[reset - 1].opcode = OpCodes.Nop;
			codes[reset - 1].operand = null;
			codes[reset].opcode = OpCodes.Call;
			codes[reset].operand = Target(typeof(ClusteredLightPassPatches), nameof(ClearShadowIndex), [typeof(Light).MakeByRefType()]);
			return codes;
		}

		private static List<CodeInstruction> ReplaceShadowSetting(IEnumerable<CodeInstruction> instructions, int count) =>
			ReplaceCalls(instructions, AccessTools.PropertyGetter(typeof(ClusteredLightSystem), nameof(ClusteredLightSystem.EnableShadows)),
				Target(typeof(ClusteredLightPassPatches), nameof(EnableShadows), []), count);

		private static List<CodeInstruction> ReplaceCalls(IEnumerable<CodeInstruction> instructions, MethodInfo original,
			MethodInfo replacement, int expectedCount)
		{
			var codes = instructions.ToList();
			var calls = codes.Where(code => code.Calls(original)).ToArray();
			if (calls.Length != expectedCount)
				throw new InvalidOperationException($"Expected {expectedCount} clustered lighting calls to {original.Name}, found {calls.Length}.");
			foreach (var call in calls)
			{
				call.opcode = OpCodes.Call;
				call.operand = replacement;
			}
			return codes;
		}
	}
}
