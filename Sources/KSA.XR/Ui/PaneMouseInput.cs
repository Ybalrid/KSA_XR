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
	internal readonly record struct PaneMouseSample(PaneMouseTarget? Target, bool SelectActive, bool SelectDown);

	internal sealed class PaneMouseInput
	{
		private OpenXR.HandIndex? pressedHand;
		private bool leftReleased, rightReleased;
		internal bool HasVirtualMouse { get; private set; }
		internal bool HasVirtualPress => pressedHand.HasValue;
		internal void ResetArming() => leftReleased = rightReleased = false;

		// Track the trigger even away from the pane so moving a held trigger onto it
		// cannot start a second press.
		internal bool Queue(ImGuiIOPtr io, PaneMouseSample left, PaneMouseSample right, float2 desktop, bool desktopBusy)
		{
			bool pressLeft = leftReleased && left.SelectActive && left.SelectDown && left.Target.HasValue;
			bool pressRight = rightReleased && right.SelectActive && right.SelectDown && right.Target.HasValue;
			leftReleased = left.SelectActive && !left.SelectDown;
			rightReleased = right.SelectActive && !right.SelectDown;

			if (pressedHand is { } held)
			{
				var sample = held == OpenXR.HandIndex.Left ? left : right;
				if (desktopBusy || !sample.SelectActive || sample.Target is not { } target)
					return ReturnToDesktop(io, desktop);

				QueueMouse(io, target, sample.SelectDown ? null : false);
				if (!sample.SelectDown) pressedHand = null;
				return true;
			}

			// Prefer a new press over hover. With two hover hits, use the right hand.
			var hover = pressLeft ? left.Target : right.Target ?? left.Target;
			if (desktopBusy || hover is not { } next) return ReturnToDesktop(io, desktop);

			bool press = pressLeft || pressRight;
			QueueMouse(io, next, press ? true : null);
			HasVirtualMouse = true;
			if (press) pressedHand = pressLeft ? OpenXR.HandIndex.Left : OpenXR.HandIndex.Right;
			return true;
		}

		private static void QueueMouse(ImGuiIOPtr io, PaneMouseTarget target, bool? buttonDown)
		{
			var source = ImGui.GetCurrentContext().InputEventsNextMouseSource;
			io.AddMouseSourceEvent(ImGuiMouseSource.Pen);
			io.AddMousePosEvent(target.Position.X, target.Position.Y);
			if ((io.BackendFlags & ImGuiBackendFlags.HasMouseHoveredViewport) != 0)
				io.AddMouseViewportEvent(target.Viewport);
			if (buttonDown is { } down) io.AddMouseButtonEvent(0, down);
			io.AddMouseSourceEvent(source);
		}

		private bool ReturnToDesktop(ImGuiIOPtr io, float2 desktop)
		{
			if (!HasVirtualMouse) return false;
			if (pressedHand.HasValue)
			{
				// This is a cancellation. A release must not activate the last widget.
				var context = ImGui.GetCurrentContext();
				if (context.ActiveIdSource == ImGuiInputSource.Mouse) ImGui.Internal.ClearActiveID();
				var source = context.InputEventsNextMouseSource;
				io.AddMouseSourceEvent(ImGuiMouseSource.Pen);
				io.AddMouseButtonEvent(0, false);
				io.AddMouseSourceEvent(source);
				pressedHand = null;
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
		private static readonly PaneMouseInput mouse = new();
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
			EyeRenderOrderPatches.InsertBefore(codes, index, [CodeInstruction.Call(typeof(EditorPaneInputPatches), nameof(QueueInput))]);
			return codes;
		}

		private static void QueueInput()
		{
			desktopPositionOverride = null;
			var xr = ModInit.openxr;
			bool eligible = xr is { IsSessionRunning: true, SessionState: XrSessionState.XR_SESSION_STATE_FOCUSED } &&
				Program.EditorFlag && Program.DrawUI && VehicleEditor.ShowPartWindow && !Program.IsModalOpen();
			if (!eligible && !mouse.HasVirtualMouse)
			{
				previousDesktopPosition = null;
				// A trigger held while reopening the catalog must not click.
				mouse.ResetArming();
				return;
			}

			var io = ImGui.GetIO();
			if (!io.AppAcceptingEvents) return;
			var window = Program.GetWindow();
			var cursor = window.CursorPos;
			var desktop = new float2((float)cursor.X, (float)cursor.Y);
			if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
			{
				var origin = window.Position;
				desktop += new float2(origin.X, origin.Y);
			}

			bool desktopBusy = Program.HasMouseInputLatch || (!mouse.HasVirtualPress && ImGui.IsAnyMouseDown()) ||
				(previousDesktopPosition is { } previous && desktop != previous);
			foreach (var input in ImGui.GetCurrentContext().InputEventsQueue)
			{
				if ((input.Type == ImGuiInputEventType.MouseButton && input.MouseButton.MouseSource != ImGuiMouseSource.Pen) ||
					input.Type == ImGuiInputEventType.MouseWheel)
					desktopBusy = true;
			}
			previousDesktopPosition = desktop;

			// XR poses and catalog hits are recorded after GUI construction, so use the
			// latest completed sample here, before native widgets process input.
			var left = eligible ? ReadPointer(xr!, OpenXR.HandIndex.Left) : default;
			var right = eligible ? ReadPointer(xr!, OpenXR.HandIndex.Right) : default;
			if (mouse.Queue(io, left, right, desktop, desktopBusy)) desktopPositionOverride = desktop;
		}

		private static PaneMouseSample ReadPointer(OpenXR xr, OpenXR.HandIndex hand)
		{
			var state = xr.GetHandPointerState(hand);
			var target = state.AimTracked ? xr.EditorParts?.GetMouseTarget(hand) : null;
			return new PaneMouseSample(target, state.SelectActive, state.SelectDown);
		}

		private static void SetDesktopCursor(float2 position) => Cursor.SetDesktopPosition(desktopPositionOverride ?? position);
	}
}
