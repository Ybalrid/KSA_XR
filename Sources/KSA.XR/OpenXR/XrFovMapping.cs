using Brutal.Numerics;
using Evergine.Bindings.OpenXR;

namespace KSA.XR.Runtime
{
	internal static class XrFovMapping
	{
		internal static (int2 Min, int2 Max) SourceRectangle(XrFovf rendered, XrFovf submitted, int2 size)
		{
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size.X);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size.Y);
			double left = Math.Tan(rendered.angleLeft);
			double right = Math.Tan(rendered.angleRight);
			double down = Math.Tan(rendered.angleDown);
			double up = Math.Tan(rendered.angleUp);
			if (!(right > left) || !(up > down)) throw new ArgumentException("Rendered FOV has no positive extent.");

			// Perspective image coordinates are linear in the tangents, not angles.
			// The game's Vulkan projection puts +Y at the top of the source image.
			double u0 = (Math.Tan(submitted.angleLeft) - left) / (right - left);
			double u1 = (Math.Tan(submitted.angleRight) - left) / (right - left);
			double v0 = (up - Math.Tan(submitted.angleUp)) / (up - down);
			double v1 = (up - Math.Tan(submitted.angleDown)) / (up - down);
			const double tolerance = 1e-6;
			if (!double.IsFinite(u0) || !double.IsFinite(u1) || !double.IsFinite(v0) || !double.IsFinite(v1) ||
				!(u1 > u0) || !(v1 > v0) || u0 < -tolerance || v0 < -tolerance || u1 > 1 + tolerance || v1 > 1 + tolerance)
				throw new ArgumentException("Submitted FOV is not contained in the rendered FOV.");

			// vkCmdBlitImage accepts integer source edges. Round to pixel boundaries
			// and retain at least one pixel in each dimension.
			int x0 = Math.Clamp((int)Math.Round(Math.Clamp(u0, 0, 1) * size.X), 0, size.X - 1);
			int y0 = Math.Clamp((int)Math.Round(Math.Clamp(v0, 0, 1) * size.Y), 0, size.Y - 1);
			int x1 = Math.Clamp((int)Math.Round(Math.Clamp(u1, 0, 1) * size.X), x0 + 1, size.X);
			int y1 = Math.Clamp((int)Math.Round(Math.Clamp(v1, 0, 1) * size.Y), y0 + 1, size.Y);
			return (new int2(x0, y0), new int2(x1, y1));
		}
	}
}
