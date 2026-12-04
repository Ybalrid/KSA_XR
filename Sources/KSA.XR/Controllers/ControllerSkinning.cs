using Brutal.GltfApi;
using Brutal.Numerics;
using Brutal.Render.Mesh;
using KSA;
using RenderCore;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace KSA_XR.Controllers
{
	internal static class ControllerSkinning
	{
		internal sealed record MeshPart(int JointNode, MeshAsset Mesh) : IDisposable
		{
			public void Dispose() => Mesh.Dispose();
		}

		internal static MeshPart[] LoadParts(GltfLoader loader, MeshPrimitive primitive, int? skinIndex)
		{
			if (skinIndex == null) return [new MeshPart(-1, XrControllerScene.LoadPackedMesh(loader, primitive))];
			var gltf = loader.GltfJson;
			var skin = gltf.Skins[skinIndex.Value];
			if (skin.Joints.Any(node => (uint)node >= (uint)gltf.Nodes.Length))
				throw new InvalidDataException("Controller skin references an invalid joint node.");
			if (primitive.Attributes.Keys.Any(key => (key.StartsWith("JOINTS_", StringComparison.Ordinal) && key != "JOINTS_0") ||
				(key.StartsWith("WEIGHTS_", StringComparison.Ordinal) && key != "WEIGHTS_0")))
				throw new NotSupportedException("Controller skin has additional joint influence sets.");
			if (!primitive.Attributes.TryGetValue("JOINTS_0", out int jointsIndex) || !primitive.Attributes.TryGetValue("WEIGHTS_0", out int weightsIndex))
				throw new InvalidDataException("Controller skin is missing joint indices or weights.");

			using var source = XrControllerScene.LoadPackedMesh(loader, primitive);
			var joints = gltf.Accessors[jointsIndex];
			var weights = gltf.Accessors[weightsIndex];
			if (joints.Type != Accessor.TypeEnum.Vec4 || weights.Type != Accessor.TypeEnum.Vec4 ||
				joints.Count != source.VertexCount || weights.Count != source.VertexCount || joints.Normalized)
				throw new InvalidDataException("Controller skin attributes do not match its vertices.");
			int jointSize = joints.ComponentType switch
			{
				Accessor.ComponentTypeEnum.UnsignedByte => 1,
				Accessor.ComponentTypeEnum.UnsignedShort => 2,
				_ => throw new NotSupportedException("Unsupported controller joint index format.")
			};
			int weightSize = weights.ComponentType switch
			{
				Accessor.ComponentTypeEnum.Float when !weights.Normalized => 4,
				Accessor.ComponentTypeEnum.UnsignedByte when weights.Normalized => 1,
				Accessor.ComponentTypeEnum.UnsignedShort when weights.Normalized => 2,
				_ => throw new NotSupportedException("Unsupported controller skin weight format.")
			};
			byte[] jointBytes = ReadAccessor(loader, jointsIndex);
			byte[] weightBytes = ReadAccessor(loader, weightsIndex);
			var vertexJoints = new int[source.VertexCount];
			for (int vertex = 0; vertex < vertexJoints.Length; ++vertex)
			{
				int vertexJoint = -1;
				float totalWeight = 0;
				for (int component = 0; component < 4; ++component)
				{
					int offset = (vertex * 4 + component) * weightSize;
					float weight = weightSize switch
					{
						1 => weightBytes[offset] / 255f,
						2 => BinaryPrimitives.ReadUInt16LittleEndian(weightBytes.AsSpan(offset)) / 65535f,
						_ => BinaryPrimitives.ReadSingleLittleEndian(weightBytes.AsSpan(offset))
					};
					if (!float.IsFinite(weight) || weight < 0) throw new InvalidDataException("Invalid controller skin weight.");
					totalWeight += weight;
					if (weight == 0) continue;
					offset = (vertex * 4 + component) * jointSize;
					int joint = jointSize == 1 ? jointBytes[offset] : BinaryPrimitives.ReadUInt16LittleEndian(jointBytes.AsSpan(offset));
					if (joint >= skin.Joints.Length) throw new InvalidDataException("Controller vertex references an invalid skin joint.");
					// The captured FB controllers have one rigid joint per vertex. Preserve
					// those parts for future animation through ordinary instance matrices.
					if (vertexJoint >= 0 && vertexJoint != joint)
						throw new NotSupportedException("Controller skin blends multiple joints per vertex; rigid mesh parts cannot represent it.");
					vertexJoint = joint;
				}
				if (vertexJoint < 0 || MathF.Abs(totalWeight - 1f) > 0.0001f)
					throw new InvalidDataException("Controller vertex skin weights do not sum to one.");
				vertexJoints[vertex] = vertexJoint;
			}

			if (!source.TryGetIndexSpan<int>(out var indices) || indices.Length % 3 != 0)
				throw new InvalidDataException("Controller skin requires triangle indices.");
			var groups = new Dictionary<int, List<int>>();
			for (int triangle = 0; triangle < indices.Length; triangle += 3)
			{
				for (int corner = 0; corner < 3; ++corner)
					if ((uint)indices[triangle + corner] >= (uint)vertexJoints.Length) throw new InvalidDataException("Controller triangle index is out of range.");
				int joint = vertexJoints[indices[triangle]];
				if (vertexJoints[indices[triangle + 1]] != joint || vertexJoints[indices[triangle + 2]] != joint)
					throw new NotSupportedException("Controller triangle spans multiple skin joints; rigid mesh parts cannot represent it.");
				if (!groups.TryGetValue(joint, out var group)) groups.Add(joint, group = new List<int>());
				for (int corner = 0; corner < 3; ++corner) group.Add(indices[triangle + corner]);
			}

			var inverseBinds = Enumerable.Repeat(float4x4.Identity, skin.Joints.Length).ToArray();
			if (skin.InverseBindMatrices is int bindIndex)
			{
				var accessor = gltf.Accessors[bindIndex];
				if (accessor.Type != Accessor.TypeEnum.Mat4 || accessor.ComponentType != Accessor.ComponentTypeEnum.Float ||
					accessor.Normalized || accessor.Count < inverseBinds.Length)
					throw new InvalidDataException("Invalid controller inverse bind matrices.");
				// glTF's column-major flat array is the transpose needed by BRUTAL's
				// row-vector convention. Match its JSON matrix loader: no extra transpose.
				MemoryMarshal.Cast<byte, float4x4>(ReadAccessor(loader, bindIndex)).Slice(0, inverseBinds.Length).CopyTo(inverseBinds);
				foreach (float value in MemoryMarshal.Cast<float4x4, float>(inverseBinds.AsSpan()))
					if (!float.IsFinite(value)) throw new InvalidDataException("Controller inverse bind matrix is not finite.");
			}

			var parts = new List<MeshPart>();
			try
			{
				foreach (var (joint, triangles) in groups.OrderBy(group => group.Key))
					parts.Add(new MeshPart(skin.Joints[joint], BindPart(source, triangles, inverseBinds[joint])));
				return parts.ToArray();
			}
			catch { foreach (var part in parts) part.Dispose(); throw; }
		}

		private static MeshAsset BindPart(MeshAsset source, List<int> triangles, float4x4 inverseBind)
		{
			if (!float4x4.Invert(inverseBind, out var bind)) throw new InvalidDataException("Controller inverse bind matrix is singular.");
			var normalMatrix = float4x4.Transpose(bind);
			var sourcePositions = source.GetVertexSpan<float3>(MeshAttribute.Position);
			var sourceAttributes = source.GetVertexSpan<InterleavedVertex>(MeshAttribute.Interleaved);
			var remap = new Dictionary<int, int>();
			var positions = new List<float3>();
			var attributes = new List<InterleavedVertex>();
			var indices = new int[triangles.Count];
			for (int i = 0; i < triangles.Count; ++i)
			{
				int vertex = triangles[i];
				if (!remap.TryGetValue(vertex, out int mapped))
				{
					mapped = positions.Count;
					remap.Add(vertex, mapped);
					// Bake into joint bind space once. Drawing multiplies by jointWorld,
					// giving inverseBind * jointWorld; never apply mesh-node world again.
					positions.Add(float3.Transform(sourcePositions[vertex], inverseBind));
					var attribute = sourceAttributes[vertex];
					var normal = float3.TransformNormal(attribute.Normal, normalMatrix);
					attribute.Normal = normal.LengthSquared() > 0 ? float3.Normalize(normal) : normal;
					attributes.Add(attribute);
				}
				indices[i] = mapped;
			}
			var mesh = new MeshAsset();
			try
			{
				mesh.SetIndicesFromData<int>(indices.AsSpan());
				mesh.SetVerticesFromData(MeshAttribute.Position, CollectionsMarshal.AsSpan(positions));
				mesh.SetVerticesFromData(MeshAttribute.Interleaved, CollectionsMarshal.AsSpan(attributes));
				mesh.Update();
				return mesh;
			}
			catch { mesh.Dispose(); throw; }
		}

		private static byte[] ReadAccessor(GltfLoader loader, int index)
		{
			var accessor = loader.GltfJson.Accessors[index];
			if (accessor.Sparse != null || accessor.BufferView is not int viewIndex)
				throw new NotSupportedException("Controller skin requires a buffer-backed, non-sparse accessor.");
			int size = (int)accessor.ElementSize();
			int stride = loader.GltfJson.BufferViews[viewIndex].ByteStride ?? size;
			var source = loader.GetBufferView(viewIndex);
			if (size <= 0 || stride < size || accessor.Count < 0 || accessor.ByteOffset < 0 ||
				(long)accessor.ByteOffset + (accessor.Count == 0 ? 0 : (long)(accessor.Count - 1) * stride + size) > source.Length)
				throw new InvalidDataException($"Controller skin accessor {index} exceeds its buffer view or has an invalid stride.");
			byte[] data = new byte[checked(accessor.Count * size)];
			for (int i = 0; i < accessor.Count; ++i)
				source.Slice(checked(accessor.ByteOffset + i * stride), size).CopyTo(data.AsSpan(i * size, size));
			return data;
		}
	}
}
