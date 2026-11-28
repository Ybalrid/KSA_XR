using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using System.Reflection;
using System.Reflection.Emit;

namespace KSA.XR
{

	internal class XrViewports
	{
		private static XrViewports? instance = null;

		//Singletonize me
		public static XrViewports Instance
		{
			get
			{
				if (instance != null)
					return instance;

				instance = new XrViewports();
				return instance;
			}
		}

		//State machine to keept rack of the current rendering
		public enum RenderHackPasses
		{
			NormalGame,
			XR
		};

		private RenderHackPasses currentRenderHackState = RenderHackPasses.NormalGame;
		private OpenXR.EyeIndex currentXREye = OpenXR.EyeIndex.Left;

		//State machine transition function
		public void RenderFinished()
		{
			if (currentRenderHackState == RenderHackPasses.NormalGame)
			{
				currentRenderHackState = RenderHackPasses.XR;
				currentXREye = OpenXR.EyeIndex.Left;
				return;
			}

			if (currentRenderHackState == RenderHackPasses.XR)
			{
				if (currentXREye == OpenXR.EyeIndex.Left)
				{
					currentXREye = OpenXR.EyeIndex.Right;
					return;
				}

				if (currentXREye == OpenXR.EyeIndex.Right)
				{
					currentRenderHackState = RenderHackPasses.NormalGame;
					return;
				}
			}
		}

		public void ResetStateToNormal()
		{
			currentRenderHackState = RenderHackPasses.NormalGame;
		}

		//Get current renderer state. Is it normal viewport or XR buffer
		public RenderHackPasses CurrentRenderState => currentRenderHackState;
		//Get current eye for XR, is it left or right?
		public OpenXR.EyeIndex CurrentXREye => currentXREye;

		public void DebugDisplayState()
		{
			Logger.message($"RenderHack state {CurrentRenderState}");
			if (CurrentRenderState == RenderHackPasses.XR)
				Logger.message($"Eye {CurrentXREye}");
		}

	}

	[HarmonyPatch(typeof(KSA.Camera))]
	[HarmonyPatch(nameof(KSA.Camera.OnFrame))]
	static class CameraOnFrameTrackingPatch
	{
		private static KSA.Camera? trackedCamera;
		private static double3 gameCameraPosition;
		private static doubleQuat gameCameraRotation;

		internal static bool TryGetGameCameraRotation(KSA.Camera camera, out doubleQuat rotation)
		{
			rotation = gameCameraRotation;
			return ReferenceEquals(trackedCamera, camera);
		}

		internal static void RestoreGameCameraPose()
		{
			if (trackedCamera == null)
				return;

			trackedCamera.LocalPosition = gameCameraPosition;
			trackedCamera.LocalRotation = gameCameraRotation;
			trackedCamera = null;
		}

		internal static void ApplyTracking(KSA.Camera camera, double3 position, doubleQuat rotation)
		{
			// Repeated camera updates in one game frame must not compound the eye pose.
			RestoreGameCameraPose();
			gameCameraPosition = camera.LocalPosition;
			gameCameraRotation = camera.LocalRotation;
			trackedCamera = camera;

			// xrLocateViews already expresses the eye position in LOCAL space, including
			// the rotated eye separation. Rotate it by the untracked game camera only.
			// KSA's view rotation uses ECL axes, but LocalPosition can be body-fixed when
			// following a body. PositionCce converts the ECL offset to the stored position
			// space, avoiding an extra rotation of the stereo baseline by that body.
			camera.PositionCce += gameCameraRotation * position;
			camera.LocalRotation = gameCameraRotation * rotation;
		}

		static void Prefix(KSA.Camera __instance)
		{
			if (XrViewports.Instance.CurrentRenderState == XrViewports.RenderHackPasses.NormalGame)
			{
				//Compute screen correct projection
				__instance.UpdateProjection();
				return;
			}

			var xr = ModInit.openxr;
			if (xr == null || xr.Session.Handle == 0)
				return;

			//We currently only hack on the camera of
			var mainViewport = Program.MainViewport;
			if (!ReferenceEquals(__instance, mainViewport.BaseCamera))
				return;

			var pose = xr.EyeViews[((int)XrViewports.Instance.CurrentXREye)].pose;
			var rot = pose.orientation;
			var dRot = new doubleQuat(rot.x, rot.y, rot.z, rot.w);
			var pos = pose.position;
			var dPos = new double3(pos.x, pos.y, pos.z);

			ApplyTracking(__instance, dPos, dRot);

			//Recompute projection 
			__instance.UpdateProjection();
		}
	}

	[HarmonyPatch(typeof(KSA.Camera))]
	[HarmonyPatch(nameof(KSA.Camera.UpdateProjection))]
	internal static class CameraPatches
	{
		public static float4x4 CreatePerspectiveFrustumAnglesReverseZ(
			 float leftHalfAngleRad,
			 float rightHalfAngleRad,
			 float bottomHalfAngleRad,
			 float topHalfAngleRad,
			 float nearPlaneDistance,
			 float farPlaneDistance)
		{
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(nearPlaneDistance, 0f, nameof(nearPlaneDistance));
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(farPlaneDistance, 0f, nameof(farPlaneDistance));
			ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(nearPlaneDistance, farPlaneDistance, nameof(nearPlaneDistance));

			// Near-plane extents (view space).
			// Left and bottom are negative extents by convention.
			float l = MathF.Tan(leftHalfAngleRad) * nearPlaneDistance;
			float r = MathF.Tan(rightHalfAngleRad) * nearPlaneDistance;
			float b = MathF.Tan(bottomHalfAngleRad) * nearPlaneDistance;
			float t = MathF.Tan(topHalfAngleRad) * nearPlaneDistance;

			float invRL = 1f / (r - l);
			float invTB = 1f / (t - b);

			float4x4 m = float4x4.Identity;

			m.M11 = 2f * nearPlaneDistance * invRL;
			m.M12 = 0f;
			m.M13 = (r + l) * invRL;
			m.M14 = 0f;

			m.M21 = 0f;
			m.M22 = -2f * nearPlaneDistance * invTB;
			m.M23 = (t + b) * invTB;
			m.M24 = 0f;

			m.M31 = 0f;
			m.M32 = 0f;
			m.M33 = nearPlaneDistance / (farPlaneDistance - nearPlaneDistance);
			m.M34 = -1f;

			m.M41 = 0f;
			m.M42 = 0f;
			m.M43 = (nearPlaneDistance * farPlaneDistance) / (farPlaneDistance - nearPlaneDistance);
			m.M44 = 0f;

			return m;
		}
		static void Postfix(KSA.Camera __instance)
		{
			if (XrViewports.Instance.CurrentRenderState == XrViewports.RenderHackPasses.NormalGame)
				return;

			//Obtain access to ViewProjection matrices
			var _vpField = AccessTools.Field(__instance.GetType(), "_vp");
			ViewProjection vp = (ViewProjection)_vpField.GetValue(__instance);

			var _vpInvField = AccessTools.Field(__instance.GetType(), "_vpInv");
			ViewProjection vpInv = (ViewProjection)_vpInvField.GetValue(__instance);

			var xr = ModInit.openxr;
			if (xr != null && xr.Instance.Handle != 0 && xr.Session.Handle != 0)
			{
				var MainCamera = Program.MainViewport.BaseCamera;
				if (!MainCamera.Equals(__instance))
					return;

				//Get the left eye view
				var fov = xr.SysmetricalEyeFov[((int)XrViewports.Instance.CurrentXREye)];

				//TODO this will support asymetrical projections, but currently we force it to not break culling
				var projectionMatrix = CreatePerspectiveFrustumAnglesReverseZ(fov.angleLeft,
					fov.angleRight,
					fov.angleDown,
					fov.angleUp,
					__instance.NearPlane, __instance.FarPlane);

				vp.projection = projectionMatrix;

				if (!float4x4.Invert(vp.projection, out vpInv.projection))
				{
					Logger.error("Patch computed a projection matrix that is non-inversible. Cannot apply it");
				}
				else
				{
					_vpField.SetValue(__instance, vp);
					_vpInvField.SetValue(__instance, vpInv);
				}
			}
		}
	}

	[HarmonyPatch(typeof(KSA.Program))]
	[HarmonyPatch("OnFrame")]
	[HarmonyPatch(new[] { typeof(double), typeof(double) })]
	internal static class ProgramOnFramePatches
	{
		static bool runOnce = false;

		static void Prefix(KSA.Program __instance)
		{
		}

		static void Finalizer()
		{
			// Keep the eye pose through rendering, then restore the controller's game pose
			// even if the frame throws. Fly mode retains position between frames, so leaving
			// an XR offset here would accumulate it and also move the desktop camera.
			CameraOnFrameTrackingPatch.RestoreGameCameraPose();
		}
	}

	[HarmonyPatch(typeof(KSA.Program))]
	[HarmonyPatch("RenderGame")]
	internal static class ProgramRenderGamePatches
	{
		// This patch suppresses fullscreen desktop composite draws during XR passes.
		// Those XR passes still execute render/game logic for headset images, but we do not
		// want the expensive fullscreen compositing path to write transient/blank content to
		// the desktop path. Desktop output is handled separately by RendererPresentFramePatch.
		[HarmonyTranspiler]
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var replacementGeneric = AccessTools.Method(typeof(ProgramRenderGamePatches), nameof(RenderScreenspaceIfAllowed));
			foreach (var instruction in instructions)
			{
				if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
					instruction.operand is MethodInfo called &&
					called.DeclaringType == typeof(KSA.ScreenspaceRenderer) &&
					called.Name == "Render" &&
					called.IsGenericMethod)
				{
					var replacement = replacementGeneric.MakeGenericMethod(called.GetGenericArguments());
					instruction.opcode = OpCodes.Call;
					instruction.operand = replacement;
				}

				yield return instruction;
			}
		}

		static void Prefix(KSA.Program __instance)
		{
		}

		static void Postfix(KSA.Program __instance)
		{
		}

		static void RenderScreenspaceIfAllowed<T>(KSA.ScreenspaceRenderer renderer, CommandBuffer inCommandBuffer, int frameIndex, T pushConstant) where T : unmanaged
		{
			// Skip fullscreen composite when not in NormalGame to avoid rendering the XR
			// helper passes to the desktop composition target.
			if (XrViewports.Instance.CurrentRenderState != XrViewports.RenderHackPasses.NormalGame)
				return;

			renderer.Render(inCommandBuffer, frameIndex, pushConstant);
		}
	}

    [HarmonyPatch]
	internal static class SkipImGuiRenderDrawDataPatch
	{
		static IEnumerable<MethodBase> TargetMethods()
		{
			foreach (var method in AccessTools.GetDeclaredMethods(typeof(KSA.ImGuiBackendVulkanImpl)))
			{
				if (method.Name == "RenderDrawData")
					yield return method;
			}
		}

		static bool Prefix()
		{
			return XrViewports.Instance.CurrentRenderState == XrViewports.RenderHackPasses.NormalGame;
		}
	}

    // Because we skip UI rendering, we also need to clear the UiCoverageMaskSystem
    [HarmonyPatch(typeof(UiCoverageMaskSystem))]
    [HarmonyPatch(nameof(UiCoverageMaskSystem.RecordMaskGeneration))]
    internal static class SkipUiCoverageMaskPatch
    {
        private static readonly MethodInfo? ensureNeutralMaskClearedMethodInfo = AccessTools.Method(typeof(UiCoverageMaskSystem), "EnsureNeutralMaskCleared");
        private static readonly FieldInfo? occluderRectsFieldInfo = AccessTools.Field(typeof(UiCoverageMaskSystem), "_occluderRects");
		private static readonly MethodInfo? clearTileMasksIfNeededMethodInfo = AccessTools.Method(typeof(UiCoverageMaskSystem), "ClearTileMasksIfNeeded");

        static bool Prefix(UiCoverageMaskSystem __instance, CommandBuffer commandBuffer, int frameIndex)
        {
            if (XrViewports.Instance.CurrentRenderState == XrViewports.RenderHackPasses.XR) {
                object[] parameters = new object[] { commandBuffer };
                ensureNeutralMaskClearedMethodInfo?.Invoke(__instance, parameters);
                ((List<float4>?)occluderRectsFieldInfo?.GetValue(__instance))?.Clear();
                clearTileMasksIfNeededMethodInfo?.Invoke(__instance, parameters);
                return false;
            }
            return true;
        }
	}

    // This patch is explicitly here to suppress the two blank XR-phase frames that
    // would otherwise be presented to the game's desktop SurfaceKHR swapchain.
    // We capture the valid NormalGame composite once, then replay it during XR passes.
    [HarmonyPatch(typeof(global::Core.Renderer))]
	[HarmonyPatch("PresentFrame")]
	internal static class RendererPresentFramePatch
	{
		static readonly FieldInfo? FrameResourcesField = AccessTools.Field(typeof(global::Core.Renderer), "_frameResources");

		static void Prefix(global::Core.Renderer __instance)
		{
			var xr = ModInit.openxr;
			if (xr == null || xr.Session.Handle == 0)
				return;

			if (FrameResourcesField == null)
				return;

			var frameResources = FrameResourcesField.GetValue(__instance) as Brutal.VulkanApi.Abstractions.FrameResources[];
			if (frameResources == null || frameResources.Length == 0)
				return;

			int frameIndex = __instance.SwapchainImageIndex;
			if (frameIndex < 0 || frameIndex >= frameResources.Length)
				return;

			var currentFrame = frameResources[frameIndex];
			var extent = __instance.Extent;
			var size = new int2(extent.Width, extent.Height);
			var swapchainImage = currentFrame.ColorImage;
			var colorFormat = __instance.ColorFormat;

			if (XrViewports.Instance.CurrentRenderState == XrViewports.RenderHackPasses.NormalGame)
			{
				// Capture the fully composited desktop frame (including UI) right before present.
				xr.UpdateDesktopCompositeBuffer(
					swapchainImage,
					size,
					colorFormat,
					VkImageLayout.PresentSrcKHR);
				return;
			}

			// XR passes still reach PresentFrame; overwrite the present image with the last
			// valid desktop composite so the window does not show blank/flickering frames.
			xr.BlitDesktopCompositeBufferTo(
				swapchainImage,
				size,
				VkImageLayout.PresentSrcKHR);
		}
	}
}

