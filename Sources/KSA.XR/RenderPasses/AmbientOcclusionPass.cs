using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using RenderCore;
using RenderCore.Pipelines;
using NativeAo = KSA.AmbientOcclusionRenderer;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	// Each eye owns a complete set of native CACAO resources. Only the game's
	// AO calls on the render thread see that eye's state in the static fields.
	internal sealed class AmbientOcclusionPass : IDisposable
	{
		private interface INativeField
		{
			void Swap();
		}

		private sealed class NativeField<T>(AccessTools.FieldRef<T> field) : INativeField
		{
			private T value = default!;

			public void Swap()
			{
				ref T live = ref field();
				(live, value) = (value, live);
			}
		}

		private static class NativeFields
		{
			internal static readonly List<VkImageView> DepthMipViews =
				(List<VkImageView>)AccessTools.DeclaredField(typeof(NativeAo), "DepthMipViews").GetValue(null)!;

			// These are the resources, input dimensions, and layout tracking used by
			// Initialize, Rebuild, Render, and Dispose. The public AO tuning stays shared.
			internal static readonly Func<INativeField>[] CreateFields =
			[
				Field<SimpleVkTexture>("<AmbientOcclusionOutput>k__BackingField"),
				Field<VkSampler>("_pointClampSampler"),
				Field<VkSampler>("_pointMirrorSampler"),
				Field<VkSampler>("_linearClampSampler"),
				Field<DescriptorPoolEx>("_descriptorPool"),
				Field<DescriptorSetLayoutEx>("<DescriptorSetLayout>k__BackingField"),
				Field<VkDescriptorSet>("_samplingDescriptorSet"),
				Field<VkDescriptorSet>("_dummyDescriptorSet"),
				Field<SimpleComputePipeline>("_prepareDepthsPipeline"),
				Field<SimpleComputePipeline>("_prepareNormalsPipeline"),
				Field<SimpleComputePipeline>("_generatePipeline"),
				Field<SimpleComputePipeline>("_edgeSensitiveBlurPipeline"),
				Field<SimpleComputePipeline>("_applyPipeline"),
				Field<SimpleVkTexture>("_deinterleavedDepth"),
				Field<SimpleVkTexture>("_deinterleavedNormals"),
				Field<SimpleVkTexture>("_ssaoPing"),
				Field<SimpleVkTexture>("_ssaoPong"),
				Field<VkImageView>("_depthImageView"),
				Field<VkImageView>("_normalsImageView"),
				Field<VkImageView>("_pingImageView"),
				Field<VkImageView>("_pongImageView"),
				Field<int>("_lastWidth"),
				Field<int>("_lastHeight"),
				Field<SimpleVkTexture>("_lastDepthTexture"),
				Field<SimpleVkTexture>("_lastNormalTexture"),
				Field<bool>("_firstRender"),
				Field<bool>("_outputValid")
			];

			static NativeFields()
			{
				int resourceFields = typeof(NativeAo).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
					.Count(field => !field.IsLiteral);
				if (resourceFields != CreateFields.Length + 1)
					throw new InvalidOperationException("KSA's ambient occlusion renderer resource fields have changed.");
			}

			private static Func<INativeField> Field<T>(string name)
			{
				var field = AccessTools.StaticFieldRefAccess<T>(AccessTools.DeclaredField(typeof(NativeAo), name));
				return () => new NativeField<T>(field);
			}
		}

		[ThreadStatic] private static bool eyeStateActive;
		internal static bool EyeStateActive => eyeStateActive;

		private readonly INativeField[] fields = NativeFields.CreateFields.Select(create => create()).ToArray();
		private List<VkImageView> depthMipViews = new(4);
		private List<VkImageView> savedMipViews = new(4);
		private VkDescriptorSet samplingSet;
		private ulong? renderedFrame;

		internal AmbientOcclusionPass(PrePassData prepass)
		{
			using var scope = new NativeScope(this);
			try
			{
				NativeAo.Initialize();
				NativeAo.Rebuild(prepass.DepthTextureForSampling.Texture, prepass.NormalTextureForSampling.Texture);
			}
			catch
			{
				NativeAo.Dispose();
				throw;
			}
		}

		internal static void VerifyNativeFields() => RuntimeHelpers.RunClassConstructor(typeof(NativeFields).TypeHandle);

		internal void Render(CommandBuffer commandBuffer, in UboCameraData camera)
		{
			using var scope = new NativeScope(this);
			NativeAo.Render(commandBuffer, camera.Projection, camera.View);
			samplingSet = NativeAo.GetDescriptorSet();
			renderedFrame = Program.FrameNumber;
		}

		internal VkDescriptorSet GetSamplingSet() => renderedFrame == Program.FrameNumber ? samplingSet : default;

		public void Dispose()
		{
			using var scope = new NativeScope(this);
			NativeAo.Dispose();
		}

		private readonly struct NativeScope : IDisposable
		{
			private readonly AmbientOcclusionPass state;

			internal NativeScope(AmbientOcclusionPass state)
			{
				this.state = state;
				state.SwapNativeState();
				eyeStateActive = true;
			}

			public void Dispose()
			{
				state.SwapNativeState();
				eyeStateActive = false;
			}
		}

		private void SwapNativeState()
		{
			// The list reference is readonly. Move its handles with the rest of
			// the active state's resources, including over error and disposal paths.
			var liveMipViews = NativeFields.DepthMipViews;
			savedMipViews.Clear();
			savedMipViews.AddRange(liveMipViews);
			liveMipViews.Clear();
			liveMipViews.AddRange(depthMipViews);
			(depthMipViews, savedMipViews) = (savedMipViews, depthMipViews);
			foreach (var field in fields) field.Swap();
		}
	}

	internal static class AmbientOcclusionPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.ambientOcclusion");
			try
			{
				AmbientOcclusionPass.VerifyNativeFields();
				harmony.Patch(Target(typeof(NativeAo), nameof(NativeAo.Rebuild), [typeof(SimpleVkTexture), typeof(SimpleVkTexture)]),
					transpiler: Hook(nameof(UseEyeExtent)));

				// Patch the sampling call sites so an inlined native getter still
				// selects the eye's descriptor set during color recording.
				Type[] drawArgs = [typeof(CommandBuffer), typeof(IViewport), typeof(int)];
				MethodInfo[] consumers =
				[
					Target(typeof(PartModelRenderer.ColorData), nameof(PartModelRenderer.ColorData.WriteCommands), drawArgs),
					Target(typeof(PlanetRenderer), nameof(PlanetRenderer.Render), drawArgs),
					Target(typeof(MeshRenderTechnique), nameof(MeshRenderTechnique.Draw), [typeof(CommandBuffer), typeof(MeshDrawContext).MakeByRefType()]),
					Target(typeof(StaticObjectRenderer), "WriteCommandsColor",
						[typeof(CommandBuffer), typeof(IViewport), typeof(int), typeof(VkPipeline), typeof(StaticObjectModel.DrawBucket)]),
					Target(typeof(ClutterEcotypeRenderData), nameof(ClutterEcotypeRenderData.BindInstancingDescriptorSets),
						[typeof(IViewport), typeof(CommandBuffer), typeof(int), typeof(ClutterViewResources)])
				];
				foreach (var consumer in consumers) harmony.Patch(consumer, transpiler: Hook(nameof(UseEyeSampling)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR ambient occlusion patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(AmbientOcclusionPatches), name));

		private static bool TryGetEyeSampling(IViewport? viewport, out VkDescriptorSet set)
		{
			set = default;
			if (viewport == null || ModInit.openxr is not { } xr || !xr.TryGetStereoEye(viewport, out int eye, out _)) return false;

			// The viewport overload supplies the native white set until this eye
			// has run AO for the current frame. The desktop set uses window pixels.
			set = xr.ScenePrepass.GetAmbientOcclusionSet(eye);
			if (set.VkHandle == 0) set = NativeAo.GetDescriptorSet(viewport);
			return true;
		}

		private static VkDescriptorSet GetForCurrentViewport(bool sampleAo) =>
			sampleAo && TryGetEyeSampling(Program.RenderedViewport, out var set) ? set : NativeAo.GetDescriptorSet(sampleAo);

		private static VkDescriptorSet GetForViewport(IViewport viewport) =>
			TryGetEyeSampling(viewport, out var set) ? set : NativeAo.GetDescriptorSet(viewport);

		private static IEnumerable<CodeInstruction> UseEyeSampling(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			var current = Target(typeof(NativeAo), nameof(NativeAo.GetDescriptorSet), [typeof(bool)]);
			var withViewport = Target(typeof(NativeAo), nameof(NativeAo.GetDescriptorSet), [typeof(IViewport)]);
			var call = codes.SingleOrDefault(code => code.Calls(current) || code.Calls(withViewport))
				?? throw new InvalidOperationException($"Expected an AO sampling binding in {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}.");
			call.operand = AccessTools.DeclaredMethod(typeof(AmbientOcclusionPatches),
				call.Calls(current) ? nameof(GetForCurrentViewport) : nameof(GetForViewport));
			return codes;
		}

		private static VkExtent2D TargetExtent(Renderer renderer, SimpleVkTexture depth) =>
			AmbientOcclusionPass.EyeStateActive ? new(depth.Width, depth.Height) : renderer.Extent;

		private static IEnumerable<CodeInstruction> UseEyeExtent(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var extent = AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent));
			var width = AccessTools.DeclaredField(typeof(VkExtent2D), nameof(VkExtent2D.Width));
			var height = AccessTools.DeclaredField(typeof(VkExtent2D), nameof(VkExtent2D.Height));
			var lookups = codes.Select((code, index) => (code, index)).Where(entry => entry.code.Calls(extent)).ToArray();
			if (lookups.Length != 2 || lookups[1].index + 1 >= codes.Count ||
				!codes[lookups[0].index + 1].LoadsField(width) || !codes[lookups[1].index + 1].LoadsField(height))
				throw new InvalidOperationException("Expected KSA's AO resource rebuild to read the renderer width and height.");

			foreach (var (code, index) in lookups.Reverse())
			{
				var depth = new CodeInstruction(OpCodes.Ldarg_0);
				depth.labels.AddRange(code.labels);
				depth.blocks.AddRange(code.blocks);
				code.labels.Clear();
				code.blocks.Clear();
				codes.Insert(index, depth);
				code.opcode = OpCodes.Call;
				code.operand = AccessTools.DeclaredMethod(typeof(AmbientOcclusionPatches), nameof(TargetExtent));
			}
			return codes;
		}
	}
}
