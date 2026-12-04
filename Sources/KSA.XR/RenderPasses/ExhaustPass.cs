using System.Reflection;
using System.Reflection.Emit;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using RenderCore;
using Renderer = Core.Renderer;

namespace KSA_XR.RenderPasses
{
	using KSA.XR;

	internal sealed class ExhaustPass
	{
		// Native creation reads _mainImageTarget before the derived constructor runs.
		internal sealed class EyeRenderer(Renderer renderer, IViewport viewport, RenderTarget color, RenderTarget transmittance, RenderTarget refraction)
			: VolumetricExhaustRenderer(renderer, renderer.MaxFramesInFlight, viewport.GetCamera(), viewport.OffscreenTarget,
				Program.Instance.TextureSystem, color, transmittance, viewport.OffscreenTarget, refraction, null!)
		{
			private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, RenderTarget> target =
				AccessTools.FieldRefAccess<VolumetricExhaustRenderer, RenderTarget>("_mainImageTarget");

			internal VkExtent2D Extent => target(this).Extent;
		}

		private sealed class EyeResources : IDisposable
		{
			private readonly RenderImage color;
			private readonly RenderImage depth;
			private readonly VkImage colorImage;
			private readonly VkImage depthImage;
			private readonly int colorGeneration;
			private readonly int depthGeneration;
			private readonly RenderTarget transparency;
			private readonly RenderTarget transmittance;
			private readonly RenderTarget refraction;
			internal readonly EyeRenderer Renderer;

			internal EyeResources(Renderer renderer, IViewport viewport, RenderImage color, RenderImage depth)
			{
				this.color = color;
				this.depth = depth;
				colorImage = color.Image;
				depthImage = depth.Image;
				colorGeneration = color.Generation;
				depthGeneration = depth.Generation;
				var placeholderExtent = new VkExtent2D(4, 4);
				var name = $"XR exhaust {viewport.Id}";
				// The eyes composite into resolved color. Native descriptor layouts
				// still include the inactive transparency resolve inputs.
				RenderTarget? transparencyTarget = null, transmittanceTarget = null, refractionTarget = null;
				try
				{
					transparencyTarget = new RenderTarget(renderer, $"{name} transparency", placeholderExtent,
						color.Format, VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
					transmittanceTarget = new RenderTarget(renderer, $"{name} transmittance", placeholderExtent,
						VkFormat.B10G11R11UfloatPack32, VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
					// The copy and blur shaders use the exhaust format even when
					// the viewport's scene color uses the game's packed HDR format.
					refractionTarget = new RenderTarget(renderer, $"{name} refraction", viewport.OffscreenTarget.Extent,
						VolumetricExhaustRenderer.ColorFormat, VkFormat.Undefined, ExhaustBlurMipGenerator.MipCount,
						VkSampleCountFlags._1Bit, true);
					// The composite binds this image even on frames without refraction.
					Utils.PrimeRenderImageAndWait(renderer, refractionTarget.ColorImage!, ImageBarrierInfo.Presets.StorageReadWriteFc);
					Renderer = new EyeRenderer(renderer, viewport, transparencyTarget, transmittanceTarget, refractionTarget);
					transparency = transparencyTarget;
					transmittance = transmittanceTarget;
					refraction = refractionTarget;
				}
				catch
				{
					refractionTarget?.Dispose();
					transmittanceTarget?.Dispose();
					transparencyTarget?.Dispose();
					throw;
				}
			}

			internal bool Matches(RenderImage currentColor, RenderImage currentDepth) =>
				ReferenceEquals(color, currentColor) && colorGeneration == currentColor.Generation &&
				colorImage.VkHandle == currentColor.Image.VkHandle &&
				ReferenceEquals(depth, currentDepth) && depthGeneration == currentDepth.Generation &&
				depthImage.VkHandle == currentDepth.Image.VkHandle;

			internal void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex) =>
				Renderer.Render(commandBuffer, viewport, frameIndex, inVolumetricsComposited: false);

			public void Dispose()
			{
				Renderer.Dispose();
				refraction.Dispose();
				transmittance.Dispose();
				transparency.Dispose();
			}
		}

		private readonly EyeResources?[] eyes = new EyeResources?[2];
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => eyes[0] != null || eyes[1] != null;

		internal void Prepare(OpenXR xr)
		{
			preparedFrame = null;
			if (failed || xr.GetEyeViewport(0) is not { } left || xr.GetEyeViewport(1) is not { } right ||
				!xr.TryGetStereoEye(left, out _, out _) || !xr.TryGetStereoEye(right, out _, out _)) return;

			try
			{
				var source = Program.VolumetricExhaustRenderer;
				if (source == null || source.Disabled || ExhaustFrameData.InstanceCount(source) == 0) return;
				var renderer = Program.GetRenderer();
				var camera = Program.GetCamera();
				PrepareEye(0, renderer, left, source, camera);
				PrepareEye(1, renderer, right, source, camera);
				preparedFrame = Program.FrameNumber;
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR exhaust preparation failed. {error}");
			}
		}

		private void PrepareEye(int eye, Renderer renderer, IViewport viewport, VolumetricExhaustRenderer source, Camera camera)
		{
			var eyeCamera = viewport.GetCamera();
			if (!ReferenceEquals(camera.Following, eyeCamera.Following) || camera.NoRotation != eyeCamera.NoRotation ||
				camera.TidalLocking != eyeCamera.TidalLocking)
				throw new InvalidOperationException("The desktop and eye exhaust origins use different reference frames.");

			var target = viewport.OffscreenTarget;
			if (target.ColorImage is not { } color || target.DepthImage is not { } depth ||
				color.Format != Program.Instance.ColorFormat || color.Samples != VkSampleCountFlags._1Bit ||
				depth.Samples != VkSampleCountFlags._1Bit || color.Width != depth.Width || color.Height != depth.Height ||
				color.Width != target.Extent.Width || color.Height != target.Extent.Height)
				throw new InvalidOperationException("XR exhaust needs matching resolved color and depth images.");

			var resources = eyes[eye];
			if (resources == null || !resources.Matches(color, depth))
			{
				if (resources != null)
				{
					renderer.Device.WaitIdle();
					resources.Dispose();
					eyes[eye] = null;
				}
				resources = new EyeResources(renderer, viewport, color, depth);
				eyes[eye] = resources;
				Logger.message($"Allocated XR exhaust resources for viewport {viewport.Id} at {color.Width}x{color.Height}.");
			}

			ExhaustFrameData.Copy(source, resources.Renderer, camera.PositionCce - eyeCamera.PositionCce);
		}

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (preparedFrame == Program.FrameNumber && xr.TryGetStereoEye(viewport, out int eye, out _) &&
				eyes[eye] is { } resources && viewport.OffscreenTarget.ColorImage is { } color &&
				viewport.OffscreenTarget.DepthImage is { } depth && resources.Matches(color, depth))
				resources.Record(commandBuffer, viewport, frameIndex);
		}

		// Called after the device is idle on an XR teardown or native exhaust rebuild.
		internal void Clear()
		{
			preparedFrame = null;
			failed = false;
			for (int eye = 0; eye < eyes.Length; ++eye)
			{
				eyes[eye]?.Dispose();
				eyes[eye] = null;
			}
		}
	}

	internal static class ExhaustFrameData
	{
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, int> instanceCount = Field<int>("_instanceCount");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, ExhaustInstance[]> instances = Field<ExhaustInstance[]>("_instances");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, byte[]> permutations = Field<byte[]>("_instanceFeaturePermutations");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, int> blendedTemplateCount = Field<int>("_blendedTemplateCount");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, ExhaustTemplateData[]> blendedTemplates = Field<ExhaustTemplateData[]>("_blendedTemplates");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, int> shapeLutRowCount = Field<int>("_shapeLutRowCount");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, float2[]> shapeLuts = Field<float2[]>("_shapeLuts");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, int> transientSliceCount = Field<int>("_transientSliceCount");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, bool> hasRefraction = Field<bool>("_hasRefractionInstances");
		private static readonly AccessTools.FieldRef<VolumetricExhaustRenderer, float> animationTime = Field<float>("_currentAnimationTime");

		private static AccessTools.FieldRef<VolumetricExhaustRenderer, T> Field<T>(string name) =>
			AccessTools.FieldRefAccess<VolumetricExhaustRenderer, T>(name);

		internal static int InstanceCount(VolumetricExhaustRenderer renderer) => instanceCount(renderer);

		internal static void Copy(VolumetricExhaustRenderer source, VolumetricExhaustRenderer eye, double3 originDelta)
		{
			// Share the result of KSA's single nozzle update, including grouping,
			// transients and random seeds. Only the emitter origin changes per eye.
			int count = instanceCount(source);
			var eyeInstances = instances(eye).AsSpan(0, count);
			instances(source).AsSpan(0, count).CopyTo(eyeInstances);
			var delta = new float4((float)originDelta.X, (float)originDelta.Y, (float)originDelta.Z, 0);
			foreach (ref var instance in eyeInstances)
				instance.volumeTopAndLength += delta;
			permutations(source).AsSpan(0, count).CopyTo(permutations(eye));

			int templateCount = blendedTemplateCount(source);
			blendedTemplates(source).AsSpan(0, templateCount).CopyTo(blendedTemplates(eye));
			int rows = shapeLutRowCount(source);
			if (rows != 0) shapeLuts(source).AsSpan().CopyTo(shapeLuts(eye));

			instanceCount(eye) = count;
			blendedTemplateCount(eye) = templateCount;
			shapeLutRowCount(eye) = rows;
			transientSliceCount(eye) = transientSliceCount(source);
			hasRefraction(eye) = hasRefraction(source);
			animationTime(eye) = animationTime(source);
		}
	}

	internal static class ExhaustPassPatches
	{
		internal static bool Install()
		{
			// A game update can disable the exhaust integration independently
			// of the patches that provide the underlying stereo frame.
			var harmony = new Harmony("KSA_XR.exhaust");
			try
			{
				var exhaust = typeof(VolumetricExhaustRenderer);
				Patch(exhaust, "CreateRenderTargets", [], transpiler: nameof(UseEyeResources));
				Patch(exhaust, "AddFinalResultToScreen", [typeof(CommandBuffer), typeof(IViewport)], transpiler: nameof(UseEyeResources));
				Patch(exhaust, "PerformRenderingPasses", [typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(int), typeof(bool)],
					transpiler: nameof(UseEyeResources));
				Patch(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)], transpiler: nameof(InsertExhaust));
				Patch(typeof(Program), "OnPreRender", [typeof(double)], postfix: nameof(Prepare));
				Patch(exhaust, nameof(VolumetricExhaustRenderer.Dispose), [], prefix: nameof(Release));
				Patch(exhaust, nameof(VolumetricExhaustRenderer.RebuildFrameResources),
					[typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget), typeof(RenderTarget)], prefix: nameof(Release));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR exhaust patches could not be installed. {error}");
				return false;
			}

			void Patch(Type type, string name, Type[] parameters, string? prefix = null, string? postfix = null, string? transpiler = null)
			{
				var method = AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);
				harmony.Patch(method, Hook(prefix), Hook(postfix), Hook(transpiler));
			}
		}

		private static HarmonyMethod? Hook(string? name) =>
			name == null ? null : new HarmonyMethod(AccessTools.DeclaredMethod(typeof(ExhaustPassPatches), name));

		private static void Prepare(FrameAcquireResult __result)
		{
			if (__result.Result == FrameResult.Success && !Program.RendererRebuildNeeded && ModInit.openxr is { } xr)
				xr.EngineExhaust.Prepare(xr);
		}

		private static void Release(VolumetricExhaustRenderer __instance)
		{
			if (ReferenceEquals(__instance, Program.VolumetricExhaustRenderer))
				ModInit.openxr?.EngineExhaust.Clear();
		}

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr)
				xr.EngineExhaust.Record(xr, commandBuffer, viewport, frameIndex);
		}

		private static VkExtent2D Extent(Renderer renderer, VolumetricExhaustRenderer exhaust) =>
			exhaust is ExhaustPass.EyeRenderer eye ? eye.Extent : renderer.Extent;

		private static VkSampleCountFlags TransparencySamples(VolumetricExhaustRenderer exhaust) =>
			exhaust is ExhaustPass.EyeRenderer ? VkSampleCountFlags._1Bit : GameSettings.GetSampleCount();

		// The eyes run before the desktop shadow maps are ready. Use the same
		// unshadowed CSM bindings KSA already supplies to secondary terrain.
		private static VkDescriptorSet ShadowSet(CascadedShadowSystem shadows, VolumetricExhaustRenderer exhaust) =>
			exhaust is ExhaustPass.EyeRenderer ? shadows.UnShadowedDescriptorSet : shadows.DescriptorSet;

		private static Brutal.ByteSize? ShadowOffset(CascadedShadowSystem shadows, VolumetricExhaustRenderer exhaust) =>
			exhaust is ExhaustPass.EyeRenderer ? shadows.UnShadowedDescriptorDynamicOffset : shadows.DescriptorDynamicOffset;

		private static IEnumerable<CodeInstruction> UseEyeResources(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			if (__originalMethod.Name == "PerformRenderingPasses")
			{
				var shadows = typeof(CascadedShadowSystem);
				Replace(AccessTools.PropertyGetter(shadows, nameof(CascadedShadowSystem.DescriptorSet)), nameof(ShadowSet), 4);
				Replace(AccessTools.PropertyGetter(shadows, nameof(CascadedShadowSystem.DescriptorDynamicOffset)), nameof(ShadowOffset), 4);
			}
			else
			{
				bool allocation = __originalMethod.Name == "CreateRenderTargets";
				Replace(AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent)), nameof(Extent), allocation ? 4 : 2);
				if (allocation)
					Replace(AccessTools.DeclaredMethod(typeof(GameSettings), nameof(GameSettings.GetSampleCount)), nameof(TransparencySamples), 1);
			}
			return codes;

			void Replace(MethodInfo original, string replacement, int count)
			{
				int matched = 0;
				for (int i = 0; i < codes.Count; ++i)
				{
					var instruction = codes[i];
					if (!instruction.Calls(original)) continue;
					++matched;
					codes[i] = CodeInstruction.Call(typeof(ExhaustPassPatches), replacement);
					var load = new CodeInstruction(OpCodes.Ldarg_0);
					load.labels.AddRange(instruction.labels);
					load.blocks.AddRange(instruction.blocks);
					codes.Insert(i++, load);
				}
				if (matched != count)
					throw new InvalidOperationException($"Unexpected calls to {original.Name} in {__originalMethod.Name}.");
			}
		}

		private static IEnumerable<CodeInstruction> InsertExhaust(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var atmosphere = AccessTools.DeclaredMethod(typeof(PlanetTransparenciesRenderer), nameof(PlanetTransparenciesRenderer.RenderAtmosphereAndClouds));
			var atmosphereCalls = codes.Where(code => code.Calls(atmosphere)).ToArray();
			if (atmosphereCalls.Length != 1)
				throw new InvalidOperationException("Expected one secondary atmosphere draw.");

			int index = codes.IndexOf(atmosphereCalls[0]) + 1;
			var next = codes[index];
			var multisample = AccessTools.DeclaredMethod(typeof(SingleToMultisamplePass), nameof(SingleToMultisamplePass.Run));
			var beginRendering = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.BeginRendering));
			var endRendering = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.EndRendering),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			var lastScope = codes.Take(index).LastOrDefault(code => code.Calls(beginRendering) || code.Calls(endRendering));
			if (next.opcode != OpCodes.Ldarg_2 || next.labels.Count == 0 || next.blocks.Count != 0 ||
				lastScope?.Calls(endRendering) != true || !codes.Skip(index).Any(code => code.Calls(multisample)))
				throw new InvalidOperationException("Unexpected secondary viewport ordering around atmosphere and multisample color.");

			// Both atmosphere branches enter here after opaque rendering has ended.
			// Keep the native single-to-multisample pass downstream of exhaust.
			var commandBuffer = new CodeInstruction(OpCodes.Ldarg_1);
			commandBuffer.labels.AddRange(next.labels);
			next.labels.Clear();
			codes.InsertRange(index, [commandBuffer, new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldarg_3),
				CodeInstruction.Call(typeof(ExhaustPassPatches), nameof(Record))]);
			return codes;
		}
	}
}
