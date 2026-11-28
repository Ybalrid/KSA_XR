using Brutal.GltfApi;
using HarmonyLib;
using System.Reflection;

namespace KSA.XR
{
	[HarmonyPatch]
	internal static class GltfLoaderPatches
	{
		private const string CachedGlbPrefix = "ksa-xr-glb:";

		/// <summary>
		/// Opens a controller GLB from OpenXR's existing UUID cache. Keep the cached
		/// bytes available while using the loader: binary buffers are loaded lazily.
		/// </summary>
		internal static GltfLoader LoadCachedGlb(string cacheId)
		{
			ArgumentException.ThrowIfNullOrEmpty(cacheId);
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
}
