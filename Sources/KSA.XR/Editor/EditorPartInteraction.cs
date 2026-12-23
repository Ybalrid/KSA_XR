using Brutal.GlfwApi;
using Brutal.Numerics;

namespace KSA.XR.Editor
{
	internal sealed class EditorPartInteraction
	{
		private const double MaximumDistance = 100;
		private readonly record struct Sample(OpenXR.HandIndex Hand, EditorRay Ray, bool Pressed, bool Released);
		private Sample? sample;
		private ulong sampleFrame;
		private VehicleEditor? owner;
		private Part? grabbed;
		private Part? controllerHover;
		private RayGrab? grab;
		private bool testedHover, updatedGrab;
		private double? hitDistance;
		internal OpenXR.HandIndex? HoldingHand { get; private set; }

		internal bool OwnsGrab(VehicleEditor editor) =>
			ReferenceEquals(owner, editor) && grabbed is { Grabbed: true } && ReferenceEquals(grabbed, editor.Highlighted);

		private bool IsCurrent(VehicleEditor editor) =>
			sample.HasValue && sampleFrame == Program.FrameNumber && Program.EditorFlag && ReferenceEquals(editor, Program.Editor);

		internal void SetPointer(OpenXR.HandIndex hand, EditorRay ray, bool pressed, bool released, float depth, double dt)
		{
			sample = new(hand, ray, pressed, released);
			sampleFrame = Program.FrameNumber;
			if (!released) grab?.AdjustDistance(depth, dt);
		}

		internal void ClearPointer()
		{
			sample = null;
			hitDistance = null;
		}

		internal void BeforeEditorFrame(VehicleEditor editor)
		{
			testedHover = updatedGrab = false;
			hitDistance = null;
			if (HoldingHand.HasValue && (!OwnsGrab(editor) || !IsCurrent(editor))) Cancel();
			if (!IsCurrent(editor)) ClearHover(editor);
		}

		internal Ray? HoverRay(VehicleEditor editor, Camera camera)
		{
			if (!IsCurrent(editor)) return null;
			testedHover = true;
			return sample!.Value.Ray.ToEgo(camera);
		}

		internal void RecordHoverDistance(VehicleEditor editor, double distance)
		{
			if (testedHover && IsCurrent(editor) && distance > 0 && distance <= MaximumDistance &&
				(hitDistance == null || distance < hitDistance))
				hitDistance = distance;
		}

		internal Ray? SnapRay(VehicleEditor editor, Camera camera) =>
			OwnsGrab(editor) && IsCurrent(editor) ? sample!.Value.Ray.ToEgo(camera) : null;

		internal double3 GrabPoint(VehicleEditor editor, Camera camera, double3 desktopPoint)
		{
			if (!OwnsGrab(editor) || !IsCurrent(editor)) return desktopPoint;
			updatedGrab = true;
			return camera.LocalRotation * grab!.Position(sample!.Value.Ray);
		}

		internal void AfterEditorFrame(VehicleEditor editor, IGameViewport viewport)
		{
			if (!IsCurrent(editor) || sample is not { } pointer) return;
			if (HoldingHand.HasValue)
			{
				if (!OwnsGrab(editor) || pointer.Released)
					EndGrab(commit: updatedGrab && pointer.Released);
				return;
			}

			if (!testedHover) return;
			controllerHover = editor.Highlighted;
			if (controllerHover is not { Grabbed: false } part)
			{
				hitDistance = null;
				return;
			}
			if (hitDistance == null || !pointer.Pressed || !EditorPartPatches.CanGrabPart(editor)) return;

			var camera = viewport.GetCamera();
			var assembly = editor.EditingSpace.GetMatrixAsmb2Ego(camera);
			// KSA toggles part grabs on mouse-up. Enter that path on trigger press,
			// then finish through DropGrabbedPart when the trigger is released.
			editor.OnMouseButton(Program.GetWindow(), GlfwMouseButton.Left, GlfwButtonAction.Release, 0);
			if (ReferenceEquals(part, editor.Highlighted) && part.Grabbed)
				BeginGrab(editor, part, camera, in assembly, pointer.Hand, pointer.Ray);
		}

		internal void GrabFromCatalog(VehicleEditor editor, Part part, IViewport viewport, in double4x4 assembly,
			OpenXR.HandIndex hand, EditorRay ray)
		{
			BeginGrab(editor, part, viewport.GetCamera(), in assembly, hand, ray);
			// The catalog is drawn after the normal editor update for this frame.
			// The same physical press takes over on the next update.
		}

		private void BeginGrab(VehicleEditor editor, Part part, Camera camera, in double4x4 assembly,
			OpenXR.HandIndex hand, EditorRay ray)
		{
			var position = doubleQuat.Inverse(camera.LocalRotation) * part.PositionEgo(in assembly);
			owner = editor;
			grabbed = part;
			controllerHover = part;
			grab = new(ray, position, 0.2, MaximumDistance);
			HoldingHand = hand;
		}

		internal double? GetDistance(OpenXR.HandIndex hand) =>
			HoldingHand == hand ? grab?.Distance : sample?.Hand == hand ? hitDistance : null;

		internal void Cancel()
		{
			ClearPointer();
			EndGrab(commit: false);
			if (Program.EditorFlag && Program.Editor is { } editor) ClearHover(editor);
			else controllerHover = null;
		}

		private void ClearHover(VehicleEditor editor)
		{
			// A desktop click can arrive before the next native hover update.
			if (controllerHover is { Grabbed: false } part && ReferenceEquals(editor.Highlighted, part))
				EditorPartPatches.ClearHover(editor, part);
			controllerHover = null;
		}

		private void EndGrab(bool commit)
		{
			try
			{
				if (Program.EditorFlag && ReferenceEquals(owner, Program.Editor) && owner is { } editor && OwnsGrab(editor))
					EditorPartPatches.Drop(editor, grabbed!, commit);
			}
			finally
			{
				HoldingHand = null;
				owner = null;
				grabbed = null;
				grab = null;
			}
		}
	}
}
