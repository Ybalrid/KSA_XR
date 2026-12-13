using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class EyeOpaquePrepassData(string name, RenderImage sceneColor) : OpaquePrePassData(name), IDynamicRendering
	{
		internal RenderImage SceneColor { get; } = sceneColor;

		// KSA prepends the desktop scene color to the opaque G-buffer. The XR
		// pass can use the eye's color attachment here, before its scene clear.
		VkFormat[] IDynamicRendering.ColorFormats => [SceneColor.Format, .. ColorTargets.Select(target => target.Output.Format)];
		RenderImage?[] IDynamicRendering.ColorTargets => [SceneColor, .. ColorAttachment];
		RenderImage?[] IDynamicRendering.ColorResolveTargets => MultisamplingEnabled ? [null, .. ColorOutput] : [];

		// Keep the prepass depth independent of both native scene targets. The
		// secondary forward pass still fills its own depth image.
		VkFormat IDynamicRendering.DepthFormat => DepthAttachment!.Format;
		RenderImage? IDynamicRendering.DepthTarget => DepthAttachment;
		RenderImage? IDynamicRendering.DepthResolveTarget => MultisamplingEnabled ? DepthOutput : null;
	}

	internal static class EyePrepassTargets
	{
		internal static class Native
		{
			internal static readonly AccessTools.FieldRef<PrePassData, TargetImage[]> Colors =
				AccessTools.FieldRefAccess<PrePassData, TargetImage[]>("_colorTargets");
			internal static readonly AccessTools.FieldRef<PrePassData, TargetImage?> Depth =
				AccessTools.FieldRefAccess<PrePassData, TargetImage?>("_depthTarget");
			internal static readonly Action<CommandBuffer, IDynamicRendering> BeginRendering =
				(AccessTools.DeclaredMethod(typeof(PrePassData).Assembly.GetType("KSA.Rendering.DynamicRendering", throwOnError: true),
					"Begin", [typeof(CommandBuffer), typeof(IDynamicRendering)])
					?? throw new MissingMethodException("KSA.Rendering.DynamicRendering", "Begin"))
					.CreateDelegate<Action<CommandBuffer, IDynamicRendering>>();
		}

		internal static T Create<T>(Renderer renderer, T data, PrePassData source, int2 size, string name) where T : PrePassData
		{
			var samples = source.RenderingInfo.SampleCount;
			var depthFormat = source.RenderingInfo.DepthFormat;
			var colors = new TargetImage[source.ColorTargets.Length];
			TargetImage? depth = null;
			try
			{
				for (int i = 0; i < colors.Length; ++i)
					colors[i] = MakeTarget($"{name} color {i}", source.ColorTargets[i].Output.Format, VkImageUsageFlags.ColorAttachmentBit);
				depth = MakeTarget(name + " depth", depthFormat, VkImageUsageFlags.DepthStencilAttachmentBit);
				Native.Colors(data) = colors;
				Native.Depth(data) = depth;
				data.RenderingInfo = new(((IDynamicRendering)data).ColorFormats, depthFormat, samples);
				return data;
			}
			catch
			{
				depth?.Dispose();
				foreach (var color in colors) color?.Dispose();
				throw;
			}

			TargetImage MakeTarget(string label, VkFormat format, VkImageUsageFlags attachment)
			{
				var info = new RenderImageCreateInfo
				{
					Name = label, Allocator = renderer.Allocator, Device = renderer.Device,
					Width = size.X, Height = size.Y, Format = format, Usage = attachment | VkImageUsageFlags.SampledBit
				};
				var output = new RenderImage(in info);
				try
				{
					var multisampled = samples == VkSampleCountFlags._1Bit ? null : new RenderImage(info with
					{
						Name = label + " MSAA", Samples = samples, Usage = attachment
					});
					return new(output, multisampled);
				}
				catch
				{
					output.Dispose();
					throw;
				}
			}
		}
	}
}
