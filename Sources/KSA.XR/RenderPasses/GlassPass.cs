using System.Reflection;
using System.Reflection.Emit;
using Brutal;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using Glass = KSA.PartModelGlass.Shared;

namespace KSA.XR.RenderPasses
{
	internal static class GlassPassPatches
	{
		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.glass");
			try
			{
				Type[] arguments = [typeof(CommandBuffer), typeof(IViewport), typeof(int)];
				var draw = AccessTools.DeclaredMethod(typeof(Glass), nameof(Glass.WriteCommandsColor), arguments)
					?? throw new MissingMethodException(typeof(Glass).FullName, nameof(Glass.WriteCommandsColor));
				var render = AccessTools.DeclaredMethod(typeof(Program), "RenderViewport", arguments)
					?? throw new MissingMethodException(typeof(Program).FullName, "RenderViewport");
				harmony.Patch(draw, transpiler: Hook(nameof(UseSecondaryLighting)));
				harmony.Patch(render, transpiler: Hook(nameof(InsertGlassDraw)));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR raster glass patches could not be installed. {error}");
				return false;
			}
		}

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(GlassPassPatches), name));

		private static bool IsStereoEye(IViewport viewport) =>
			ModInit.openxr is { } xr && xr.TryGetStereoEye(viewport, out _, out _);

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (!IsStereoEye(viewport) || !ReferenceEquals(Program.RenderedViewport, viewport) || Glass.Pipeline.VkHandle == 0 ||
				Glass.ViewportData.TryGet(viewport) is not { } data || data.DrawCommandVectors[frameIndex].ElementCount == 0) return;

			var target = viewport.OffscreenTarget;
			var desktop = Program.OffscreenTarget;
			if (target.DepthAttachment is not { } depth || !MatchesPipeline(depth, desktop.DepthAttachment, viewport) ||
				!MatchesPipeline(target.ColorAttachment, desktop.ColorAttachment, viewport)) return;

			// The glass draw handles color and atmosphere barriers. Prepare the depth
			// attachment it loads, which can differ from the resolved DepthImage.
			commandBuffer.PipelineBarrier2(depth, ImageBarrierInfo.Presets.DepthStencilAttachmentReadWrite);
			if (ModInit.openxr?.ScenePrepass.IvaLighting.GetRecordingEye(viewport, commandBuffer, frameIndex, traced: true) is { } eye &&
				eye.Parts.DrawGlass(commandBuffer, viewport, frameIndex, eye.GlassSet)) return;
			Glass.WriteCommandsColor(commandBuffer, viewport, frameIndex);
		}

		// KSA builds the shared glass pipeline from the desktop offscreen target.
		private static bool MatchesPipeline(RenderImage? attachment, RenderImage? desktop, IViewport viewport) =>
			attachment != null && desktop != null && attachment.Format == desktop.Format && attachment.Samples == desktop.Samples &&
			attachment.Width == viewport.Width && attachment.Height == viewport.Height;

		private static void BindLights(ILightSystem lights, CommandBuffer commandBuffer, VkPipelineLayout layout, int binding, IViewport viewport)
		{
			if (IsStereoEye(viewport)) lights.BindSecondaryDescriptorSet(commandBuffer, layout, binding);
			else lights.BindDescriptorSet(commandBuffer, layout, binding);
		}

		// The Sun shadow pass temporarily gives the native secondary bindings
		// the eye's rebased cascades when the same-frame maps are ready.
		private static VkDescriptorSet ShadowSet(CascadedShadowSystem shadows, IViewport viewport) =>
			IsStereoEye(viewport) ? shadows.UnShadowedDescriptorSet : shadows.DescriptorSet;

		private static ByteSize? ShadowOffset(CascadedShadowSystem shadows, IViewport viewport) =>
			IsStereoEye(viewport) ? shadows.UnShadowedDescriptorDynamicOffset : shadows.DescriptorDynamicOffset;

		private static IEnumerable<CodeInstruction> UseSecondaryLighting(IEnumerable<CodeInstruction> instructions) =>
			RouteSecondaryLighting(instructions, OpCodes.Ldarg_1);

		internal static IEnumerable<CodeInstruction> RouteSecondaryLighting(IEnumerable<CodeInstruction> instructions, OpCode loadViewport)
		{
			var codes = instructions.ToList();
			var shadows = typeof(CascadedShadowSystem);
			Replace(AccessTools.PropertyGetter(shadows, nameof(CascadedShadowSystem.DescriptorSet)), nameof(ShadowSet));
			Replace(AccessTools.PropertyGetter(shadows, nameof(CascadedShadowSystem.DescriptorDynamicOffset)), nameof(ShadowOffset));
			Replace(AccessTools.DeclaredMethod(typeof(ILightSystem), nameof(ILightSystem.BindDescriptorSet),
				[typeof(CommandBuffer), typeof(VkPipelineLayout), typeof(int)]), nameof(BindLights));
			return codes;

			void Replace(MethodInfo original, string replacement)
			{
				var matches = codes.Where(code => code.Calls(original)).ToArray();
				if (matches.Length != 1)
					throw new InvalidOperationException($"Expected one call to {original.Name} in the native glass draw.");
				var call = matches[0];
				InsertBefore(codes, codes.IndexOf(call), [new(loadViewport)]);
				call.opcode = OpCodes.Call;
				call.operand = AccessTools.DeclaredMethod(typeof(GlassPassPatches), replacement);
			}
		}

		private static IEnumerable<CodeInstruction> InsertGlassDraw(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var multisample = AccessTools.DeclaredMethod(typeof(SingleToMultisamplePass), nameof(SingleToMultisamplePass.Run),
				[typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
			var translucency = AccessTools.DeclaredMethod(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.RenderTranslucencyPass),
				[typeof(IViewport), typeof(CommandBuffer), typeof(bool)]);
			var resolve = AccessTools.DeclaredMethod(typeof(RenderTarget), nameof(RenderTarget.ResolveAttachments), [typeof(CommandBuffer), typeof(bool)]);
			var glass = AccessTools.DeclaredMethod(typeof(Glass), nameof(Glass.WriteCommandsColor));
			int copyIndex = codes.FindIndex(code => code.Calls(multisample));
			int translucentIndex = codes.FindIndex(code => code.Calls(translucency));
			int resolveIndex = codes.FindIndex(code => code.Calls(resolve));
			if (copyIndex < 0 || translucentIndex <= copyIndex + 1 || resolveIndex <= translucentIndex ||
				codes.Any(code => code.Calls(glass)) || codes[copyIndex + 1].opcode.FlowControl != FlowControl.Branch ||
				codes[copyIndex + 1].operand is not Label join)
				throw new InvalidOperationException("Expected secondary transparency preparation before translucency and resolve.");

			int index = codes.FindIndex(code => code.labels.Contains(join));
			if (index <= copyIndex + 1 || index + 1 >= translucentIndex ||
				!codes[index].Calls(AccessTools.PropertyGetter(typeof(Program), nameof(Program.RenderedViewport))) ||
				!codes[index + 1].Calls(AccessTools.PropertyGetter(typeof(IViewport), nameof(IViewport.ShaderSlot))))
				throw new InvalidOperationException("Expected the two secondary transparency branches to join before the mesh draw.");

			// Both sample-count paths have prepared scene color here. The native mesh
			// translucency pass synchronizes the glass writes before loading the attachments.
			InsertBefore(codes, index, [new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
				CodeInstruction.Call(typeof(GlassPassPatches), nameof(Record))]);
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
