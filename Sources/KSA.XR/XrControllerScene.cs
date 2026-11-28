using Brutal;
using Brutal.GltfApi;
using Brutal.Numerics;
using Brutal.Render.Mesh;
using Evergine.Bindings.OpenXR;
using HarmonyLib;
using RenderCore;
using RenderCore.Gltf;
using RenderCore.Systems;

namespace KSA.XR
{
	internal sealed class XrControllerScene
	{
		private sealed record Primitive(GlobalMeshBucketHandle Bucket, int Material);
		private sealed record Asset(Gltf Gltf, int[] AnimatedNodeIndices, Primitive[][] Meshes);
		private readonly Dictionary<string, Asset> assets = new();
		private readonly HashSet<string> failedAssets = new();
		private SuperMeshRenderSystem? renderer;

		internal void Prepare(OpenXR xr)
		{
			var current = Program.Instance?.SuperMeshRenderSystem;
			if (current == null) return;
			if (!ReferenceEquals(renderer, current))
			{
				// GPU assets belong to KSA's renderer and are disposed with it.
				// Never carry bucket handles over to a replacement render system.
				assets.Clear();
				failedAssets.Clear();
				renderer = current;
			}
			bool waited = false;
			foreach (var model in xr.ControllerModels)
			{
				if (!model.AssetReady || model.Hands == OpenXR.ControllerHands.None || assets.ContainsKey(model.CacheId) || failedAssets.Contains(model.CacheId))
					continue;
				try
				{
					// Loading can extend the game's mesh/material/texture atlases. Keep
					// prior frames out of flight while updating their shared resources.
					if (!waited) { xr.WaitForControllerUploads(); waited = true; }
					assets.Add(model.CacheId, LoadAsset(current, model.CacheId, xr.GetControllerNodeNames(model.CacheId)));
					Logger.message($"Controller GLB {model.CacheId} uploaded to the game scene.");
				}
				catch (Exception e)
				{
					failedAssets.Add(model.CacheId);
					Logger.error($"Loading controller GLB {model.CacheId}: {e}");
				}
			}
		}

		private static Asset LoadAsset(SuperMeshRenderSystem system, string cacheId, string[] animatedNames)
		{
			using var loader = GltfLoaderPatches.LoadCachedGlb(cacheId);
			var gltf = loader.GltfJson;
			int[] animatedNodes = MapAnimatedNodes(gltf, animatedNames);
			string prefix = $"KSA_XR/controllers/{cacheId}";
			var textures = new GpuTextureAssetRef[gltf.Textures?.Length ?? 0];
			for (int i = 0; i < textures.Length; ++i)
			{
				var texture = gltf.Textures![i];
				var name = new Core.AssetName($"{prefix}/texture_{i}");
				if (!system.TextureSystem.IsLoaded(name))
				{
					using var cpuTexture = GltfUtils.LoadImageData(loader, texture.Source ?? throw new InvalidDataException("Controller texture has no image."), name.ToString());
					bool repeat = !texture.Sampler.HasValue || (int)gltf.Samplers[texture.Sampler.Value].WrapS == 10497;
					system.TextureSystem.TryAddTexture(name, cpuTexture, repeat);
				}
				textures[i] = system.TextureSystem.GetOrLoad(name);
			}

			var sourceMaterials = gltf.Materials ?? Array.Empty<Material>();
			var materials = new GpuObjectAssetRef[sourceMaterials.Length + 1];
			for (int i = 0; i < materials.Length; ++i)
			{
				var material = i < sourceMaterials.Length ? sourceMaterials[i] : new Material();
				var pbr = material.PbrMetallicRoughness ?? new MaterialPbrMetallicRoughness();
				var albedo = pbr.BaseColorTexture is { } colour ? textures[colour.Index] : system.TextureSystem.DefaultWhiteTexture;
				var data = new MaterialData
				{
					AlbedoTexture = albedo.BindlessHandle,
					Sampler = albedo.SamplerHandle,
					AlbedoColor = pbr.BaseColorFactor,
					NormalTexture = material.NormalTexture is { } normal ? textures[normal.Index].BindlessHandle : system.GltfSystem.BlankNormalTexture.BindlessHandle,
					RoughMetallicAOTexture = pbr.MetallicRoughnessTexture is { } rough ? textures[rough.Index].BindlessHandle : system.GltfSystem.BlankMaterialTexture.BindlessHandle,
					EmissiveTexture = material.EmissiveTexture is { } emissive ? textures[emissive.Index].BindlessHandle : system.TextureSystem.DefaultBlackTexture.BindlessHandle,
					RoughnessMetalScale = float4.One
				};
				var name = new Core.AssetName($"{prefix}/material_{i}");
				if (!system.MaterialSystem.IsLoaded(name)) system.MaterialSystem.CreateObject(name, data);
				materials[i] = system.MaterialSystem.GetOrLoad(name);
			}

			var meshes = new Primitive[gltf.Meshes.Length][];
			var registered = new List<GlobalMeshBucketHandle>();
			try
			{
				for (int meshIndex = 0; meshIndex < meshes.Length; ++meshIndex)
				{
					var source = gltf.Meshes[meshIndex].Primitives;
					meshes[meshIndex] = new Primitive[source.Length];
					for (int primitiveIndex = 0; primitiveIndex < source.Length; ++primitiveIndex)
					{
						var primitive = source[primitiveIndex];
						if (primitive.Mode != MeshPrimitive.ModeEnum.Triangles) throw new NotSupportedException("Controller mesh primitive is not a triangle list.");
						var name = new Core.AssetName($"{prefix}/mesh_{meshIndex}_{primitiveIndex}");
						if (!system.MeshIndirectSystem.IsLoaded(name))
						{
							using var packed = LoadPackedMesh(loader, primitive);
							if (!system.MeshIndirectSystem.AddMesh(name, packed)) throw new InvalidOperationException($"Could not upload {name}.");
						}
						var mesh = system.MeshIndirectSystem.GetOrLoad(name);
						int material = primitive.Material ?? sourceMaterials.Length;
						bool opaque = material >= sourceMaterials.Length || sourceMaterials[material].AlphaMode != Material.AlphaModeEnum.Blend;
						var passes = system.GetColourPassRenderer(system.MeshRendererStaticPbr, system.MeshRendererStaticPrePass, opaque);
						var bucket = system.PassBucketSystem.RegisterMesh(mesh, passes);
						registered.Add(bucket);
						meshes[meshIndex][primitiveIndex] = new Primitive(bucket, materials[material].Handle);
					}
				}
				return new Asset(gltf, animatedNodes, meshes);
			}
			catch
			{
				foreach (var bucket in registered) system.PassBucketSystem.UnregisterMesh(bucket);
				throw;
			}
		}

		internal static MeshAsset LoadPackedMesh(GltfLoader loader, MeshPrimitive primitive)
		{
			using var source = GltfUtils.LoadMeshAssetForPrim(loader, primitive,
				GltfUtils.VertexImportFlags.Positions | GltfUtils.VertexImportFlags.Normals | GltfUtils.VertexImportFlags.UVs);
			var packed = new MeshAsset();
			try
			{
				// SetIndexBuffer aliases the source allocation. Copy it because this
				// temporary source is disposed before the packed mesh is uploaded.
				if (source.TryGetIndexSpan<int>(out var indices)) packed.SetIndicesFromData<int>(indices);
				else packed.SetIndicesFromData<int>(Enumerable.Range(0, source.VertexCount).ToArray().AsSpan());
				var attributes = packed.EnsureVertexBuffer(MeshAttribute.Interleaved, source.VertexCount, ByteSize.Of<InterleavedVertex>());
				MeshUtils.PackInterleaved(source, attributes.AsSpan<InterleavedVertex>(), InterleavedVertex.GetAttributes());
				packed.SetVerticesFromData(MeshAttribute.Position, source.GetVertexSpan<float3>(MeshAttribute.Position));
				packed.Update();
				return packed;
			}
			catch { packed.Dispose(); throw; }
		}

		internal static int[] MapAnimatedNodes(Gltf gltf, string[] names)
		{
			var result = Enumerable.Repeat(-1, gltf.Nodes.Length).ToArray();
			for (int animated = 0; animated < names.Length; ++animated)
			{
				int[] matches = Enumerable.Range(0, gltf.Nodes.Length).Where(i => gltf.Nodes[i].Name == names[animated]).ToArray();
				if (matches.Length != 1) throw new InvalidDataException($"Controller node '{names[animated]}' is not uniquely identifiable.");
				result[matches[0]] = animated;
			}
			return result;
		}

		internal static float4x4 PoseMatrix(XrPosef pose)
		{
			var q = pose.orientation;
			var p = pose.position;
			return float4x4.CreateFromQuaternion(new floatQuat(q.x, q.y, q.z, q.w)) * float4x4.CreateTranslation(p.x, p.y, p.z);
		}

		internal static float4x4 RootTransform(doubleQuat gameRotation, XrPosef model, XrPosef eye)
		{
			// Subtract in XR LOCAL space before rotating into the game's ECL axes.
			// This avoids both body-fixed coordinates and large world-position rounding.
			var position = gameRotation * new double3(model.position.x - eye.position.x, model.position.y - eye.position.y, model.position.z - eye.position.z);
			var q = model.orientation;
			var rotation = gameRotation * new doubleQuat(q.x, q.y, q.z, q.w);
			return float4x4.CreateFromQuaternion(new floatQuat((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W)) *
				float4x4.CreateTranslation((float)position.X, (float)position.Y, (float)position.Z);
		}

		internal static void VisitNodes(Gltf gltf, int[] animatedNodes, XrRenderModelNodeStateEXT[] states,
			float4x4 root, Action<int, float4x4> drawMesh)
		{
			foreach (int node in gltf.Scenes[gltf.Scene ?? 0].Nodes) Visit(node, root);
			void Visit(int index, float4x4 parent)
			{
				var node = gltf.Nodes[index];
				int animated = animatedNodes[index];
				float4x4 local;
				if (animated >= 0)
				{
					var state = states[animated];
					if (!state.isVisible) return; // Visibility is inherited by all descendants.
					local = PoseMatrix(state.nodePose); // Runtime pose replaces the GLB transform.
				}
				else local = node.Matrix * float4x4.CreateScale(node.Scale) * float4x4.CreateFromQuaternion(node.Rotation) * float4x4.CreateTranslation(node.Translation);
				var world = local * parent;
				if (node.Mesh is int mesh) drawMesh(mesh, world);
				foreach (int child in node.Children ?? Array.Empty<int>()) Visit(child, world);
			}
		}

		internal void Draw(OpenXR xr, SuperMeshRenderSystem system, IViewport viewport)
		{
			if (!xr.CanRenderControllers || !ReferenceEquals(renderer, system) ||
				!CameraOnFrameTrackingPatch.TryGetGameCameraRotation(viewport.GetCamera(), out var rotation)) return;
			var view = system.ViewForViewport(viewport);
			var eye = xr.EyeViews[(int)XrViewports.Instance.CurrentXREye].pose;
			foreach (var model in xr.ControllerModels)
			{
				if (!model.Tracked || model.Hands == OpenXR.ControllerHands.None || !assets.TryGetValue(model.CacheId, out var asset)) continue;
				VisitNodes(asset.Gltf, asset.AnimatedNodeIndices, model.NodeStates, RootTransform(rotation, model.Pose, eye), (mesh, transform) =>
				{
					foreach (var primitive in asset.Meshes[mesh])
					{
						var bucket = primitive.Bucket;
						var instance = new InstanceData { model = transform, data = new float4(primitive.Material, 0f, 1f, 0f) };
						system.PassBucketSystem.DrawMeshInstanceAllPasses(in bucket, instance, view);
					}
				});
			}
		}

		internal void Clear()
		{
			if (renderer != null)
				foreach (var asset in assets.Values)
					foreach (var mesh in asset.Meshes)
						foreach (var primitive in mesh) renderer.PassBucketSystem.UnregisterMesh(primitive.Bucket);
			assets.Clear();
			failedAssets.Clear();
		}
	}

	[HarmonyPatch(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.ClearBuckets), new[] { typeof(IViewport) })]
	internal static class ControllerSceneBucketsPatch
	{
		static void Postfix(SuperMeshRenderSystem __instance, IViewport __0)
		{
			// Submit ordinary mesh instances before KSA records its scene passes.
			// Normal desktop frames and other viewports retain their existing contents.
			if (XrViewports.Instance.CurrentRenderState != XrViewports.RenderHackPasses.XR || !ReferenceEquals(__0, Program.MainViewport)) return;
			var xr = ModInit.openxr;
			if (xr != null) xr.ControllerScene.Draw(xr, __instance, __0);
		}
	}
}
