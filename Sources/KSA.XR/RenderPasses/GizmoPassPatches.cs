using System.Reflection;
using Brutal.Logging;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;

namespace KSA_XR.RenderPasses
{
	[HarmonyPatch]
	internal static class GizmoPassResizePatch
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method(typeof(Program), "RebuildViewport", [typeof(IViewport)]);
			yield return AccessTools.Method(typeof(Program), nameof(Program.RebuildRenderer), [typeof(bool)]);
		}

		static void Postfix()
		{
			// The two native rebuilds wait for GPU work. The per-viewport call to
			// GizmoPass.Rebuild(IViewport) is empty, and a window rebuild returns
			// these images to window size. Rebuild the existing pair here.
			if (GizmoPass.ColorImage is not { } color || GizmoPass.DepthImage is not { } depth) return;

			var extent = GetSharedExtent(Program.GetRenderer());
			bool resizeColor = color.Width != extent.Width || color.Height != extent.Height;
			bool resizeDepth = depth.Width != extent.Width || depth.Height != extent.Height;
			if (!resizeColor && !resizeDepth) return;

			if (resizeColor)
			{
				color.Rebuild(extent.Width, extent.Height);
				GizmoPass.UpdateDescriptorSet();
			}
			if (resizeDepth)
				depth.Rebuild(extent.Width, extent.Height);

			DefaultCategory.Log.Info($"[KSA_XR] Rebuilt shared gizmo attachments. Color {color.Width}x{color.Height}, depth {depth.Width}x{depth.Height}.");
		}

		internal static bool Covers(int width, int height) =>
			GizmoPass.ColorImage is { } color && color.Width >= width && color.Height >= height &&
			GizmoPass.DepthImage is { } depth && depth.Width >= width && depth.Height >= height;

		private static VkExtent2D GetSharedExtent(global::Core.Renderer renderer)
		{
			// GizmoPass.Run uses the viewport's offscreen render area with these
			// shared attachments. Hidden viewports can become visible after rebuild.
			// Copy.frag reads absolute texels, so smaller views use the same origin.
			var extent = renderer.Extent;
			foreach (var viewport in ViewportRegistry.Views)
			{
				if ((viewport.OptionFlags & ViewportOptionFlags.RenderGizmos) == 0) continue;
				var offscreen = viewport.OffscreenTarget.Extent;
				extent.Width = Math.Max(extent.Width, offscreen.Width);
				extent.Height = Math.Max(extent.Height, offscreen.Height);
			}
			return extent;
		}
	}
}
