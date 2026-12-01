using Brutal.Logging;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Evergine.Bindings.OpenXR;
using KSA.Rendering;
using RenderCore;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		private readonly record struct RecordedEye(RenderImage Color, VkImage Image, int Generation);

		private readonly XrViewports xrViewports = new();
		private readonly RecordedEye?[] recordedEyes = new RecordedEye?[2];
		private readonly (int2 Min, int2 Max)[] eyeSourceRectangles = new (int2, int2)[2];
		private global::Core.Renderer? recordingRenderer;
		private ulong recordingGameFrame;
		private doubleQuat eyeAnchorRotation;
		private bool stereoPreparationVisited;
		private bool gameFrameSubmitted;
		private bool frameInFlight;
		private bool stereoTransferFailed;
		private bool loggedFirstStereoFrame;
		private string? lastStereoError;
		private VkFormat eyeSourceFormat;
		private VkFilter eyeBlitFilter;
#if DEBUG
		internal bool RenderEyeViewportsOnly;
		private bool loggedNativeEyeCompletion;
#endif

		private static readonly HashSet<XrResult> sessionLossAllowedResults = new() { XrResult.XR_SESSION_LOSS_PENDING };

		internal IGameViewport? GetEyeViewport(int eye) => xrViewports.GetViewport(eye);
		internal ExhaustPass EngineExhaust { get; } = new();
		internal OceanPass Ocean { get; } = new();
		internal RingPass Rings { get; } = new();
		internal SunShadowPass SunShadows { get; } = new();

		private void ResetRenderingStateTracking()
		{
			frameInFlight = false;
			ClearEyeRecording();
		}

		private void ClearEyeRecording()
		{
			xrViewports.SetVisible(false);
			recordingRenderer = null;
			gameFrameSubmitted = false;
			Array.Clear(recordedEyes);
		}

		private bool BeginStereoFrame()
		{
			var frameState = SynchronizeAndBeginFrame();
			xrDisplayTime = frameState.predictedDisplayTime;
			frameInFlight = true;
			return frameState.shouldRender;
		}

		internal void PrepareStereoFrame(double dt)
		{
			stereoPreparationVisited = true;
			if (instance.Handle == 0) return;

			try
			{
				HandleAllPendingXREvents();
				if (!hasSessionBegan || !BeginStereoFrame() || stereoTransferFailed ||
					Program.EditorFlag || Program.RendererRebuildNeeded) return;

				for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
				{
					// The normal viewport update applies resize requests before this
					// hook. Wait for both full-sized targets before showing either eye.
					var color = xrViewports.GetSizedColorImage(eye, eyeRenderTargetSizes[eye]);
					if (color == null) return;
					if (color.Format != eyeSourceFormat)
						throw new InvalidOperationException($"XR eye source format changed from {eyeSourceFormat} to {color.Format}.");
					if (xrViewports.GetViewport(eye) is { } viewport &&
						(viewport.OptionFlags & ViewportOptionFlags.RenderGizmos) != 0 &&
						!GizmoPassResizePatch.Covers(color.Width, color.Height))
						throw new InvalidOperationException($"XR {(EyeIndex)eye} needs shared gizmo attachments at least {color.Width}x{color.Height}.");
				}

				if (!LocateViewsAndActionSpaces(xrDisplayTime)) return;
				for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
					eyeSourceRectangles[eye] = XrFovMapping.SourceRectangle(symetricalEyeFov[eye], submittedEyeFov[eye], eyeRenderTargetSizes[eye]);

				eyeAnchorRotation = xrViewports.PrepareCameras(Program.MainViewport, eyeViews, symetricalEyeFov, dt);
				recordingGameFrame = Program.FrameNumber;
				recordingRenderer = Program.GetRenderer();
				// UI has already been built. The renderer now sees both eyes
				// through the same visibility gate as ordinary secondary views.
				xrViewports.SetVisible(true);
			}
			catch (Exception error)
			{
				ClearEyeRecording();
				ReportStereoError(error);
			}
		}

		internal bool TryGetStereoEye(IViewport viewport, out int eye, out doubleQuat anchorRotation)
		{
			eye = recordingRenderer != null && Program.FrameNumber == recordingGameFrame ? xrViewports.IndexOf(viewport) : -1;
			anchorRotation = eyeAnchorRotation;
			return eye >= 0;
		}

		internal void RecordEyeOutput(IViewport viewport)
		{
			if (!TryGetStereoEye(viewport, out int eye, out _)) return;
			if (xrViewports.GetSizedColorImage(eye, eyeRenderTargetSizes[eye]) is { } color)
				recordedEyes[eye] = new RecordedEye(color, color.Image, color.Generation);
		}

		internal void RecordGameSubmission(global::Core.Renderer renderer, FrameResult result)
		{
			if (ReferenceEquals(recordingRenderer, renderer) && Program.FrameNumber == recordingGameFrame)
				gameFrameSubmitted = result == FrameResult.Success && !Program.RendererRebuildNeeded;
		}

		public void OnFrame(double time)
		{
			try
			{
				if (!stereoPreparationVisited && instance.Handle != 0)
				{
					// KSA may skip render preparation while loading or rebuilding.
					// Keep session events and the running XR frame loop moving.
					HandleAllPendingXREvents();
					if (hasSessionBegan) BeginStereoFrame();
				}

				FinishStereoFrame(submitEyes: true);
			}
			catch (Exception error)
			{
				ReportStereoError(error);
			}
			finally
			{
				stereoPreparationVisited = false;
				ResetRenderingStateTracking();
			}
		}

		internal void AbortStereoFrame()
		{
			try { FinishStereoFrame(submitEyes: false); }
			catch (Exception error) { ReportStereoError(error); }
			finally
			{
				stereoPreparationVisited = false;
				ResetRenderingStateTracking();
			}
		}

		private unsafe void FinishStereoFrame(bool submitEyes)
		{
			if (!frameInFlight) return;
			bool copied = false;
			try
			{
				if (submitEyes && gameFrameSubmitted && Program.FrameNumber == unchecked(recordingGameFrame + 1) && HaveCurrentEyeImages())
					copied = TransferRecordedEyes();
			}
			finally
			{
				if (copied) LogStereoStartup("released eye images, entering xrEndFrame");
				fixed (XrCompositionLayerProjectionView* layers = layerProjectionViews)
					EndAndSubmitFrame(copied ? layers : null, xrDisplayTime);
			}

			if (copied)
			{
				lastStereoError = null;
				if (!loggedFirstStereoFrame)
				{
					loggedFirstStereoFrame = true;
					Logger.message($"Submitted both XR eyes from KSA frame {recordingGameFrame}: {eyeRenderTargetSizes[0]} left, {eyeRenderTargetSizes[1]} right.");
				}
			}
		}

		private bool TransferRecordedEyes()
		{
#if DEBUG
			if (RenderEyeViewportsOnly)
			{
				if (!loggedNativeEyeCompletion)
				{
					DefaultCategory.Log.Info($"[KSA_XR] KSA frame {recordingGameFrame}: waiting for native eye rendering to complete.");
					recordingRenderer!.Graphics.WaitIdle();
					loggedNativeEyeCompletion = true;
					DefaultCategory.Log.Info($"[KSA_XR] Completed both KSA eye renders at {eyeRenderTargetSizes[0]} left and {eyeRenderTargetSizes[1]} right in render-only mode.");
				}
				return false;
			}
#endif
			try
			{
				LogStereoStartup("KSA submitted both eye draws, acquiring XR images");
				return CopyEyesToSwapchains();
			}
			catch (Exception error)
			{
				// A failed acquire/wait/copy can leave an image owned by this
				// session. Keep pumping empty frames until the user ends it.
				stereoTransferFailed = true;
				Logger.error($"XR stereo transfer stopped. End and restart the session to retry. {error}");
				return false;
			}
		}

		[System.Diagnostics.Conditional("DEBUG")]
		private void LogStereoStartup(string phase)
		{
			if (!loggedFirstStereoFrame)
				DefaultCategory.Log.Info($"[KSA_XR] KSA frame {recordingGameFrame}: {phase}.");
		}

		private bool HaveCurrentEyeImages()
		{
			for (int eye = 0; eye < recordedEyes.Length; ++eye)
			{
				if (recordedEyes[eye] is not { } output) return false;
				var current = xrViewports.GetSizedColorImage(eye, eyeRenderTargetSizes[eye]);
				if (!ReferenceEquals(current, output.Color) || output.Generation != output.Color.Generation ||
					output.Image.VkHandle == 0 || output.Image.VkHandle != output.Color.Image.VkHandle ||
					output.Color.GetState(0).Layout == VkImageLayout.Undefined)
					return false;
			}
			return recordedEyes[0]!.Value.Image.VkHandle != recordedEyes[1]!.Value.Image.VkHandle;
		}

		private void ReportStereoError(Exception error)
		{
			if (lastStereoError != error.Message)
				DefaultCategory.Log.Error($"[KSA_XR] XR frame: {error}");
			lastStereoError = error.Message;
		}

		private unsafe bool CopyEyesToSwapchains()
		{
			var device = vkDevice ?? throw new InvalidOperationException("XR copy device is unavailable.");
			var queue = vkQueue ?? throw new InvalidOperationException("XR copy queue is unavailable.");
			if (queue.VkHandle != recordingRenderer!.Graphics.VkHandle)
				throw new InvalidOperationException("KSA submitted the eye images on a different queue.");

			Span<VkImage> destinations = stackalloc VkImage[2];
			Span<bool> waited = stackalloc bool[2];
			waited.Clear();
			bool submitted = false;
			bool completed = false;

			try
			{
				var acquireInfo = new XrSwapchainImageAcquireInfo { type = XrStructureType.XR_TYPE_SWAPCHAIN_IMAGE_ACQUIRE_INFO };
				// The runtime eventually makes the acquired image available.
				// A timed-out image may not be released or used as a target.
				var waitInfo = new XrSwapchainImageWaitInfo { type = XrStructureType.XR_TYPE_SWAPCHAIN_IMAGE_WAIT_INFO, timeout = long.MaxValue };
				for (int eye = 0; eye < destinations.Length; ++eye)
				{
					uint index = 0;
					var acquired = CheckXRCall(xrAcquireSwapchainImage(eyeSwapchains[eye], &acquireInfo, &index), sessionLossAllowedResults);
					var ready = CheckXRCall(xrWaitSwapchainImage(eyeSwapchains[eye], &waitInfo), sessionLossAllowedResults);
					waited[eye] = true;
					if (acquired == XrResult.XR_SESSION_LOSS_PENDING || ready == XrResult.XR_SESSION_LOSS_PENDING) return false;
					destinations[eye] = new VkImage(eyeSwapchainImages[eye][checked((int)index)].image);
				}

				Span<VkFence> fences = stackalloc VkFence[1] { copyFence };
				device.ResetFences(fences);
				copyCommandBuffer.Reset(VkCommandBufferResetFlags.None);
				copyCommandBuffer.Begin(new VkCommandBufferBeginInfo { Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit });
				for (int eye = 0; eye < destinations.Length; ++eye)
					RecordEyeBlit(recordedEyes[eye]!.Value.Color, destinations[eye], eyeSourceRectangles[eye], eyeRenderTargetSizes[eye]);
				copyCommandBuffer.End();

				VkCommandBuffer command = copyCommandBuffer.Handle;
				var submit = new VkSubmitInfo { CommandBuffers = &command, CommandBufferCount = 1 };
				queue.Submit(new Span<VkSubmitInfo>(&submit, 1), copyFence);
				submitted = true;
				var copyResult = device.WaitForFences(fences, true, (nint)(-1));
				if (copyResult != VkResult.Success)
					throw new InvalidOperationException($"Waiting for the XR copy fence failed: {copyResult}.");
				completed = true;
				LogStereoStartup("eye copy fence signaled, releasing XR images");

				for (int eye = 0; eye < destinations.Length; ++eye)
					layerProjectionViews[eye] = new XrCompositionLayerProjectionView
					{
						type = XrStructureType.XR_TYPE_COMPOSITION_LAYER_PROJECTION_VIEW,
						pose = eyeViews[eye].pose,
						fov = submittedEyeFov[eye],
						subImage = new XrSwapchainSubImage
						{
							swapchain = eyeSwapchains[eye],
							imageRect = new XrRect2Di
							{
								extent = new XrExtent2Di { width = eyeRenderTargetSizes[eye].X, height = eyeRenderTargetSizes[eye].Y }
							}
						}
					};
				return true;
			}
			finally
			{
				if (!submitted || completed)
				{
					// Release all successfully waited images even if the other eye failed.
					var releaseInfo = new XrSwapchainImageReleaseInfo { type = XrStructureType.XR_TYPE_SWAPCHAIN_IMAGE_RELEASE_INFO };
					var releaseResult = XrResult.XR_SUCCESS;
					for (int eye = 0; eye < waited.Length; ++eye)
					{
						if (!waited[eye]) continue;
						var result = xrReleaseSwapchainImage(eyeSwapchains[eye], &releaseInfo);
						if (result != XrResult.XR_SUCCESS && result != XrResult.XR_SESSION_LOSS_PENDING) releaseResult = result;
					}
					CheckXRCall(releaseResult);
				}
			}
		}

		private unsafe void RecordEyeBlit(RenderImage source, VkImage destination, (int2 Min, int2 Max) rect, int2 size)
		{
			var state = source.GetState(0);
			var color = ImageBarrierInfo.Presets.ColorAttachmentReadWrite;
			var transferSrc = ImageBarrierInfo.Presets.TransferSrc;
			var transferDst = ImageBarrierInfo.Presets.TransferDst;
			// Same queue as KSA. Include earlier shader/attachment accesses, then
			// restore the exact layout the game's RenderImage tracker expects.
			var sourceReady = new ImageBarrierInfo(state.Layout, VkAccessFlags2.MemoryReadBit | VkAccessFlags2.MemoryWriteBit, VkPipelineStageFlags2.AllCommandsBit);
			Span<VkImageMemoryBarrier2> barriers = stackalloc VkImageMemoryBarrier2[2];
			barriers[0] = MakeCopyBarrier(source.Image, sourceReady, transferSrc);
			barriers[1] = MakeCopyBarrier(destination, color, transferDst);
			CommandBufferEx.PipelineBarrier2(copyCommandBuffer, default, default, barriers);

			var blit = new VkImageBlit();
			blit.SrcSubresource.AspectMask = VkImageAspectFlags.ColorBit;
			blit.SrcSubresource.LayerCount = 1;
			blit.DstSubresource.AspectMask = VkImageAspectFlags.ColorBit;
			blit.DstSubresource.LayerCount = 1;
			blit.SrcOffsets[0].X = rect.Min.X;
			blit.SrcOffsets[0].Y = rect.Min.Y;
			blit.SrcOffsets[1].X = rect.Max.X;
			blit.SrcOffsets[1].Y = rect.Max.Y;
			blit.SrcOffsets[1].Z = 1;
			blit.DstOffsets[1].X = size.X;
			blit.DstOffsets[1].Y = size.Y;
			blit.DstOffsets[1].Z = 1;
			copyCommandBuffer.BlitImage(source.Image, transferSrc.Layout, destination, transferDst.Layout,
				new ReadOnlySpan<VkImageBlit>(&blit, 1), eyeBlitFilter);

			barriers[0] = MakeCopyBarrier(source.Image, transferSrc, state);
			barriers[1] = MakeCopyBarrier(destination, transferDst, color);
			CommandBufferEx.PipelineBarrier2(copyCommandBuffer, default, default, barriers);
		}

		private static VkImageMemoryBarrier2 MakeCopyBarrier(VkImage image, ImageBarrierInfo before, ImageBarrierInfo after) => new()
		{
			SrcStageMask = before.StageMask,
			SrcAccessMask = before.AccessMask,
			DstStageMask = after.StageMask,
			DstAccessMask = after.AccessMask,
			OldLayout = before.Layout,
			NewLayout = after.Layout,
			SrcQueueFamilyIndex = -1,
			DstQueueFamilyIndex = -1,
			Image = image,
			SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, LevelCount = 1, LayerCount = 1 }
		};
	}
}
