using System.Reflection.Emit;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Internal;
using Brutal.Numerics;
using Evergine.Bindings.OpenXR;
using HarmonyLib;
using KSA.XR.Runtime;

namespace KSA.XR.Ui
{
	internal readonly record struct PaneMouseTarget(float2 Position, ImGuiID Viewport);
	internal sealed class PaneMouseInput
	{
		internal bool HasVirtualMouse { get; private set; }
		internal bool HasVirtualPress { get; private set; }

		internal bool Queue(ImGuiIOPtr io, PaneMouseTarget target, bool? buttonDown)
		{
			var source = ImGui.GetCurrentContext().InputEventsNextMouseSource;
			io.AddMouseSourceEvent(ImGuiMouseSource.Pen);
			io.AddMousePosEvent(target.Position.X, target.Position.Y);
			if ((io.BackendFlags & ImGuiBackendFlags.HasMouseHoveredViewport) != 0)
				io.AddMouseViewportEvent(target.Viewport);
			if (buttonDown is { } down)
			{
				io.AddMouseButtonEvent(0, down);
				HasVirtualPress = down;
			}
			io.AddMouseSourceEvent(source);
			HasVirtualMouse = true;
			return true;
		}

		internal bool ReturnToDesktop(ImGuiIOPtr io, float2 desktop)
		{
			if (!HasVirtualMouse) return false;
			if (HasVirtualPress)
			{
				// This is a cancellation. A release must not activate the last widget.
				var context = ImGui.GetCurrentContext();
				if (context.ActiveIdSource == ImGuiInputSource.Mouse) ImGui.Internal.ClearActiveID();
				if (context.DragDropActive) ImGui.Internal.ClearDragDrop();
				var source = context.InputEventsNextMouseSource;
				io.AddMouseSourceEvent(ImGuiMouseSource.Pen);
				io.AddMouseButtonEvent(0, false);
				io.AddMouseSourceEvent(source);
				HasVirtualPress = false;
			}
			// GLFW may have already queued a button without a motion event. Seed its
			// position before ImGui consumes that button, even with input trickling.
			io.MousePos = desktop;
			io.AddMousePosEvent(desktop.X, desktop.Y);
			HasVirtualMouse = false;
			return true;
		}
	}

	internal static class EditorPaneInputPatches
	{
		private static float2? previousDesktopPosition;
		private static float2? desktopPositionOverride;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.editor-pane-input");
			try
			{
				var target = AccessTools.DeclaredMethod(typeof(Program), "PrepareImGui", [typeof(double)])
					?? throw new MissingMethodException(typeof(Program).FullName, "PrepareImGui(double)");
				harmony.Patch(target, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(EditorPaneInputPatches), nameof(InjectMouse))));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR editor pane input patch could not be installed. {error}");
				return false;
			}
		}

		private static IEnumerable<CodeInstruction> InjectMouse(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var backendFrame = AccessTools.DeclaredMethod(typeof(ImGuiBackend), nameof(ImGuiBackend.NewFrame));
			var frame = AccessTools.DeclaredMethod(typeof(ImGui), nameof(ImGui.NewFrame));
			var desktopCursor = AccessTools.DeclaredMethod(typeof(Cursor), nameof(Cursor.SetDesktopPosition), [typeof(float2)]);
			int index = codes.FindIndex(code => code.Calls(frame));
			int cursorIndex = codes.FindIndex(code => code.Calls(desktopCursor));
			if (index < 1 || !codes[index - 1].Calls(backendFrame) || codes.Count(code => code.Calls(frame)) != 1 ||
				cursorIndex <= index || codes.Count(code => code.Calls(desktopCursor)) != 1)
				throw new InvalidOperationException("Expected GLFW input before ImGui.NewFrame and the desktop cursor update after it.");

			var cursor = codes[cursorIndex];
			cursor.opcode = OpCodes.Call;
			cursor.operand = AccessTools.DeclaredMethod(typeof(EditorPaneInputPatches), nameof(SetDesktopCursor));
			EyeRenderOrderPatches.InsertBefore(codes, index,
				[new(OpCodes.Ldarg_1), CodeInstruction.Call(typeof(EditorPaneInputPatches), nameof(QueueInput))]);
			return codes;
		}

		private static void QueueInput(double dt)
		{
			desktopPositionOverride = null;
			var xr = ModInit.openxr;
			if (xr == null) return;
			var input = xr.EditorInput;
			bool eligible = xr.IsSessionRunning && xr.SessionState == XrSessionState.XR_SESSION_STATE_FOCUSED && Program.EditorFlag;
			if (!eligible && !input.Mouse.HasVirtualMouse)
			{
				previousDesktopPosition = null;
				input.Reset();
				return;
			}

			var io = ImGui.GetIO();
			if (!io.AppAcceptingEvents)
			{
				input.Reset();
				return;
			}
			var window = Program.GetWindow();
			var cursor = window.CursorPos;
			var desktop = new float2((float)cursor.X, (float)cursor.Y);
			if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
			{
				var origin = window.Position;
				desktop += new float2(origin.X, origin.Y);
			}

			bool desktopBusy = Program.HasMouseInputLatch ||
				(!input.Mouse.HasVirtualPress && io.MouseSource != ImGuiMouseSource.Pen && ImGui.IsAnyMouseDown()) ||
				(previousDesktopPosition is { } previous && desktop != previous);
			foreach (var queued in ImGui.GetCurrentContext().InputEventsQueue)
			{
				if ((queued.Type == ImGuiInputEventType.MouseButton && queued.MouseButton.MouseSource != ImGuiMouseSource.Pen) ||
					queued.Type == ImGuiInputEventType.MouseWheel)
					desktopBusy = true;
			}
			previousDesktopPosition = desktop;

			// The latest pose sample drives the native editor and ImGui once per frame.
			if (input.Queue(xr, io, desktop, desktopBusy, dt)) desktopPositionOverride = desktop;
		}

		private static void SetDesktopCursor(float2 position) => Cursor.SetDesktopPosition(desktopPositionOverride ?? position);
	}
}
