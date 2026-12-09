using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Internal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.XR.Runtime;
using KSA.XR.Ui;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed unsafe class EditorPartsPane : IDisposable
	{
		// Metres in the editor anchor's OpenXR coordinate system.
		private static readonly double3 Center = new(-0.56, 0.06, -1.25);
		private const float Height = 0.95f;
		private ImGuiWindowPtr window;
		private int windowFrame;
		private ImGuiPane? surface;
		private TexturedPane? quad;
		private RenderTarget? pipelineTarget;
		private (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) pipelineFormat;
		private ImGuiPane.Bounds bounds;
		private ulong? paintedFrame;
		private bool failed;

		internal void Capture(ImGuiWindowPtr current)
		{
			window = current;
			windowFrame = ImGui.GetFrameCount();
		}

		internal void Prepare(Renderer renderer, IGameViewport? left, IGameViewport? right)
		{
			if (failed || window.Ptr == null || windowFrame != ImGui.GetFrameCount() ||
				left?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } target ||
				right?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } otherTarget) return;
			var format = Format(target);
			if (Format(otherTarget) != format || (ReferenceEquals(target, pipelineTarget) && format == pipelineFormat)) return;
			try
			{
				if (quad != null)
				{
					renderer.Device.WaitIdle();
					quad.Dispose();
					quad = null;
				}
				surface ??= new ImGuiPane(renderer, new int2(768, 1536));
				quad = new TexturedPane(renderer, target, surface.Color);
				pipelineTarget = target;
				pipelineFormat = format;
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				failed = true;
				Logger.error($"XR parts pane setup failed. {error}");
			}
		}

		private static (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) Format(RenderTarget target) =>
			(target.ColorImage!.Format, target.DepthImage!.Format, target.Samples);

		internal void Record(CommandBuffer commandBuffer, IViewport left, IViewport right)
		{
			paintedFrame = null;
			var current = window;
			window = default;
			if (failed || surface == null || quad == null || current.Ptr == null || windowFrame != ImGui.GetFrameCount()) return;
			if (left.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } leftTarget ||
				right.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } rightTarget ||
				!ReferenceEquals(leftTarget, pipelineTarget) || Format(leftTarget) != pipelineFormat || Format(rightTarget) != pipelineFormat) return;
			if (surface.Record(commandBuffer, current, out bounds))
				paintedFrame = Program.FrameNumber;
		}

		internal void Draw(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (paintedFrame != Program.FrameNumber || !xr.TryGetStereoEye(viewport, out int eye, out var anchor, includeEditor: true)) return;
			var p = xr.EyeViews[eye].pose.position;
			// Store the pane in the untracked editor camera's space, using the same
			// eye-relative ECL transform that keeps the controllers aligned in stereo.
			var position = anchor * (Center - new double3(p.x, p.y, p.z));
			var rotation = new floatQuat((float)anchor.X, (float)anchor.Y, (float)anchor.Z, (float)anchor.W);
			var size = new float3(Height * bounds.Size.X / bounds.Size.Y, Height, 1);
			var model = float4x4.CreateScale(size) * float4x4.CreateFromQuaternion(rotation) *
				float4x4.CreateTranslation((float)position.X, (float)position.Y, (float)position.Z);
			quad!.Draw(commandBuffer, viewport, frameIndex, model);
		}

		public void Dispose()
		{
			quad?.Dispose();
			surface?.Dispose();
		}
	}

	internal static class EditorPartsPanePatches
	{
		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.editor-parts-pane");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ImGuiPane.Native).TypeHandle);
				var partWindow = AccessTools.Inner(typeof(VehicleEditor), "PartWindow") ??
					throw new MissingMemberException(typeof(VehicleEditor).FullName, "PartWindow");
				Patch(Target(partWindow, "OnDrawUi", [typeof(IGameViewport)]), nameof(CapturePartWindow));
				Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]), nameof(DrawInEyeScene));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR parts pane patches could not be installed. {error}");
				return false;
			}

			void Patch(MethodInfo method, string transpiler) =>
				harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(EditorPartsPanePatches), transpiler)));
		}

		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static IEnumerable<CodeInstruction> CapturePartWindow(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var end = Target(typeof(ImGui), nameof(ImGui.End), []);
			int index = codes.FindIndex(code => code.Calls(end));
			if (index < 0 || codes.Count(code => code.Calls(end)) != 1)
				throw new InvalidOperationException("Expected the editor parts window's ImGui.End call.");
			EyeRenderOrderPatches.InsertBefore(codes, index, [CodeInstruction.Call(typeof(EditorPartsPanePatches), nameof(CaptureWindow))]);
			return codes;
		}

		private static void CaptureWindow()
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr && xr.Session.Handle != 0)
				(xr.EditorParts ??= new()).Capture(ImGui.Internal.GetCurrentWindowRead());
		}

		private static IEnumerable<CodeInstruction> DrawInEyeScene(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var blended = Target(typeof(StaticObjectRenderer), nameof(StaticObjectRenderer.WriteCommandsBlended),
				[typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
			var end = Target(typeof(RenderTarget), nameof(RenderTarget.EndRendering), [typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			int index = codes.FindIndex(code => code.Calls(blended)) + 1;
			if (index == 0 || codes.Count(code => code.Calls(blended)) != 1 || index + 5 >= codes.Count ||
				!codes[index].IsLdarg(2) || !codes[index + 1].Calls(AccessTools.PropertyGetter(typeof(IViewport), nameof(IViewport.OffscreenTarget))) ||
				!codes[index + 5].Calls(end))
				throw new InvalidOperationException("Expected the static blended draw before the end of the secondary scene render scope.");
			EyeRenderOrderPatches.InsertBefore(codes, index,
				[new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
					CodeInstruction.Call(typeof(EditorPartsPanePatches), nameof(DrawPane))]);
			return codes;
		}

		private static void DrawPane(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr)
				xr.EditorParts?.Draw(xr, commandBuffer, viewport, frameIndex);
		}
	}
}
