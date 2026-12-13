using Brutal.Logging;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Evergine.Bindings.OpenXR;
using HarmonyLib;
using KSA.Rendering;
using RenderCore;

namespace KSA.XR.Runtime
{
	internal sealed class XrViewports
	{
		private sealed class EyeLease : IViewportOwner
		{
			internal IGameViewport? Viewport;
			internal int2 PreviousSize;
		}

		private readonly EyeLease[] eyes = [new(), new()];

		internal IGameViewport? GetViewport(int eye) => eyes[eye].Viewport;

		internal void Claim(ReadOnlySpan<int2> sizes)
		{
			if (ViewportRegistry.AvailableSecondaryCount < eyes.Length)
				throw new InvalidOperationException("XR needs two free secondary camera slots. Close an added or docking camera and try again.");

			try
			{
				for (int eye = 0; eye < eyes.Length; ++eye)
				{
					var lease = eyes[eye];
					if (!ViewportRegistry.TryClaimSecondaryViewport(lease, out var viewport))
						throw new InvalidOperationException("Could not reserve both secondary camera slots for XR.");

					lease.Viewport = viewport;
					lease.PreviousSize = viewport.Size;
					viewport.SetVisible(false);
					if (viewport.Size != sizes[eye] && !viewport.RequestResize(sizes[eye]))
						throw new InvalidOperationException($"KSA refused to resize XR eye {(OpenXR.EyeIndex)eye} to {sizes[eye]}.");
					// KSA fits game viewports to the desktop on rebuild. Lock out new
					// size requests after queuing ours. KSA applies the queued size
					// and restores resize permission when the lease is released.
					viewport.SetResizeAllowed(false);

					Logger.message($"Reserved XR {(OpenXR.EyeIndex)eye} viewport {viewport.Id}, shader slot {viewport.ShaderSlot}, requested {sizes[eye]}.");
				}
			}
			catch
			{
				Release();
				throw;
			}
		}

		internal void SetVisible(bool visible)
		{
			foreach (var eye in eyes)
				if (ViewportRegistry.TryGetOwned(eye, out var viewport)) viewport.SetVisible(visible);
		}

		internal void Release()
		{
			foreach (var eye in eyes)
			{
				eye.Viewport = null;
				if (!ViewportRegistry.TryGetOwned(eye, out var viewport)) continue;

				ViewportRegistry.ReleaseSecondaryViewport(eye);
				// Return the slot now. KSA can restore its old size on its next
				// viewport update, or supersede this resize when a new owner claims it.
				viewport.RequestResize(eye.PreviousSize);
				Logger.message($"Returned XR viewport {viewport.Id} to the secondary camera pool.");
			}
		}

		internal RenderImage? GetColorImage(int eye, bool useComposite, int2? size = null)
		{
			if (!ViewportRegistry.TryGetOwned(eyes[eye], out var viewport))
				return null;

			var color = (useComposite ? viewport.MainTarget : viewport.OffscreenTarget)?.ColorImage;
			if (color is not { Samples: VkSampleCountFlags._1Bit })
				return null;
			if (size is { } extent && (viewport.Size != extent || color.Width != extent.X || color.Height != extent.Y))
				return null;
			return color;
		}

		internal int IndexOf(IViewport viewport)
		{
			for (int eye = 0; eye < eyes.Length; ++eye)
				if (ReferenceEquals(eyes[eye].Viewport, viewport) &&
					ViewportRegistry.TryGetOwned(eyes[eye], out var owned) && ReferenceEquals(owned, viewport))
					return eye;
			return -1;
		}

		internal doubleQuat PrepareCameras(IGameViewport anchorViewport, ReadOnlySpan<XrView> views, ReadOnlySpan<XrFovf> fovs, double dt)
		{
			// KSA selects the map camera here when the desktop enters map mode.
			var anchor = anchorViewport.GetCamera();
			var anchorPosition = anchor.PositionCce;
			var anchorRotation = anchor.LocalRotation;

			for (int eye = 0; eye < eyes.Length; ++eye)
			{
				var viewport = eyes[eye].Viewport!;
				viewport.SetInsideVehicle(anchorViewport.RendersInterior());
				ApplyEyeCamera(anchor, viewport.BaseCamera, anchorPosition, anchorRotation, views[eye].pose, fovs[eye], dt);
			}

			return anchorRotation;
		}

		internal static void ApplyEyeCamera(Camera anchor, Camera camera, double3 anchorPosition, doubleQuat anchorRotation, XrPosef pose, XrFovf fov, double dt)
		{
			camera.Parent = anchor.Parent;
			camera.NoRotation = anchor.NoRotation;
			if (anchor.Following is { } following)
			{
				if (!ReferenceEquals(following, camera.Following) || anchor.TidalLocking != camera.TidalLocking)
					camera.SetFollow(following, anchor.TidalLocking, changeControl: false, alert: false);
			}
			else if (camera.Following != null)
			{
				camera.Unfollow(changeControl: false);
			}

			camera.NearbyCelestial = anchor.NearbyCelestial;
			camera.DistanceToNearbyCelestialKm = anchor.DistanceToNearbyCelestialKm;
			camera.DistanceToNearbyCelestialSurfaceMeanKm = anchor.DistanceToNearbyCelestialSurfaceMeanKm;
			camera.CurrentAltitudeKm = anchor.CurrentAltitudeKm;
			camera.NearbyCelestialTerrainHeight = anchor.NearbyCelestialTerrainHeight;

			// CCE applies the eye offset in ECL, even when LocalPosition is
			// stored body-fixed. Both eyes use the same untracked anchor rotation.
			var p = pose.position;
			var q = pose.orientation;
			camera.PositionCce = anchorPosition + anchorRotation * new double3(p.x, p.y, p.z);
			camera.LocalRotation = anchorRotation * new doubleQuat(q.x, q.y, q.z, q.w);

			// The symmetric XR frustum has its own aspect. KSA uploads the target
			// size separately and builds the projection and culling planes here.
			camera.SetOrthographic(false);
			camera.AspectRatio = MathF.Tan(fov.angleRight) / MathF.Tan(fov.angleUp);
			camera.SetFieldOfView(2f * fov.angleUp * (180f / MathF.PI));
			camera.OnFrame(dt);
		}
	}

	[HarmonyPatch(typeof(Program), "OnPreRender", new[] { typeof(double) })]
	internal static class StereoFramePreparationPatch
	{
		static void Prefix(double __0) => ModInit.openxr?.PrepareStereoFrame(__0);
	}

	[HarmonyPatch(typeof(Program), "RenderViewport", new[] { typeof(CommandBuffer), typeof(IViewport), typeof(int) })]
	internal static class StereoEyeRecordedPatch
	{
		static void Postfix(IViewport __1) => ModInit.openxr?.RecordEyeOutput(__1);
	}

	[HarmonyPatch(typeof(global::Core.Renderer), nameof(global::Core.Renderer.TrySubmitFrame),
		new[] { typeof(Span<VkSemaphore>), typeof(Span<VkPipelineStageFlags>), typeof(Span<VkSemaphore>) })]
	internal static class StereoFrameSubmittedPatch
	{
		static void Postfix(global::Core.Renderer __instance, FrameResult __result) =>
			ModInit.openxr?.RecordGameSubmission(__instance, __result);
	}

	[HarmonyPatch(typeof(Program), "OnFrame", new[] { typeof(double), typeof(double) })]
	internal static class StereoFrameCleanupPatch
	{
		static void Finalizer(Exception? __exception)
		{
			if (__exception == null || ModInit.openxr is not { } xr) return;
			// Program.Main disposes the renderer on unwind. Device loss in
			// Dispose can replace the exception that triggered shutdown.
			if (xr.Session.Handle != 0)
				DefaultCategory.Log.Error($"[KSA_XR] KSA frame {Program.FrameNumber} failed before renderer teardown. {__exception}");
			xr.AbortStereoFrame();
		}
	}
}

