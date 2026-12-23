using Brutal.ImGuiApi;
using Brutal.Numerics;
using Evergine.Bindings.OpenXR;
using KSA.XR.Ui;

namespace KSA.XR.Editor
{
	internal sealed class EditorInteraction
	{
		internal readonly record struct CatalogPress(OpenXR.HandIndex Hand, EditorRay Ray);
		private readonly record struct Hand(EditorRay? Ray, bool ButtonActive, bool Down, bool Pressed, float Depth);
		private readonly record struct PanePress(OpenXR.HandIndex Hand, EditorPanes.Pane Pane, ImGuiID Window);

		internal EditorPartInteraction Parts { get; } = new();
		internal PaneMouseInput Mouse { get; } = new();
		private readonly bool[] armed = new bool[2];
		private PanePress? pressedPane;
		private RayGrab? paneGrab;
		private CatalogPress? catalogPress;

		internal double? GetPartDistance(OpenXR.HandIndex hand) => Parts.GetDistance(hand);
		internal CatalogPress? GetCatalogPress() => Mouse.HasVirtualPress ? catalogPress : null;

		internal void TransferCatalogGrab(VehicleEditor editor, Part part, IViewport viewport, in double4x4 assembly, CatalogPress press)
		{
			Parts.GrabFromCatalog(editor, part, viewport, in assembly, press.Hand, press.Ray);
			pressedPane = null;
			catalogPress = null;
		}

		internal void Reset()
		{
			Array.Clear(armed);
			pressedPane = null;
			paneGrab = null;
			catalogPress = null;
			Parts.Cancel();
		}

		internal bool Queue(OpenXR xr, ImGuiIOPtr io, float2 desktop, bool desktopBusy, double dt)
		{
			Parts.ClearPointer();
			catalogPress = null;
			if (desktopBusy || !Program.EditorFlag || Program.Editor == null || !xr.IsSessionRunning ||
				xr.SessionState != XrSessionState.XR_SESSION_STATE_FOCUSED)
			{
				Reset();
				return Mouse.ReturnToDesktop(io, desktop);
			}

			var left = ReadHand(xr, OpenXR.HandIndex.Left);
			var right = ReadHand(xr, OpenXR.HandIndex.Right);
			var panes = xr.EditorPanes;
			bool modal = Program.IsModalOpen();
			if (Parts.HoldingHand is { } held)
			{
				var hand = held == OpenXR.HandIndex.Left ? left : right;
				if (hand is { Ray: { } ray, ButtonActive: true } && !modal)
					Parts.SetPointer(held, ray, pressed: false, released: !hand.Down, hand.Depth, dt);
				else
					Parts.Cancel();
				return Mouse.ReturnToDesktop(io, desktop);
			}

			if (pressedPane is { } press)
			{
				var hand = press.Hand == OpenXR.HandIndex.Left ? left : right;
				return UpdatePanePress(io, desktop, dt, panes, press, hand);
			}

			var leftHit = left.Ray is { } leftRay ? panes?.FindHit(leftRay) : null;
			var rightHit = right.Ray is { } rightRay ? panes?.FindHit(rightRay) : null;
			// A new press chooses the hand for this interaction. Prefer the right
			// hand when both can hover the same kind of target.
			bool useLeft = left.Pressed || (!right.Pressed && (right.Ray == null || (rightHit == null && leftHit != null)));
			var index = useLeft ? OpenXR.HandIndex.Left : OpenXR.HandIndex.Right;
			var pointer = useLeft ? left : right;
			var hit = useLeft ? leftHit : rightHit;
			if (pointer.Ray is not { } aim) return Mouse.ReturnToDesktop(io, desktop);
			if (hit is not { } contact)
			{
				if (!modal && EditorPartPatches.Installed)
					Parts.SetPointer(index, aim, pointer.Pressed, released: false, 0, dt);
				return Mouse.ReturnToDesktop(io, desktop);
			}

			var pane = contact.Pane;
			if (contact.ImGuiPosition is not { } position)
			{
				if (pointer.Pressed)
				{
					paneGrab = new(aim, pane.Center, 0.3, 5);
					pressedPane = new(index, pane, pane.WindowId);
				}
				return Mouse.ReturnToDesktop(io, desktop);
			}

			if (pane.GetMouseTarget(position) is not { } target) return Mouse.ReturnToDesktop(io, desktop);
			if (pointer.Pressed)
			{
				pressedPane = new(index, pane, pane.WindowId);
				if (pane.Id == EditorPanes.Kind.Catalog) catalogPress = new(index, aim);
			}
			return Mouse.Queue(io, target, pointer.Pressed ? true : null);
		}

		private Hand ReadHand(OpenXR xr, OpenXR.HandIndex index)
		{
			var ray = EditorRay.ForHand(xr, index);
			var input = xr.GetEditorHandInput(index);
			bool active = ray.HasValue && input.SelectActive;
			bool pressed = active && input.SelectDown && armed[(int)index];
			armed[(int)index] = active && !input.SelectDown;
			return new(ray, active, input.SelectDown, pressed, input.Depth);
		}

		private bool UpdatePanePress(ImGuiIOPtr io, float2 desktop, double dt, EditorPanes? panes, PanePress press, Hand hand)
		{
			var pane = press.Pane;
			if (!hand.ButtonActive || hand.Ray is not { } ray || panes?.IsInteractive(pane) != true || pane.WindowId != press.Window)
			{
				pressedPane = null;
				paneGrab = null;
				return Mouse.ReturnToDesktop(io, desktop);
			}

			if (paneGrab is { } grab)
			{
				if (hand.Down)
				{
					grab.AdjustDistance(hand.Depth, dt);
					var position = grab.Position(ray);
					pane.Center = new(position.X, position.Y, Math.Min(position.Z, -0.25));
				}
				else
				{
					paneGrab = null;
					pressedPane = null;
				}
				return Mouse.ReturnToDesktop(io, desktop);
			}

			var target = pane.Intersect(ray, includeHandles: false)?.ImGuiPosition is { } positionOnPane
				? pane.GetMouseTarget(positionOnPane) : null;
			if (!hand.Down)
			{
				pressedPane = null;
				return target is { } release ? Mouse.Queue(io, release, false) : Mouse.ReturnToDesktop(io, desktop);
			}

			if (pane.Id == EditorPanes.Kind.Catalog) catalogPress = new(press.Hand, ray);
			// ImGui drag-and-drop keeps the button down outside the originating
			// pane. An invalid position prevents any other window from taking it.
			return Mouse.Queue(io, target ?? new(new float2(-float.MaxValue), pane.ViewportId), null);
		}
	}
}
