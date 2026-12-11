using Brutal.Numerics;
using Brutal.Render.Mesh;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Rendering;
using RenderCore;
using RenderCore.Mesh;
using Renderer = Core.Renderer;

namespace KSA.XR.Ui
{
	internal sealed class TexturedPane : IDisposable
	{
		private sealed class PaneTexture : TextureReference
		{
			internal PaneTexture(VkImageView view) => ImageView = view;
		}

		private sealed class PaneTechnique(RendererContext context, MeshReference mesh, TextureReference texture, Span<ShaderReference> shaders)
			: UnlitMeshRenderTechnique(context, mesh, texture, shaders)
		{
			protected override void OnRebuildFrameResources() =>
				CreatePipeline(VkPrimitiveTopology.TriangleList, VkCullModeFlags.None, VkFrontFace.CounterClockwise, VkPolygonMode.Fill,
					RenderingPresets.ReverseZDepthStencil.DepthTestWrite, Presets.BlendState.BlendColorAlpha, out Pipeline);
		}

		private static readonly AccessTools.FieldRef<MeshReference, SimpleVkMesh[]> DevicePrimitives =
			AccessTools.FieldRefAccess<MeshReference, SimpleVkMesh[]>("<DevicePrimitives>k__BackingField");
		// The technique borrows DeviceMesh. MeshReference owns and finalizes it.
		private readonly MeshReference meshReference;
		private readonly PaneTechnique technique;

		internal TexturedPane(Renderer renderer, RenderTarget eyeTarget, RenderImage texture)
			: this(renderer, eyeTarget, new PaneTexture(texture.ImageView)) { }

		internal TexturedPane(Renderer renderer, RenderTarget eyeTarget, TextureReference texture)
		{
			using var geometry = new MeshAsset();
			geometry.SetVerticesFromData<MeshAttribute, float3>(MeshAttribute.Position,
				[new(-0.5f, 0.5f, 0), new(0.5f, 0.5f, 0), new(0.5f, -0.5f, 0), new(-0.5f, -0.5f, 0)]);
			geometry.SetVerticesFromData<MeshAttribute, float2>(MeshAttribute.Uv0, [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);
			geometry.SetIndicesFromData<int>([0, 1, 2, 0, 2, 3]);
			geometry.Update();
			meshReference = new MeshReference();
			try
			{
				DevicePrimitives(meshReference) = [new SimpleVkMesh(renderer, geometry)];
				technique = new(new RendererContext(renderer, eyeTarget, renderer.MaxFramesInFlight), meshReference,
					texture, [ModLibrary.Get<ShaderReference>("UnlitMeshVert"), ModLibrary.Get<ShaderReference>("UnlitMeshFrag")]);
			}
			catch { meshReference.Dispose(); throw; }
		}

		internal void Draw(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, float4x4 model)
		{
			ref var camera = ref GlobalShaderBindings.CameraData(viewport.ShaderSlot);
			technique.Render(commandBuffer, frameIndex, model * camera.View * camera.Projection);
		}

		public void Dispose()
		{
			technique.Dispose();
			meshReference.Dispose();
		}
	}
}
