using Brutal.GltfApi;
using Brutal.KtxApi;
using KtxTexture = Brutal.TextureApi.Ktx.KtxTexture;
using RenderCore;
using RenderCore.Gltf;
using System.Text.Json;

namespace KSA_XR.Controllers
{
	internal sealed class ControllerTextures(GltfLoader loader) : IDisposable
	{
		private readonly Dictionary<int, KtxTexture> ktxImages = new();

		internal static int ImageIndex(Texture texture)
		{
			// BRUTAL preserves unknown glTF extension objects as JsonElements. BasisU
			// supplies its own image source; the ordinary source may be absent.
			if (texture.Extensions?.TryGetValue("KHR_texture_basisu", out var basis) == true)
			{
				if (basis is not JsonElement { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty("source", out var source) ||
					source.ValueKind != JsonValueKind.Number || !source.TryGetInt32(out int index) || index < 0)
					throw new InvalidDataException("Controller KHR_texture_basisu has no valid image source.");
				return index;
			}
			return texture.Source ?? throw new InvalidDataException("Controller texture has no image.");
		}

		internal TextureAsset LoadImageData(Texture texture, string name)
		{
			int index = ImageIndex(texture);
			var image = loader.GltfJson.Images[index];
			if (image.MimeType != "image/ktx2" && image.Uri?.StartsWith("data:image/ktx2;", StringComparison.Ordinal) != true)
				return GltfUtils.LoadImageData(loader, index, name);
			if (!ktxImages.TryGetValue(index, out var loaded))
			{
				ReadOnlySpan<byte> bytes;
				if (image.BufferView is int view) bytes = loader.GetBufferView(view);
				else if (GltfUtility.IsEmbedded(image)) bytes = GltfUtility.OpenEmbeddedImage(image, out _);
				else throw new InvalidDataException("Controller KTX2 image must be embedded in its GLB.");

				KtxTexture2Handle handle = default;
				try
				{
					var result = KtxTexture2.CreateFromMemory(bytes, KtxTextureCreateFlagBits.LoadImageDataBit, out handle);
					if (result != KtxErrorCode.Success) throw new InvalidDataException($"Controller KTX2 load failed: {result}");
					// The memory loader doesn't transcode, and KtxTexture's constructor
					// rejects supercompressed data. Transcode before creating that wrapper.
					// RGBA32 works with the existing game texture uploader on every device.
					if (KtxTexture2.NeedsTranscoding(handle))
					{
						result = KtxTexture2.TranscodeBasis(handle, KtxTranscodeFmt.Rgba32, 0);
						if (result != KtxErrorCode.Success) throw new InvalidDataException($"Controller Basis texture transcode failed: {result}");
					}
					loaded = new KtxTexture(handle);
				}
				catch { if (!handle.IsNull()) handle.Dispose(); throw; }
				ktxImages.Add(index, loaded);
			}
			return new TextureAsset(loaded, name);
		}

		public void Dispose()
		{
			// TextureAsset.Dispose doesn't own these native textures. Retain them
			// through the upload, then release them even if a later import step fails.
			foreach (var image in ktxImages.Values) image.Destroy();
			ktxImages.Clear();
		}
	}
}
