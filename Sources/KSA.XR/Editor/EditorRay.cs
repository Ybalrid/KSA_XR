using Brutal.Numerics;

namespace KSA.XR.Editor
{
	internal readonly record struct EditorRay(double3 Origin, doubleQuat Orientation)
	{
		internal double3 Direction => Orientation * new double3(0, 0, -1);
		internal double3 At(double distance) => Origin + Direction * distance;

		internal static EditorRay? ForHand(OpenXR xr, OpenXR.HandIndex hand)
		{
			var aim = xr.GetHandAim(hand);
			if (!aim.Tracked) return null;
			var p = aim.Pose.position;
			var q = aim.Pose.orientation;
			return new(new double3(p.x, p.y, p.z), new doubleQuat(q.x, q.y, q.z, q.w));
		}

		// In the editor, the untracked camera origin is zero in KSA's ego space.
		// Use the same anchor rotation as the eye offsets and pane rendering.
		internal Ray ToEgo(Camera anchor) => new(anchor.LocalRotation * Origin, anchor.LocalRotation * Direction);
	}

	internal sealed class RayGrab
	{
		private const double Deadzone = 0.18;
		private readonly double3 offset;
		private readonly double min, max;
		internal double Distance { get; private set; }

		internal RayGrab(EditorRay ray, double3 position, double min, double max)
		{
			this.min = min;
			this.max = max;
			Distance = Math.Clamp(double3.Dot(position - ray.Origin, ray.Direction), min, max);
			offset = position - ray.At(Distance);
		}

		internal void AdjustDistance(float stickY, double dt)
		{
			double magnitude = Math.Clamp((Math.Abs(stickY) - Deadzone) / (1 - Deadzone), 0, 1);
			double speed = Math.Max(1, Distance);
			Distance = Math.Clamp(Distance + Math.CopySign(magnitude, stickY) * speed * Math.Clamp(dt, 0, 0.05), min, max);
		}

		internal double3 Position(EditorRay ray) => ray.At(Distance) + offset;
	}
}
