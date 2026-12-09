using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using KSA.Rendering;
using KSA.Rendering.Raytracing;

namespace KSA.XR.RenderPasses
{
	internal sealed class IvaRaytracedParts : IDisposable
	{
		private sealed class RasterCommands(int frames) : IDisposable
		{
			private readonly DeviceVector?[] masks = new DeviceVector?[frames];
			private readonly List<int> replaced = [];
			private VkDrawIndexedIndirectCommand[] scratch = [];
			private int expectedCount;

			internal bool HasReplacements => replaced.Count != 0;

			internal void Reset(int initialDrawCount)
			{
				expectedCount = initialDrawCount;
				replaced.Clear();
			}

			internal void Add(bool raytraced)
			{
				if (raytraced) replaced.Add(expectedCount);
				++expectedCount;
			}

			internal bool Upload(DeviceVector? original, int frameIndex)
			{
				if (!HasReplacements) return true;
				if (original == null || original.ElementCount != expectedCount ||
					original.ElementSizeInBytes != ByteSize.Of<VkDrawIndexedIndirectCommand>()) return false;

				if (scratch.Length < expectedCount) Array.Resize(ref scratch, expectedCount);
				var commands = scratch.AsSpan(0, expectedCount);
				var bytes = MemoryMarshal.AsBytes(commands);
				if (!Program.DeviceHostSharedMemory.Read(original.MemoryPair, ByteSize.Zero, bytes)) return false;

				// The native material table is indexed by gl_DrawID. Keep the
				// order and count, suppressing only draws replaced by IVA shading.
				foreach (int index in replaced) commands[index].InstanceCount = 0;
				var mask = masks[frameIndex] ??= new DeviceVector(original.ElementSizeInBytes, expectedCount);
				mask.Clear();
				mask.Add(bytes);
				return true;
			}

			internal void Draw(DeviceVector[] original, int frameIndex, Action record)
			{
				var saved = original[frameIndex];
				original[frameIndex] = masks[frameIndex]!;
				try { record(); }
				finally { original[frameIndex] = saved; }
			}

			public void Dispose()
			{
				foreach (var mask in masks) mask?.Dispose();
			}
		}

		private readonly RaytracingRenderer source;
		private readonly PartModelRaytracingData opaque;
		private readonly PartModelRaytracingGlassData? glass;
		private readonly RasterCommands rasterOpaque, rasterGlass;
		private bool uploaded;
		private bool descriptorsReady;
		private int frameIndex;
		private ulong frame;

		internal IvaRaytracedParts(RaytracingRenderer source, int frames)
		{
			this.source = source;
			rasterOpaque = new(frames);
			rasterGlass = new(frames);
			opaque = new(source);
			try
			{
				if (PartModelGlass.InstancesRayTrace.Count > 0) glass = new(source);
			}
			catch
			{
				opaque.Dispose();
				throw;
			}
		}

		internal bool ModelTablesMatch => opaque.InstanceList.Length == PartModel.InstancesRayTrace.Count &&
			(glass?.InstanceList.Length ?? 0) == PartModelGlass.InstancesRayTrace.Count;

		internal bool Ready(int index) => descriptorsReady && IsCurrent(index);

		private bool IsCurrent(int index) => frame == Program.FrameNumber && frameIndex == index;

		internal void Collect(IViewport viewport, int index)
		{
			uploaded = false;
			descriptorsReady = false;
			frame = Program.FrameNumber;
			frameIndex = index;
			opaque.ClearFrameData(index);
			glass?.ClearFrameData(index);
			rasterOpaque.Reset(PartModel.Shared.ViewportData.TryGet(viewport)?.DrawCommandVectors[index].ElementCount ?? 0);
			rasterGlass.Reset(PartModelGlass.Shared.ViewportData.TryGet(viewport)?.DrawCommandVectors[index].ElementCount ?? 0);

			// Visit the same models in the same order as PartModelRenderer.UpdateRenderData.
			// Their ordinary per-view transforms are already relative to this eye.
			foreach (var model in PartModel.Instances)
			{
				if (!model.ViewportDataLookup.TryGetValue(viewport.Id, out var data) || data.InstanceList.Count == 0) continue;
				int rayIndex = model.Template.RayTracing == PartModelModule.RaytracingMode.Enabled
					? PartModel.InstancesRayTrace.IndexOf(model) : -1;
				rasterOpaque.Add(rayIndex >= 0);
				if (rayIndex < 0) continue;
				var instances = opaque.InstanceList[rayIndex];
				instances.Clear();
				foreach (var sourceInstance in data.InstanceList)
				{
					var instance = sourceInstance;
					// The ray fragment shader writes selected parts into a
					// desktop-sized mask. The XR passes leave that mask alone.
					instance.StateBitFlag &= ~(1 << 3);
					instances.Add(instance);
				}
				opaque.WriteInstancesToGpu(model, rayIndex, index);
			}

			foreach (var model in PartModelGlass.Instances)
			{
				if (!model.ViewportDataLookup.TryGetValue(viewport.Id, out var data) || data.InstanceList.Count == 0) continue;
				int rayIndex = glass != null && model.Template.RayTracing ? PartModelGlass.InstancesRayTrace.IndexOf(model) : -1;
				rasterGlass.Add(rayIndex >= 0);
				if (rayIndex < 0) continue;
				var instances = glass!.InstanceList[rayIndex];
				instances.Clear();
				instances.AddRange(data.InstanceList);
				glass.WriteInstancesToGpu(model, rayIndex, index);
			}
		}

		internal void UploadRasterMasks(IViewport viewport, int index)
		{
			if (!IsCurrent(index)) return;
			uploaded = rasterOpaque.Upload(PartModel.Shared.ViewportData.TryGet(viewport)?.DrawCommandVectors[index], index) &&
				rasterGlass.Upload(PartModelGlass.Shared.ViewportData.TryGet(viewport)?.DrawCommandVectors[index], index);
			if (!uploaded) throw new InvalidOperationException("The secondary part draws changed order during IVA batch preparation.");
		}

		internal void UpdateDescriptorSets(int index)
		{
			if (!uploaded || !IsCurrent(index)) return;
			if (rasterOpaque.HasReplacements) opaque.UpdateDescriptorSets(index);
			if (rasterGlass.HasReplacements) glass!.UpdateDescriptorSets(index);
			descriptorsReady = true;
		}

		internal void DrawOpaquePrepass(CommandBuffer commandBuffer, IViewport viewport, int index)
		{
			if (!rasterOpaque.HasReplacements)
			{
				PartModelRenderer.PrePassData.WriteCommands(commandBuffer, viewport, index);
				return;
			}

			rasterOpaque.Draw(PartModel.Shared.ViewportData.Get(viewport).DrawCommandVectors, index,
				() => PartModelRenderer.PrePassData.WriteCommands(commandBuffer, viewport, index));
			var saved = source.PartRaytracingDataOpaque;
			try
			{
				source.PartRaytracingDataOpaque = opaque;
				source.RasterizerPrePassOpaque.RenderRasterizationPrePass(commandBuffer, viewport, index);
			}
			finally { source.PartRaytracingDataOpaque = saved; }
		}

		internal void DrawOpaque(CommandBuffer commandBuffer, IViewport viewport, int index, VkDescriptorSet lighting)
		{
			if (!rasterOpaque.HasReplacements)
			{
				PartModelRenderer.ColorData.WriteCommands(commandBuffer, viewport, index);
				return;
			}

			rasterOpaque.Draw(PartModel.Shared.ViewportData.Get(viewport).DrawCommandVectors, index,
				() => PartModelRenderer.ColorData.WriteCommands(commandBuffer, viewport, index));
			var raster = source.RasterizerOpaque;
			var saved = source.PartRaytracingDataOpaque;
			var savedSet = raster.RaytracedOutputDescriptorSet;
			try
			{
				// These are CPU handles used while recording. The native sets and
				// their GPU contents stay available to the desktop draw.
				source.PartRaytracingDataOpaque = opaque;
				raster.RaytracedOutputDescriptorSet = lighting;
				raster.RenderRasterization(commandBuffer, viewport, index);
			}
			finally
			{
				raster.RaytracedOutputDescriptorSet = savedSet;
				source.PartRaytracingDataOpaque = saved;
			}
		}

		internal void DrawGlassPrepass(CommandBuffer commandBuffer, IViewport viewport, int index)
		{
			if (!rasterGlass.HasReplacements || glass == null) return;
			var saved = source.PartRaytracingDataTranslucent;
			try
			{
				source.PartRaytracingDataTranslucent = glass;
				source.RasterizerPrePassTranslucent.RenderRasterizationPrePass(commandBuffer, viewport, index);
			}
			finally { source.PartRaytracingDataTranslucent = saved; }
		}

		internal bool DrawGlass(CommandBuffer commandBuffer, IViewport viewport, int index, VkDescriptorSet lighting)
		{
			if (!rasterGlass.HasReplacements || glass == null) return false;

			rasterGlass.Draw(PartModelGlass.Shared.ViewportData.Get(viewport).DrawCommandVectors, index,
				() => PartModelGlass.Shared.WriteCommandsColor(commandBuffer, viewport, index));
			var target = viewport.OffscreenTarget;
			// The separate ray-lit glass scope loads the attachments that the
			// raster glass scope just wrote, with the same layouts.
			commandBuffer.PipelineBarrier2(target.ColorAttachment!, ImageBarrierInfo.Presets.ColorAttachmentReadWrite, inForceBarrier: true);
			commandBuffer.PipelineBarrier2(target.DepthAttachment!, ImageBarrierInfo.Presets.DepthStencilAttachmentReadWrite, inForceBarrier: true);
			var raster = source.RasterizerTranslucent;
			var savedSet = raster.RaytracedOutputDescriptorSet;
			try
			{
				raster.RaytracedOutputDescriptorSet = lighting;
				glass.WriteCommandsColor(commandBuffer, viewport, index);
			}
			finally { raster.RaytracedOutputDescriptorSet = savedSet; }
			return true;
		}

		public void Dispose()
		{
			rasterGlass.Dispose();
			rasterOpaque.Dispose();
			glass?.Dispose();
			opaque.Dispose();
		}
	}
}
