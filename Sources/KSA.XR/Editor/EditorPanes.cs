using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Internal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using KSA.Rendering;
using KSA.XR.Ui;
using Renderer = Core.Renderer;

namespace KSA.XR.Editor
{
	internal sealed unsafe class EditorPanes : IDisposable
	{
		internal enum Kind { Catalog, Staging, Launch, Crew, Modal }
		internal readonly record struct Hit(Pane Pane, double Distance, float2? ImGuiPosition);
		private readonly record struct PointerDraw(EditorRay Ray, double? HitDistance);

		private const float HandleSize = 0.038f;
		private const float HandleOffset = 0.026f;
		private const float PointerRange = 7f;
		private const float BeamWidth = 0.003f;
		private const float ReticleSize = 0.01f;
		private static readonly float4x4 BeamPlane = float4x4.CreateRotationX(-MathF.PI / 2);
		private static readonly float4x4 BeamCrossPlane = BeamPlane * float4x4.CreateRotationZ(MathF.PI / 2);

		internal sealed class Pane(Kind kind, double3 center, float2 maximumSize, int2 pixels)
		{
			internal Kind Id { get; } = kind;
			internal double3 Center { get; set; } = center;
			internal ImGuiID WindowId { get; private set; }
			internal ImGuiID ViewportId { get; private set; }
			private ImGuiWindowPtr window;
			private int captureFrame;
			private ulong? paintedFrame;
			private ImGuiPane.Bounds windowBounds, renderBounds;
			private double metresPerPixel;
			private ImGuiPane? surface;
			private TexturedPane? quad;
			private bool failed;

			internal bool HasFreshImage =>
				paintedFrame is ulong frame && unchecked(Program.FrameNumber - frame) <= 1;

			internal void Capture(ImGuiWindowPtr root)
			{
				window = root;
				captureFrame = ImGui.GetFrameCount();
			}

			private bool IsCaptured => captureFrame == ImGui.GetFrameCount() && window.Ptr != null && window.Active && !window.Hidden;

			internal void Prepare(Renderer renderer, RenderTarget target)
			{
				if (failed || quad != null || !IsCaptured) return;
				try
				{
					surface ??= new ImGuiPane(renderer, pixels);
					quad = new TexturedPane(renderer, target, surface.Color);
				}
				catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
				{
					failed = true;
					Logger.error($"XR editor {Id} pane setup failed. {error}");
				}
			}

			internal void Record(CommandBuffer commandBuffer)
			{
				paintedFrame = null;
				if (quad == null || !IsCaptured || !surface!.Record(commandBuffer, window, out windowBounds, out renderBounds)) return;
				// Keep the root at the same scale and position when a combo opens outside it.
				metresPerPixel = Math.Min(maximumSize.X / windowBounds.Size.X, maximumSize.Y / windowBounds.Size.Y);
				WindowId = window.ID;
				ViewportId = window.ViewportId;
				paintedFrame = Program.FrameNumber;
			}

			internal Hit? Intersect(EditorRay ray, bool includeHandles)
			{
				var direction = ray.Direction;
				if (direction.Z >= -1e-6) return null;
				double distance = (Center.Z - ray.Origin.Z) / direction.Z;
				if (!(distance > 0 && distance <= PointerRange)) return null;
				var point = ray.At(distance);
				if (includeHandles && (IsOnHandle(point, -1) || IsOnHandle(point, 1))) return new(this, distance, null);

				var delta = point - Center;
				var position = windowBounds.Center + new float2((float)(delta.X / metresPerPixel), (float)(-delta.Y / metresPerPixel));
				var local = position - renderBounds.Origin;
				return local.X >= 0 && local.X <= renderBounds.Size.X && local.Y >= 0 && local.Y <= renderBounds.Size.Y
					? new(this, distance, position) : null;
			}

			private double3 Handle(int side) => Center + new double3(
				side * (windowBounds.Size.X * metresPerPixel * 0.5 + HandleOffset),
				windowBounds.Size.Y * metresPerPixel * 0.5 + HandleOffset, 0);

			private bool IsOnHandle(double3 point, int side)
			{
				var offset = point - Handle(side);
				return Math.Abs(offset.X) <= HandleSize * 0.5 && Math.Abs(offset.Y) <= HandleSize * 0.5;
			}

			internal PaneMouseTarget? GetMouseTarget(float2 position)
			{
				var viewport = ImGui.FindViewportByID(ViewportId);
				if (viewport.Ptr == null) return null;
				var context = ImGui.GetCurrentContext();
				var desktopViewport = context.MouseViewport;
				context.MouseViewport = new ImGuiViewportPPtr((ImGuiViewportP*)viewport.Ptr);
				try
				{
					ImGui.Internal.FindHoveredWindowEx(position, true, out var hovered, out _);
					// Only the replayed windows can receive the projected click.
					return hovered.Ptr != null && hovered.ViewportId == ViewportId && surface!.OwnsDrawList(hovered)
						? new(position, ViewportId) : null;
				}
				finally { context.MouseViewport = desktopViewport; }
			}

			internal void Draw(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, double3 eye, doubleQuat anchor, TexturedPane? marker)
			{
				if (paintedFrame != Program.FrameNumber) return;
				var offset = renderBounds.Center - windowBounds.Center;
				var imageCenter = Center + new double3(offset.X * metresPerPixel, -offset.Y * metresPerPixel, 0);
				var model = float4x4.CreateScale((float)(renderBounds.Size.X * metresPerPixel), (float)(renderBounds.Size.Y * metresPerPixel), 1) *
					ToEye(imageCenter, doubleQuat.Identity, eye, anchor);
				quad!.Draw(commandBuffer, viewport, frameIndex, model);
				if (marker == null || Id == Kind.Modal) return;
				DrawMarker(marker, commandBuffer, viewport, frameIndex, Handle(-1), eye, anchor, HandleSize);
				DrawMarker(marker, commandBuffer, viewport, frameIndex, Handle(1), eye, anchor, HandleSize);
			}

			internal void DisposeQuad()
			{
				quad?.Dispose();
				quad = null;
				paintedFrame = null;
			}

			internal void Dispose()
			{
				DisposeQuad();
				surface?.Dispose();
			}
		}

		// Physical positions are relative to the editor's untracked XR anchor.
		private readonly Pane[] panes =
		[
			new(Kind.Catalog, new(-0.74, 0.08, -1.32), new(0.65f, 0.95f), new(768, 1536)),
			new(Kind.Staging, new(0.78, 0.20, -1.34), new(0.76f, 0.67f), new(896, 1152)),
			new(Kind.Launch, new(0.74, -0.34, -1.34), new(0.76f, 0.32f), new(1024, 640)),
			new(Kind.Crew, new(0, 0.62, -1.65), new(1.05f, 0.75f), new(1280, 1024)),
			new(Kind.Modal, new(0, 0, -0.85), new(0.90f, 0.55f), new(1024, 768))
		];
		private readonly PointerDraw?[] pointers = new PointerDraw?[2];
		private ulong? recordedFrame;
		private TexturedPane? pointerQuad;
		private bool pointerFailed;
		private RenderTarget? pipelineTarget;
		private (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) pipelineFormat;

		internal void Capture(Kind kind, ImGuiWindowPtr window)
		{
			if (window.Ptr != null) panes[(int)kind].Capture(window.RootWindow);
		}

		internal void Prepare(Renderer renderer, IGameViewport? left, IGameViewport? right)
		{
			if (left?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } target ||
				right?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } otherTarget ||
				Format(otherTarget) != Format(target)) return;
			var format = Format(target);
			if (!ReferenceEquals(target, pipelineTarget) || format != pipelineFormat)
			{
				if (pipelineTarget != null)
				{
					renderer.Device.WaitIdle();
					foreach (var pane in panes) pane.DisposeQuad();
					pointerQuad?.Dispose();
					pointerQuad = null;
				}
				pipelineTarget = target;
				pipelineFormat = format;
			}

			if (!pointerFailed && pointerQuad == null)
			{
				try
				{
					var white = TextureReference.EmptyWhite;
					if (white == null || white.ImageView.VkHandle == 0)
						throw new InvalidOperationException("KSA's white texture is unavailable.");
					pointerQuad = new TexturedPane(renderer, target, white);
				}
				catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
				{
					pointerFailed = true;
					Logger.error($"XR editor pointer setup failed. {error}");
				}
			}

			Capture(Kind.Modal, ImGui.Internal.GetTopMostPopupModal());
			foreach (var pane in panes) pane.Prepare(renderer, target);
		}

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport left, IViewport right)
		{
			recordedFrame = null;
			if (left.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } leftTarget ||
				right.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } rightTarget ||
				!ReferenceEquals(leftTarget, pipelineTarget) || Format(leftTarget) != pipelineFormat || Format(rightTarget) != pipelineFormat) return;
			foreach (var pane in panes) pane.Record(commandBuffer);
			for (int i = 0; i < pointers.Length; ++i)
			{
				var hand = (OpenXR.HandIndex)i;
				pointers[i] = EditorRay.ForHand(xr, hand) is { } ray
					? new(ray, xr.EditorInput.GetPartDistance(hand) ?? FindHit(ray)?.Distance) : null;
			}
			recordedFrame = Program.FrameNumber;
		}

		private static (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) Format(RenderTarget target) =>
			(target.ColorImage!.Format, target.DepthImage!.Format, target.Samples);

		internal bool IsInteractive(Pane pane) => IsInteractive(pane, ImGui.Internal.GetTopMostPopupModal());

		private static bool IsInteractive(Pane pane, ImGuiWindowPtr modal)
		{
			if (!Program.DrawUI || !pane.HasFreshImage) return false;
			return modal.Ptr == null ? pane.Id != Kind.Modal : pane.Id == Kind.Modal && modal.ID == pane.WindowId;
		}

		internal Hit? FindHit(EditorRay ray)
		{
			var modal = ImGui.Internal.GetTopMostPopupModal();
			Hit? nearest = null;
			foreach (var pane in panes)
			{
				if (IsInteractive(pane, modal) && pane.Intersect(ray, pane.Id != Kind.Modal) is { } hit &&
					(nearest == null || hit.Distance < nearest.Value.Distance)) nearest = hit;
			}
			return nearest;
		}

		internal float2? GetPointerHit(OpenXR xr, OpenXR.HandIndex hand) =>
			EditorRay.ForHand(xr, hand) is { } ray ? FindHit(ray)?.ImGuiPosition : null;

		internal void Draw(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (recordedFrame != Program.FrameNumber || viewport.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } target ||
				Format(target) != pipelineFormat ||
				!xr.TryGetStereoEye(viewport, out int eye, out var anchor, includeEditor: true)) return;
			var p = xr.EyeViews[eye].pose.position;
			var eyeOrigin = new double3(p.x, p.y, p.z);
			foreach (var pane in panes) pane.Draw(commandBuffer, viewport, frameIndex, eyeOrigin, anchor, pointerQuad);
			if (pointerQuad == null) return;

			foreach (var pointer in pointers)
			{
				if (pointer is not { } draw) continue;
				var (ray, hitDistance) = draw;
				float length = (float)(hitDistance ?? PointerRange);
				var scale = float4x4.CreateScale(BeamWidth, length, 1);
				var toEye = float4x4.CreateTranslation(0, 0, -length * 0.5f) * ToEye(ray.Origin, ray.Orientation, eyeOrigin, anchor);
				pointerQuad.Draw(commandBuffer, viewport, frameIndex, scale * BeamPlane * toEye);
				pointerQuad.Draw(commandBuffer, viewport, frameIndex, scale * BeamCrossPlane * toEye);
				if (hitDistance.HasValue)
					DrawMarker(pointerQuad, commandBuffer, viewport, frameIndex, ray.At(length - 0.002), eyeOrigin, anchor, ReticleSize);
			}
		}

		private static void DrawMarker(TexturedPane marker, CommandBuffer commandBuffer, IViewport viewport, int frameIndex,
			double3 position, double3 eye, doubleQuat anchor, float size)
		{
			var model = float4x4.CreateScale(size, size, 1) * ToEye(position, doubleQuat.Identity, eye, anchor);
			marker.Draw(commandBuffer, viewport, frameIndex, model);
		}

		private static float4x4 ToEye(double3 origin, doubleQuat orientation, double3 eye, doubleQuat anchor)
		{
			var position = anchor * (origin - eye);
			var rotation = anchor * orientation;
			return float4x4.CreateFromQuaternion(new floatQuat((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W)) *
				float4x4.CreateTranslation((float)position.X, (float)position.Y, (float)position.Z);
		}

		public void Dispose()
		{
			pointerQuad?.Dispose();
			foreach (var pane in panes) pane.Dispose();
		}
	}
}
