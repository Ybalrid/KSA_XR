using Brutal;
using Brutal.GltfApi;
using HarmonyLib;
using KSA.XR;
using RenderCore.Gltf;
using System.Reflection;

namespace KSA_XR.Controllers
{
	[HarmonyPatch]
	internal static class GltfLoaderPatches
	{
		internal const string CachedGlbPrefix = "ksa-xr-glb:";

		/// <summary>
		/// Opens a controller GLB fro/m OpenXR's existing UUID cache. Keep the cached
		/// bytes available while using the loader: binary buffers are loaded lazily.
		/// </summary>
		internal static GltfLoader LoadCachedGlb(string cacheId)
		{
			ArgumentException.ThrowIfNullOrEmpty(cacheId);

			//Please see the patch for OpenRead for why we are calling the main GltfLoader with the prefix.
			return new GltfLoader(CachedGlbPrefix + cacheId);
		}

		static IEnumerable<MethodBase> TargetMethods()
		{
			// LoadModel reads only the JSON. The embedded BIN chunk is read by
			// reopening the same source later, so both call sites must be redirected.
			yield return AccessTools.Method(typeof(GltfUtility), nameof(GltfUtility.LoadModel), new[] { typeof(string) })
				?? throw new MissingMethodException(typeof(GltfUtility).FullName, "LoadModel(string)");
			yield return AccessTools.Method(typeof(GltfUtility), "LoadExternalFileReference", new[] { typeof(string), typeof(string) })
				?? throw new MissingMethodException(typeof(GltfUtility).FullName, "LoadExternalFileReference(string, string)");
		}

		[HarmonyTranspiler]
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var fileOpenRead = AccessTools.Method(typeof(File), nameof(File.OpenRead), new[] { typeof(string) });
			var replacement = AccessTools.Method(typeof(GltfLoaderPatches), nameof(OpenRead));
			var result = instructions.ToList();
			int matches = 0;

			foreach (var instruction in result)
			{
				if (!instruction.Calls(fileOpenRead))
					continue;

				// Retain the instruction's labels and exception blocks, including
				// BRUTAL's existing stream disposal paths.
				instruction.operand = replacement;
				matches++;
			}

			if (matches != 1)
				throw new InvalidOperationException(
					$"{nameof(GltfLoaderPatches)}: expected one File.OpenRead call in {__originalMethod}, found {matches}.");

			return result;
		}

		static Stream OpenRead(string path)
		{
			ArgumentNullException.ThrowIfNull(path);

			//We call the original File.OpenRead if the path does not start with our prefix.
			if (!path.StartsWith(CachedGlbPrefix, StringComparison.Ordinal))
				return File.OpenRead(path); 

			string cacheId = path[CachedGlbPrefix.Length..];
			var xr = ModInit.openxr;
			if (xr == null || !xr.TryGetCachedControllerGlb(cacheId, out var data))
				throw new FileNotFoundException("Controller GLB is not in the OpenXR cache.", path);

			// A separate stream per read gives JSON and lazy BIN reads independent
			// positions and lifetimes, without copying or modifying the cached GLB.
			return new MemoryStream(data, writable: false);
		}
	}

	/// <summary>
	/// This pattch is currently required because BRUTAL's glTF loader does not currently accpet interleaved data buffers.
	/// 
	/// It will (for example) trigger a "System.Exception: Accessor's buffer view has unexpected stride" when loading 
	/// the render model of the SteamFrame controllers.
	/// </summary>
	[HarmonyPatch(typeof(GltfUtils), "GetGltfBufferWithStride", new[] { typeof(GltfLoader), typeof(int), typeof(ByteSize) })]
	internal static class GltfAccessorStridePatch
	{
		static bool Prefix(GltfLoader __0, int __1, ByteSize __2, ref ReadOnlySpan<byte> __result)
		{
			if (!__0.FilePath.StartsWith(GltfLoaderPatches.CachedGlbPrefix, StringComparison.Ordinal))
				return true;

			var gltf = __0.GltfJson;
			var accessor = gltf.Accessors[__1];
			// Preserve the importer's existing type checks and handling of packed data.
			if (accessor.ElementSize() != __2 || accessor.BufferView is not int viewIndex)
				return true;
			var view = gltf.BufferViews[viewIndex];
			int elementSize = (int)__2;
			if (view.ByteStride is not int stride || stride == elementSize)
				return true;

			// KSA expects contiguous attribute values. glTF also permits attributes
			// interleaved in one vertex record (e.g. position/normal/UV, stride 32).
			// GetBufferView applies the view offset; apply the accessor offset once.
			var source = __0.GetBufferView(viewIndex);
			if (elementSize <= 0 || stride < elementSize || accessor.Count < 0 || accessor.ByteOffset < 0 ||
				(long)accessor.ByteOffset + (accessor.Count == 0 ? 0 : (long)(accessor.Count - 1) * stride + elementSize) > source.Length)
				throw new InvalidDataException($"Controller accessor {__1} exceeds its buffer view or has an invalid stride.");

			byte[] packed = new byte[checked(accessor.Count * elementSize)];
			for (int i = 0; i < accessor.Count; ++i)
				source.Slice(checked(accessor.ByteOffset + i * stride), elementSize).CopyTo(packed.AsSpan(i * elementSize, elementSize));

			// The managed array stays alive through the returned span until KSA has
			// copied it into its CPU mesh. The cached GLB and schema remain untouched.
			__result = packed;
			return false;
		}
	}
}
