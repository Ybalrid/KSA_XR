using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Evergine.Bindings.OpenXR;
using KSA.Rendering;
using KSA.XR.Editor;
using KSA.XR.RenderPasses;
using KSA.XR.Runtime;
using RenderCore;
using VkImageUsageFlags = Brutal.VulkanApi.VkImageUsageFlags;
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
		private bool recordingEditor;
		private doubleQuat eyeAnchorRotation;
		private bool stereoPreparationVisited;
		private bool gameFrameSubmitted;
		private bool frameInFlight;
		private bool stereoTransferFailed;
		private bool loggedFirstStereoFrame;
		private string? lastStereoError;
		private VkFormat eyeSourceFormat;
		private VkFilter eyeBlitFilter;
		private RenderImage? eyeCompositeTransferImage;

		private static readonly HashSet<XrResult> sessionLossAllowedResults = new() { XrResult.XR_SESSION_LOSS_PENDING };

		internal IGameViewport? GetEyeViewport(int eye) => xrViewports.GetViewport(eye);
		internal ExhaustPass EngineExhaust { get; } = new();
		internal OceanPass Ocean { get; } = new();
		internal RingPass Rings { get; } = new();
		internal VolumetricTrailPass VolumetricTrails { get; } = new();
		internal BloomPass SceneBloom { get; } = new();
		internal ParticlePass Particles { get; } = new();
		internal SunShadowPass SunShadows { get; } = new();
		internal OpaquePrepass ScenePrepass { get; } = new();
		internal EditorPanes? EditorPanes { get; set; }
		internal EditorInteraction EditorInput { get; } = new();

		private VkFormat ConfigureEyeTransfer(global::Core.Renderer renderer)
		{
			VkFormatFeatureFlags Features(VkFormat format) => renderer.PhysicalDevice.GetFormatProperties(format).OptimalTilingFeatures;

			var format = VkFormat.Undefined;
			var source = xrViewports.GetColorImage(0, useComposite: true);
			// The inspected KSA composite writes SDR display values into this float format.
			if (source is { Format: VkFormat.B10G11R11UfloatPack32 } &&
				xrViewports.GetColorImage(1, useComposite: true)?.Format == source.Format &&
				(Features(source.Format) & VkFormatFeatureFlags.BlitSrcBit) != 0)
			{
				const VkFormatFeatureFlags swapchainFeatures = VkFormatFeatureFlags.TransferDstBit | VkFormatFeatureFlags.ColorAttachmentBit;
				// Single-sample RenderImage also adds sampled and color attachment usage.
				const VkFormatFeatureFlags transferFeatures = VkFormatFeatureFlags.BlitDstBit | VkFormatFeatureFlags.TransferSrcBit | VkFormatFeatureFlags.TransferDstBit |
					VkFormatFeatureFlags.SampledImageBit | VkFormatFeatureFlags.ColorAttachmentBit;
				foreach (var candidate in compatibleSwapchainVulkanFormat)
				{
					var transferFormat = candidate switch
					{
						VkFormat.R8G8B8A8SRGB => VkFormat.R8G8B8A8UNorm,
						VkFormat.B8G8R8A8SRGB => VkFormat.B8G8R8A8UNorm,
						_ => VkFormat.Undefined
					};
					if (transferFormat == VkFormat.Undefined ||
						(Features(candidate) & swapchainFeatures) != swapchainFeatures ||
						(Features(transferFormat) & transferFeatures) != transferFeatures)
						continue;

					eyeCompositeTransferImage = new RenderImage(new RenderImageCreateInfo
					{
						Name = "XR composite transfer",
						Allocator = renderer.Allocator,
						Device = renderer.Device,
						Width = Math.Max(eyeRenderTargetSizes[0].X, eyeRenderTargetSizes[1].X),
						Height = Math.Max(eyeRenderTargetSizes[0].Y, eyeRenderTargetSizes[1].Y),
						Format = transferFormat,
						Usage = VkImageUsageFlags.TransferSrcBit | VkImageUsageFlags.TransferDstBit
					});
					format = candidate;
					break;
				}
			}

			if (format == VkFormat.Undefined)
			{
				source = xrViewports.GetColorImage(0, useComposite: false);
				if (source == null || xrViewports.GetColorImage(1, useComposite: false)?.Format != source.Format ||
					(Features(source.Format) & VkFormatFeatureFlags.BlitSrcBit) == 0)
					throw new InvalidOperationException("The secondary viewports need matching resolved color formats that support blitting.");

				// Respect the runtime's preference order for the resolved scene color path.
				const VkFormatFeatureFlags destinationFeatures = VkFormatFeatureFlags.BlitDstBit | VkFormatFeatureFlags.ColorAttachmentBit;
				format = compatibleSwapchainVulkanFormat.FirstOrDefault(candidate =>
					(candidate == source.Format || IsEyeSwapchainColorFormat(candidate)) &&
					(Features(candidate) & destinationFeatures) == destinationFeatures);
				if (format == VkFormat.Undefined)
					throw new InvalidOperationException("OpenXR did not offer a compatible color blit format.");

				Logger.message($"XR using OffscreenTarget.ColorImage ({source.Format} → {format}); no compatible final composite transfer.");
			}
			else
			{
				Logger.message($"XR using MainTarget.ColorImage with KSA's final composite ({source!.Format} → {eyeCompositeTransferImage!.Format} → {format}).");
			}

			eyeSourceFormat = source!.Format;
			eyeBlitFilter = (Features(eyeSourceFormat) & VkFormatFeatureFlags.SampledImageFilterLinearBit) != 0 ? VkFilter.Linear : VkFilter.Nearest;
			return format;
		}

		private static bool IsEyeSwapchainColorFormat(VkFormat format) => format is
			VkFormat.R8G8B8A8SRGB or VkFormat.B8G8R8A8SRGB or
			VkFormat.R8G8B8A8UNorm or VkFormat.B8G8R8A8UNorm or
			VkFormat.A2R10G10B10UNormPack32 or VkFormat.A2B10G10R10UNormPack32 or
			VkFormat.R16G16B16A16SFloat;

		private RenderImage? GetEyeCopySource(int eye) =>
			xrViewports.GetColorImage(eye, eyeCompositeTransferImage != null, eyeRenderTargetSizes[eye]);

		private void ClearEyeTransferImage()
		{
			eyeCompositeTransferImage?.Dispose();
			eyeCompositeTransferImage = null;
		}

		private void ResetRenderingStateTracking()
		{
			frameInFlight = false;
			ClearEyeRecording();
		}

		private void ClearEyeRecording()
		{
			xrViewports.SetVisible(false);
			recordingRenderer = null;
			recordingEditor = false;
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
			ClearInputSamples();
			if (instance.Handle == 0) return;

			try
			{
				HandleAllPendingXREvents();
				bool editor = Program.EditorFlag;
				if (!hasSessionBegan || !BeginStereoFrame() || stereoTransferFailed ||
					Program.RendererRebuildNeeded || (editor && (!VehicleEditorPassPatches.Installed || Program.Editor == null))) return;

				for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
				{
					// The normal viewport update applies resize requests before this
					// hook. Wait for both full-sized targets before showing either eye.
					var color = GetEyeCopySource(eye);
					if (color == null) return;
					if (color.Format != eyeSourceFormat)
						throw new InvalidOperationException($"XR eye source format changed from {eyeSourceFormat} to {color.Format}.");
					var viewport = xrViewports.GetViewport(eye);
					if (editor && !VehicleEditorPassPatches.HasEyeAttachments(viewport)) return;
					if (!editor && viewport != null &&
						(viewport.OptionFlags & ViewportOptionFlags.RenderGizmos) != 0 &&
						!GizmoPassResizePatch.Covers(color.Width, color.Height))
						throw new InvalidOperationException($"XR {(EyeIndex)eye} needs shared gizmo attachments at least {color.Width}x{color.Height}.");
				}

				if (!LocateViewsAndActionSpaces(xrDisplayTime)) return;
				for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
					eyeSourceRectangles[eye] = XrFovMapping.SourceRectangle(symetricalEyeFov[eye], submittedEyeFov[eye], eyeRenderTargetSizes[eye]);

				eyeAnchorRotation = xrViewports.PrepareCameras(Program.MainViewport, eyeViews, symetricalEyeFov, dt);
				recordingGameFrame = Program.FrameNumber;
				recordingEditor = editor;
				recordingRenderer = Program.GetRenderer();
				if (OpaquePrepassPatches.Installed)
					ScenePrepass.Prepare(recordingRenderer, xrViewports.GetViewport(0), xrViewports.GetViewport(1));
				if (editor && EditorPanePatches.Installed)
					(EditorPanes ??= new()).Prepare(recordingRenderer, xrViewports.GetViewport(0), xrViewports.GetViewport(1));
				// UI has already been built. The renderer now sees both eyes
				// through the same visibility gate as ordinary secondary views.
				xrViewports.SetVisible(true);
			}
			catch (Exception error)
			{
				ClearInputSamples();
				ClearEyeRecording();
				ReportStereoError(error);
			}
		}

		internal int GetRecordingEyeIndex(IViewport viewport) =>
			recordingRenderer != null && Program.FrameNumber == recordingGameFrame && Program.EditorFlag == recordingEditor
				? xrViewports.IndexOf(viewport) : -1;

		internal bool TryGetStereoEye(IViewport viewport, out int eye, out doubleQuat anchorRotation, bool includeEditor = false)
		{
			// The flight pass hooks depend on preparation that RenderEditor does not run.
			eye = recordingEditor && !includeEditor ? -1 : GetRecordingEyeIndex(viewport);
			anchorRotation = eyeAnchorRotation;
			return eye >= 0;
		}

		internal void RecordEyeOutput(IViewport viewport)
		{
			int eye = GetRecordingEyeIndex(viewport);
			if (eye < 0) return;
			if (GetEyeCopySource(eye) is { } color)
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
					ClearInputSamples();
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
			ClearInputSamples();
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
				RenderProfileCapture.RecordProjection();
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
				Logger.message($"KSA frame {recordingGameFrame}: {phase}.");
		}

		private bool HaveCurrentEyeImages()
		{
			for (int eye = 0; eye < recordedEyes.Length; ++eye)
			{
				if (recordedEyes[eye] is not { } output) return false;
				var current = GetEyeCopySource(eye);
				if (!ReferenceEquals(current, output.Color) || output.Generation != output.Color.Generation ||
					output.Image.VkHandle == 0 || output.Image.VkHandle != output.Color.Image.VkHandle ||
					output.Color.Format != eyeSourceFormat || output.Color.GetState(0).Layout == VkImageLayout.Undefined)
					return false;
			}
			return recordedEyes[0]!.Value.Image.VkHandle != recordedEyes[1]!.Value.Image.VkHandle;
		}

		private void ReportStereoError(Exception error)
		{
			if (lastStereoError != error.Message)
				Logger.error($"XR frame: {error}");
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
					RecordEyeTransfer(recordedEyes[eye]!.Value.Color, destinations[eye], eyeSourceRectangles[eye], eyeRenderTargetSizes[eye]);
				copyCommandBuffer.End();

				VkCommandBuffer command = copyCommandBuffer.Handle;
				var submit = new VkSubmitInfo { CommandBuffers = &command, CommandBufferCount = 1 };
				queue.Submit(new Span<VkSubmitInfo>(&submit, 1), copyFence);
				submitted = true;
				long fenceWaitStart = RenderProfileCapture.Timestamp();
				var copyResult = device.WaitForFences(fences, true, (nint)(-1));
				RenderProfileCapture.RecordCopyFenceWait(fenceWaitStart);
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

		private unsafe void RecordEyeTransfer(RenderImage source, VkImage destination, (int2 Min, int2 Max) rect, int2 size)
		{
			var state = source.GetState(0);
			var color = ImageBarrierInfo.Presets.ColorAttachmentReadWrite;
			var transferSrc = ImageBarrierInfo.Presets.TransferSrc;
			var transferDst = ImageBarrierInfo.Presets.TransferDst;
			// Same queue as KSA. Include earlier shader/attachment accesses, then
			// restore the exact layout the game's RenderImage tracker expects.
			var sourceReady = new ImageBarrierInfo(state.Layout, VkAccessFlags2.MemoryReadBit | VkAccessFlags2.MemoryWriteBit, VkPipelineStageFlags2.AllCommandsBit);
			Span<VkImageMemoryBarrier2> barriers = stackalloc VkImageMemoryBarrier2[2];
			var transferImage = eyeCompositeTransferImage;
			var blitDestination = transferImage?.Image ?? destination;
			barriers[0] = MakeCopyBarrier(source.Image, sourceReady, transferSrc);
			barriers[1] = MakeCopyBarrier(blitDestination, transferImage?.GetState(0) ?? color, transferDst);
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
			copyCommandBuffer.BlitImage(source.Image, transferSrc.Layout, blitDestination, transferDst.Layout,
				new ReadOnlySpan<VkImageBlit>(&blit, 1), eyeBlitFilter);

			if (transferImage != null)
			{
				barriers[0] = MakeCopyBarrier(transferImage.Image, transferDst, transferSrc);
				barriers[1] = MakeCopyBarrier(destination, color, transferDst);
				CommandBufferEx.PipelineBarrier2(copyCommandBuffer, default, default, barriers);

				// Blit through matching UNORM channels and copy their bits into sRGB.
				// The composite shader has already applied the display curve.
				var copy = new VkImageCopy
				{
					SrcSubresource = blit.DstSubresource,
					DstSubresource = blit.DstSubresource,
					Extent = new VkExtent3D(size.X, size.Y, 1)
				};
				copyCommandBuffer.CopyImage(transferImage.Image, transferSrc.Layout, destination, transferDst.Layout,
					new ReadOnlySpan<VkImageCopy>(&copy, 1));
				transferImage.OverwriteState(transferSrc, 0);
			}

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
