using System.Runtime.InteropServices;
using Brutal;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Internal;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using Renderer = Core.Renderer;

namespace KSA.XR.Ui
{
	/// <summary>Renders an ImGui window, its children and its open popups to a sampled image.</summary>
	internal sealed unsafe class ImGuiPane : IDisposable
	{
		internal readonly record struct Bounds(float2 Origin, float2 Size)
		{
			internal float2 Center => Origin + Size * 0.5f;

			internal Bounds Include(Bounds other)
			{
				var min = new float2(MathF.Min(Origin.X, other.Origin.X), MathF.Min(Origin.Y, other.Origin.Y));
				var max = new float2(MathF.Max(Origin.X + Size.X, other.Origin.X + other.Size.X),
					MathF.Max(Origin.Y + Size.Y, other.Origin.Y + other.Size.Y));
				return new(min, max - min);
			}
		}

		internal static class Native
		{
			private static readonly Type Backend = typeof(ImGuiBackendVulkanImpl);
			internal static readonly Func<ImGuiBackendVulkanImpl, VkFormat, VkSampleCountFlags, string, VkPipeline> CreatePipeline =
				AccessTools.DeclaredMethod(Backend, "CreatePipeline", [typeof(VkFormat), typeof(VkSampleCountFlags), typeof(string)])
					.CreateDelegate<Func<ImGuiBackendVulkanImpl, VkFormat, VkSampleCountFlags, string, VkPipeline>>();
			internal static readonly Action<ImGuiBackendVulkanImpl, ImDrawDataPtr, CommandBuffer, VkPipeline, VkSampleCountFlags> Render =
				AccessTools.DeclaredMethod(Backend, nameof(ImGuiBackendVulkanImpl.RenderDrawData),
					[typeof(ImDrawDataPtr), typeof(CommandBuffer), typeof(VkPipeline), typeof(VkSampleCountFlags)])
					.CreateDelegate<Action<ImGuiBackendVulkanImpl, ImDrawDataPtr, CommandBuffer, VkPipeline, VkSampleCountFlags>>();
			internal static readonly delegate* unmanaged[Cdecl]<ImGuiViewportPtr, void> DestroyWindow = BindDestroyWindow();
			internal static readonly ByteSize ViewportDataSize = (ByteSize)AccessTools.DeclaredMethod(typeof(ByteSize), nameof(ByteSize.Of),
				[], [AccessTools.Inner(Backend, "ViewportData")]).Invoke(null, null)!;

			private static delegate* unmanaged[Cdecl]<ImGuiViewportPtr, void> BindDestroyWindow()
			{
				// ImGui calls this native callback. A managed call terminates the process.
				var callback = AccessTools.DeclaredMethod(Backend, "DestroyWindow", [typeof(ImGuiViewportPtr)]);
				if (callback == null || !callback.IsDefined(typeof(UnmanagedCallersOnlyAttribute), inherit: false))
					throw new InvalidOperationException("Expected KSA's unmanaged ImGui renderer cleanup callback.");
				return (delegate* unmanaged[Cdecl]<ImGuiViewportPtr, void>)callback.MethodHandle.GetFunctionPointer();
			}
		}

		private readonly Renderer renderer;
		private readonly ImGuiBackendVulkanImpl backend;
		private readonly RenderTarget target;
		private readonly HashSet<nint> windowLists = [];
		private readonly HashSet<nint> recordedLists = [];
		private ImVector<ImDrawListPtr> selectedLists;
		private VkPipeline pipeline;
		private nint rendererData;

		internal RenderImage Color => target.ColorImage!;

		internal ImGuiPane(Renderer renderer, int2 size)
		{
			this.renderer = renderer;
			backend = ImGuiBackend.Vulkan ?? throw new InvalidOperationException("KSA's Vulkan ImGui backend is unavailable.");
			target = new RenderTarget(renderer, "XR ImGui pane", new VkExtent2D(size.X, size.Y), VkFormat.R8G8B8A8UNorm,
				VkFormat.Undefined, 1, VkSampleCountFlags._1Bit, true);
			try
			{
				pipeline = Native.CreatePipeline(backend, Color.Format, VkSampleCountFlags._1Bit, "XR ImGui pane");
				// Use the backend's native window buffer ring without creating an OS window.
				rendererData = (nint)Mem.AllocZeroed(Native.ViewportDataSize);
			}
			catch { Dispose(); throw; }
		}

		internal bool Record(CommandBuffer commandBuffer, ImGuiWindowPtr window, out Bounds windowBounds, out Bounds bounds)
		{
			windowBounds = bounds = default;
			recordedLists.Clear();
			if (window.Ptr == null) return false;
			var viewport = ImGui.FindViewportByID(window.ViewportId);
			if (viewport.Ptr == null) return false;
			var source = viewport.DrawData;
			if (source.Ptr == null || !source.Valid) return false;
			windowBounds = new(window.Pos, window.Size);
			if (windowBounds.Size.X <= 0 || windowBounds.Size.Y <= 0) return false;
			if (!CollectDrawData(source, window, windowBounds, target.Extent, out var panelData, out bounds)) return false;

			// KSA has already recorded the desktop UI and processed its texture updates.
			// Give this replay its own upload buffers and keep the original lists intact.
			var panelViewport = new ImGuiViewport { RendererUserData = rendererData };
			panelData.OwnerViewport = new ImGuiViewportPtr(&panelViewport);
			var background = new VkClearValue { Color = new() { Float32 = new float4(0.05f, 0.06f, 0.08f, 1f) } };
			target.BeginRendering(commandBuffer, background, default);
			try { Native.Render(backend, new ImDrawDataPtr(&panelData), commandBuffer, pipeline, VkSampleCountFlags._1Bit); }
			finally { target.EndRendering(commandBuffer, ImageBarrierInfo.Presets.SampledReadF, default); }
			return true;
		}

		internal bool OwnsDrawList(ImGuiWindowPtr window) => window.Ptr != null && recordedLists.Contains((nint)window.DrawList.Ptr);

		private bool CollectDrawData(ImDrawDataPtr source, ImGuiWindowPtr window, Bounds windowBounds, VkExtent2D extent,
			out ImDrawData data, out Bounds bounds)
		{
			data = default;
			bounds = windowBounds;
			windowLists.Clear();
			CollectWindowLists(window);
			foreach (var open in ImGui.GetCurrentContext().OpenPopupStack)
			{
				var popup = open.Window;
				if (popup.Ptr == null || popup.Hidden || popup.LastFrameActive != ImGui.GetFrameCount() ||
					popup.ViewportId != window.ViewportId || (popup.Flags & ImGuiWindowFlags.Modal) != 0 ||
					!IsOwnedPopup(window, popup)) continue;
				CollectWindowLists(popup);
				bounds = bounds.Include(new(popup.Pos, popup.Size));
			}

			selectedLists.Count = 0;
			foreach (var list in source.CmdLists)
			{
				if (!windowLists.Contains((nint)list.Ptr)) continue;
				// Native callbacks can depend on the desktop render pass and coordinates.
				foreach (var command in list.CmdBuffer)
					if (command.UserCallback != 0) return false;
				selectedLists.Add(list);
				data.TotalVtxCount += list.VtxBuffer.Count;
				data.TotalIdxCount += list.IdxBuffer.Count;
			}
			if (data.TotalVtxCount == 0) return false;
			foreach (var list in selectedLists) recordedLists.Add((nint)list.Ptr);

			data.Valid = true;
			data.CmdListsCount = selectedLists.Count;
			data.CmdLists = selectedLists;
			data.DisplayPos = bounds.Origin;
			data.DisplaySize = bounds.Size;
			data.FramebufferScale = new float2(extent.Width / bounds.Size.X, extent.Height / bounds.Size.Y);
			return true;
		}

		private static bool IsOwnedPopup(ImGuiWindowPtr root, ImGuiWindowPtr popup)
		{
			for (var parent = popup.ParentWindowInBeginStack; parent.Ptr != null; parent = parent.ParentWindowInBeginStack)
				if (parent.Ptr == root.Ptr) return true;
			return false;
		}

		private void CollectWindowLists(ImGuiWindowPtr window)
		{
			windowLists.Add((nint)window.DrawList.Ptr);
			foreach (var child in window.DC.ChildWindows) CollectWindowLists(child);
		}

		public void Dispose()
		{
			selectedLists.Clear();
			if (rendererData != 0)
			{
				var panelViewport = new ImGuiViewport { RendererUserData = rendererData };
				Native.DestroyWindow(new ImGuiViewportPtr(&panelViewport));
				rendererData = 0;
			}
			if (pipeline.VkHandle != 0)
			{
				renderer.Device.DestroyPipeline(pipeline, null);
				pipeline = default;
			}
			target.Dispose();
		}
	}
}
