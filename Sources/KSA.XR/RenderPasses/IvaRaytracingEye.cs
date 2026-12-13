using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.Raytracing;
using RenderCore;
using RenderCore.Pipelines;
using RenderCore.Systems;
using Renderer = Core.Renderer;
using Barriers = KSA.Rendering.ImageBarrierInfo.Presets;

namespace KSA.XR.RenderPasses
{
	internal sealed class IvaRaytracingEye : IDisposable
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<RaytracePipeline, RaytracePipeline.CreateInfo> CreateInfo =
				AccessTools.FieldRefAccess<RaytracePipeline, RaytracePipeline.CreateInfo>("_createInfo");
			internal static readonly AccessTools.FieldRef<RaytracingRenderer, ByteSize> VertexStride =
				AccessTools.FieldRefAccess<RaytracingRenderer, ByteSize>("VertexStride");
			internal static readonly AccessTools.FieldRef<RaytracingRenderer, SimpleComputePipeline> DirectBlur =
				AccessTools.FieldRefAccess<RaytracingRenderer, SimpleComputePipeline>("_directLightingBlurPipeline");
			internal static readonly AccessTools.FieldRef<RaytracingRenderer, SimpleComputePipeline[]> IndirectDenoisers =
				AccessTools.FieldRefAccess<RaytracingRenderer, SimpleComputePipeline[]>("_indirectLightingDenoisePipelines");
		}

		internal readonly record struct Downscales(float Direct, float Indirect, float OpaqueReflection, float GlassReflection)
		{
			internal static Downscales From(RaytracingRenderer source) => new(
				Math.Max(2, source.OpaqueDirectLightingImage.DownscaleFactor),
				Math.Max(2, source.OpaqueIndirectLightingImage.DownscaleFactor),
				Math.Max(2, source.OpaqueReflectionImage.DownscaleFactor),
				Math.Max(2, source.TranslucentReflectionImage.DownscaleFactor));
		}

		// Native raygen.rgen selects its output with these mode bits.
		private const uint DirectLight = 1, IndirectLight = 2, GlassReflection = 4, OpaqueReflection = 8;
		private static readonly ImageBarrierInfo RayColorRead = new(VkImageLayout.ShaderReadOnlyOptimal,
			VkAccessFlags2.ShaderReadBit, VkPipelineStageFlags2.RayTracingShaderBitKHR);
		private static readonly ImageBarrierInfo RayDepthRead = new(VkImageLayout.DepthStencilReadOnlyOptimal,
			VkAccessFlags2.ShaderReadBit, VkPipelineStageFlags2.RayTracingShaderBitKHR);

		internal IViewport Viewport { get; }
		internal PrePassData Opaque { get; }
		internal PrePassData Translucent { get; }
		internal VkDescriptorSet OpaqueSet { get; }
		internal VkDescriptorSet GlassSet { get; }
		internal VkBuffer InstanceBuffer { get; }
		internal TransientVkBuffer InstanceData { get; }
		internal IvaRaytracedParts Parts { get; }

		private readonly RenderTarget colorTarget;
		private readonly int2 size;
		private readonly FullScreenImage direct, indirect, opaqueReflection, glassReflection, blurScratch, denoiseScratch;
		private readonly DescriptorPoolEx descriptors;
		private readonly RaytracePipeline pipeline;
		private readonly SimpleComputePipeline blur;
		private readonly SimpleComputePipeline[] denoisers;
		private readonly VkDescriptorSet blurSet;
		private readonly VkDescriptorSet[] denoiseSets;
		private readonly ByteSize vertexStride;

		internal IvaRaytracingEye(Program program, Renderer renderer, RaytracingRenderer source, IViewport viewport,
			PrePassData opaque, TranslucentPrePassData translucentTemplate, Downscales scales, string name)
		{
			Viewport = viewport;
			Opaque = opaque;
			colorTarget = viewport.OffscreenTarget;
			size = viewport.Size;
			InstanceBuffer = source.RaytraceTlasSystem.GetInstanceBuffer();
			InstanceData = source.RaytraceTlasSystem.InstanceDataBuffer;
			vertexStride = NativeFields.VertexStride(source);
			blur = NativeFields.DirectBlur(source);
			denoisers = NativeFields.IndirectDenoisers(source);

			var device = renderer.Device;
			var info = NativeFields.CreateInfo(source.RaytracePipeline);
			try
			{
				string glassPrepass = name + " glass prepass";
				Translucent = EyePrepassTargets.Create(renderer, new TranslucentPrePassData(glassPrepass), translucentTemplate, size, glassPrepass);
				direct = CreateImage("direct light", source.OpaqueDirectLightingImage, scales.Direct);
				indirect = CreateImage("indirect light", source.OpaqueIndirectLightingImage, scales.Indirect);
				opaqueReflection = CreateImage("opaque reflections", source.OpaqueReflectionImage, scales.OpaqueReflection);
				glassReflection = CreateImage("glass reflections", source.TranslucentReflectionImage, scales.GlassReflection);
				blurScratch = CreateImage("direct light scratch", source.DirectLightingBlurScratchFrameBuffer, scales.Direct);
				denoiseScratch = CreateImage("indirect light scratch", source.InDirectLightingDenoiseScratchFrameBuffer, scales.Indirect);

				descriptors = device.CreateDescriptorPool(new DescriptorPoolEx.CreateInfo
				{
					MaxSets = 4 + denoisers.Length,
					PoolSizes = [
						PoolSize(VkDescriptorType.StorageImage, 5 + 2 * denoisers.Length),
						PoolSize(VkDescriptorType.StorageBuffer, 1 + info.VertexBuffers.Length + info.IndexBuffers.Length),
						PoolSize(VkDescriptorType.UniformBufferDynamic, 3),
						PoolSize(VkDescriptorType.CombinedImageSampler, 13 + 2 * denoisers.Length),
						PoolSize(VkDescriptorType.AccelerationStructureKHR, 1)]
				}, null);

				info.OpaqueDirectLightingImage = direct;
				info.OpaqueIndirectLightingImage = indirect;
				info.OpaqueReflectionImage = opaqueReflection;
				info.TranslucentReflectionImage = glassReflection;
				info.OpaqueNormalImage = opaque.NormalTextureForSampling;
				info.OpaqueRoughnessImage = opaque.RoughnessTextureForSampling;
				info.OpaqueDepthImage = opaque.DepthTextureForSampling;
				info.TranslucentNormalImage = Translucent.NormalTextureForSampling;
				info.TranslucentRoughnessImage = Translucent.RoughnessTextureForSampling;
				info.TranslucentDepthImage = Translucent.DepthTextureForSampling;
				pipeline = new(program, in info, descriptors);

				OpaqueSet = CreateSamplingSet(device, RaytracingRenderer.RaytraceRasterizer.RaytracedOutputDescriptorSetLayout,
					opaqueReflection, RaytracingRenderer.RaytraceRasterizer.SamplerRasterizer);
				GlassSet = CreateSamplingSet(device, RaytracingRenderer.RaytraceRasterizerTranslucent.RaytracedOutputDescriptorSetLayout,
					glassReflection, RaytracingRenderer.RaytraceRasterizerTranslucent.SamplerRasterizer);
				blurSet = device.AllocateDescriptorSet(descriptors, blur.DescriptorLayout
					?? throw new InvalidOperationException("KSA's IVA direct-light blur has no descriptor layout."));
				WriteImages(device, blurSet, [Sampled(0, blurScratch.ImageView, source.Sampler), Storage(2000, direct.ImageView)]);
				var blurUniform = new VkCopyDescriptorSet
				{
					SrcSet = blur.DescriptorSet, SrcBinding = 3000,
					DstSet = blurSet, DstBinding = 3000, DescriptorCount = 1
				};
				device.UpdateDescriptorSets(default(ReadOnlySpan<VkWriteDescriptorSet>), new ReadOnlySpan<VkCopyDescriptorSet>(in blurUniform));

				denoiseSets = new VkDescriptorSet[denoisers.Length];
				for (int i = 0; i < denoisers.Length; ++i)
				{
					var set = device.AllocateDescriptorSet(descriptors, denoisers[i].DescriptorLayout
						?? throw new InvalidOperationException("KSA's IVA denoiser has no descriptor layout."));
					WriteImages(device, set, [
						Storage(0, denoiseScratch.ImageView), Storage(1, indirect.ImageView),
						Sampled(3, opaque.NormalTextureForSampling.ImageView, source.Sampler),
						Sampled(4, opaque.DepthTextureForSampling.ImageView, source.Sampler, VkImageLayout.DepthStencilReadOnlyOptimal)]);
					denoiseSets[i] = set;
				}
				Parts = new IvaRaytracedParts(source, renderer.MaxFramesInFlight);
			}
			catch
			{
				Dispose();
				throw;
			}

			FullScreenImage CreateImage(string label, FullScreenImage template, float scale) =>
				new(device, program.RenderGlobals.Allocator, viewport, template.Texture.Format, name + " " + label, scale, template.Margin);
		}

		internal bool Matches(IViewport viewport, PrePassData opaque, TransientVkBuffer instanceData, VkBuffer instanceBuffer) =>
			ReferenceEquals(Viewport, viewport) && size == viewport.Size && ReferenceEquals(colorTarget, viewport.OffscreenTarget) &&
			ReferenceEquals(Opaque, opaque) && ReferenceEquals(InstanceData, instanceData) && InstanceBuffer.VkHandle == instanceBuffer.VkHandle;

		internal bool CanRecord(RenderTarget desktop, RenderingInfo opaqueTemplate, RenderingInfo translucentTemplate) =>
			size == Viewport.Size && ReferenceEquals(colorTarget, Viewport.OffscreenTarget) &&
			Viewport.RendersInterior() && Viewport.HasAny(ViewportOptionFlags.RenderPartModels) && Viewport.GetCamera().FramebufferSize == size &&
			MatchesAttachment(colorTarget.ColorAttachment, desktop.ColorAttachment) &&
			MatchesAttachment(colorTarget.DepthAttachment, desktop.DepthAttachment) &&
			Opaque.RenderingInfo.Equals(opaqueTemplate) && Translucent.RenderingInfo.Equals(translucentTemplate);

		private bool MatchesAttachment(RenderImage? eye, RenderImage? desktop) =>
			eye != null && desktop != null && eye.Format == desktop.Format && eye.Samples == desktop.Samples &&
			eye.Width == size.X && eye.Height == size.Y;

		internal static bool TryGetRayMatrices(Camera camera, double3 origin, out float4x4 view, out float4x4 projection)
		{
			bool viewValid = float4x4.Invert(camera.MVP.view, out view);
			bool projectionValid = float4x4.Invert(camera.MVP.projection, out projection);
			// Row vectors leave the eye's view in eye-relative ECL. The shared
			// scene's instances and light positions use the desktop ECL origin.
			view *= float4x4.CreateTranslation(float3.Pack(camera.PositionEcl - origin, Pack.Float.Truncate));
			return viewValid && projectionValid;
		}

		internal void Record(CommandBuffer commandBuffer, in RaytracePipeline.UniformData view, RaytracePipeline.LightData[] lights, uint lightCount)
		{
			lights.AsSpan(0, (int)lightCount).CopyTo(pipeline.Lights);
			pipeline.LightCount = lightCount;
			TransitionPrepass(commandBuffer, Opaque);
			TransitionPrepass(commandBuffer, Translucent);

			Trace(commandBuffer, view, direct, DirectLight);
			Trace(commandBuffer, view, opaqueReflection, OpaqueReflection);
			Trace(commandBuffer, view, glassReflection, GlassReflection);
			FilterDirect(commandBuffer);
			var graphics = GameSettings.Current.Graphics;
			if (graphics.RaytracedIndirectLightingSamples > 0)
			{
				Trace(commandBuffer, view, indirect, IndirectLight);
				if (graphics.RaytracedIndirectLightingBounces > 0) FilterIndirect(commandBuffer);
			}
			else ClearColor(commandBuffer, indirect);

			commandBuffer.PipelineBarrier2(direct.Texture, Barriers.SampledReadF);
			commandBuffer.PipelineBarrier2(indirect.Texture, Barriers.SampledReadF);
			commandBuffer.PipelineBarrier2(opaqueReflection.Texture, Barriers.SampledReadF);
			commandBuffer.PipelineBarrier2(glassReflection.Texture, Barriers.SampledReadF);
		}

		private void Trace(CommandBuffer commandBuffer, RaytracePipeline.UniformData view, FullScreenImage output, uint mode)
		{
			commandBuffer.PipelineBarrier2(output.Texture, Barriers.StorageRayTracingWrite);
			view.VertexSize = (uint)vertexStride;
			view.ScreenWidth = output.Width;
			view.Margin = (uint)output.Margin;
			view.DispatchMode = mode;
			pipeline.Dispatch(commandBuffer, view, output.Extent, Viewport.ShaderSlot);
		}

		private static void TransitionPrepass(CommandBuffer commandBuffer, PrePassData prepass)
		{
			commandBuffer.PipelineBarrier2(prepass.NormalTextureForSampling, RayColorRead);
			commandBuffer.PipelineBarrier2(prepass.RoughnessTextureForSampling, RayColorRead);
			commandBuffer.PipelineBarrier2(prepass.DepthTextureForSampling, RayDepthRead);
		}

		private void FilterDirect(CommandBuffer commandBuffer)
		{
			CopyColor(commandBuffer, direct, blurScratch);
			commandBuffer.PipelineBarrier2(blurScratch.Texture, Barriers.SampledReadC);
			commandBuffer.PipelineBarrier2(direct.Texture, Barriers.StorageWriteC);
			var dimensions = RaytracingRenderer.BlurConstantBuffer.Create(direct.Width, direct.Height);
			Program.Instance.RenderGlobals.TransientUniformBuffer.Write(in dimensions, out var offset);
			DispatchFilter(commandBuffer, blur, blurSet, direct, 8, [(ByteSize32)offset]);
		}

		private void FilterIndirect(CommandBuffer commandBuffer)
		{
			commandBuffer.PipelineBarrier2(Opaque.NormalTextureForSampling, Barriers.SampledReadC);
			commandBuffer.PipelineBarrier2(Opaque.DepthTextureForSampling, Barriers.DepthSampledReadC);
			for (int i = 0; i < denoisers.Length; ++i)
			{
				CopyColor(commandBuffer, indirect, denoiseScratch);
				commandBuffer.PipelineBarrier2(denoiseScratch.Texture, Barriers.StorageReadC);
				commandBuffer.PipelineBarrier2(indirect.Texture, Barriers.StorageWriteC);
				DispatchFilter(commandBuffer, denoisers[i], denoiseSets[i], indirect, 16, []);
			}
		}

		private static void DispatchFilter(CommandBuffer commandBuffer, SimpleComputePipeline filter, VkDescriptorSet set,
			FullScreenImage output, int groupSize, Span<ByteSize32> offsets)
		{
			commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, filter.Pipeline);
			commandBuffer.BindDescriptorSet(VkPipelineBindPoint.Compute, filter.PipelineLayout, 0, set, offsets);
			commandBuffer.Dispatch((output.Width + groupSize - 1) / groupSize, (output.Height + groupSize - 1) / groupSize, 1);
		}

		private static void CopyColor(CommandBuffer commandBuffer, FullScreenImage source, FullScreenImage destination)
		{
			commandBuffer.PipelineBarrier2(source.Texture, Barriers.TransferSrc);
			commandBuffer.PipelineBarrier2(destination.Texture, Barriers.TransferDst);
			var layers = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, LayerCount = 1 };
			var copy = new VkImageCopy { SrcSubresource = layers, DstSubresource = layers, Extent = source.Extent };
			commandBuffer.CopyImage(source.Image, VkImageLayout.TransferSrcOptimal, destination.Image, VkImageLayout.TransferDstOptimal,
				new ReadOnlySpan<VkImageCopy>(in copy));
		}

		private static unsafe void ClearColor(CommandBuffer commandBuffer, FullScreenImage image)
		{
			commandBuffer.PipelineBarrier2(image.Texture, Barriers.TransferDst);
			var range = image.SubresourceRange;
			var clear = new VkClearColorValue();
			commandBuffer.ClearColorImage(image.Image, VkImageLayout.TransferDstOptimal, &clear,
				new ReadOnlySpan<VkImageSubresourceRange>(in range));
		}

		private VkDescriptorSet CreateSamplingSet(DeviceEx device, DescriptorSetLayoutEx layout, FullScreenImage reflections, VkSampler sampler)
		{
			var set = device.AllocateDescriptorSet(descriptors, layout);
			WriteImages(device, set, [Sampled(0, indirect.ImageView, sampler), Sampled(1, reflections.ImageView, sampler),
				Sampled(2, direct.ImageView, sampler)]);
			return set;
		}

		private readonly record struct ImageBinding(int Binding, VkDescriptorType Type, VkDescriptorImageInfo Info);

		private static ImageBinding Sampled(int binding, VkImageView view, VkSampler sampler, VkImageLayout layout = VkImageLayout.ShaderReadOnlyOptimal) =>
			new(binding, VkDescriptorType.CombinedImageSampler, new() { ImageView = view, Sampler = sampler, ImageLayout = layout });

		private static ImageBinding Storage(int binding, VkImageView view) =>
			new(binding, VkDescriptorType.StorageImage, new() { ImageView = view, ImageLayout = VkImageLayout.General });

		private static unsafe void WriteImages(DeviceEx device, VkDescriptorSet set, ReadOnlySpan<ImageBinding> images)
		{
			var infos = stackalloc VkDescriptorImageInfo[images.Length];
			Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[images.Length];
			for (int i = 0; i < images.Length; ++i)
			{
				infos[i] = images[i].Info;
				writes[i] = new VkWriteDescriptorSet
				{
					DstSet = set, DstBinding = images[i].Binding, DescriptorType = images[i].Type,
					DescriptorCount = 1, ImageInfo = &infos[i]
				};
			}
			device.UpdateDescriptorSets(writes, default);
		}

		private static VkDescriptorPoolSize PoolSize(VkDescriptorType type, int count) =>
			new() { Type = type, DescriptorCount = count };

		public void Dispose()
		{
			Parts?.Dispose();
			pipeline?.Dispose();
			descriptors?.Dispose();
			denoiseScratch?.Dispose();
			blurScratch?.Dispose();
			glassReflection?.Dispose();
			opaqueReflection?.Dispose();
			indirect?.Dispose();
			direct?.Dispose();
			Translucent?.Dispose();
		}
	}
}
