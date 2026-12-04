using Evergine.Bindings.OpenXR;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		private sealed class FbControllerModel : TrackedControllerModel
		{
			internal required XrRenderModelKeyFB ModelKey;
			internal long RetryAfter;
		}

		private sealed record FbControllerLoad(string CacheId, int Generation, Task<byte[]?> Task);
		private readonly FbControllerModel?[] fbControllerModels = new FbControllerModel?[2];
		private FbControllerLoad? fbControllerLoad;
		private int fbControllerGeneration;
		private long fbNextPropertiesPoll;
		private bool fbRefreshErrorReported;
		private const long FbModelRetryMilliseconds = 1000;

		private unsafe void RefreshFbControllerModels(long now)
		{
			fbNextPropertiesPoll = now + FbModelRetryMilliseconds;
			try
			{
				// A runtime advertising the extension need not expose controller models.
				// Enumerate first, and never query properties for an unreturned path.
				uint count = 0;
				CheckXRCall(xrEnumerateRenderModelPathsFB(session, 0, &count, null));
				var paths = new XrRenderModelPathInfoFB[checked((int)count)];
				for (int i = 0; i < paths.Length; ++i) paths[i].type = XrStructureType.XR_TYPE_RENDER_MODEL_PATH_INFO_FB;
				fixed (XrRenderModelPathInfoFB* pointer = paths)
					CheckXRCall(xrEnumerateRenderModelPathsFB(session, (uint)paths.Length, &count, pointer));
				var returned = paths.Take(checked((int)count)).Select(p => p.path).ToHashSet();
				for (int hand = 0; hand < fbControllerModels.Length; ++hand)
				{
					var path = xrPath(hand == 0 ? "/model_fb/controller/left" : "/model_fb/controller/right");
					if (!returned.Contains(path)) { fbControllerModels[hand] = null; continue; }
					var capabilities = new XrRenderModelCapabilitiesRequestFB
					{
						type = XrStructureType.XR_TYPE_RENDER_MODEL_CAPABILITIES_REQUEST_FB,
						flags = (ulong)(XrRenderModelFlagsFB.XR_RENDER_MODEL_SUPPORTS_GLTF_2_0_SUBSET_1_BIT_FB |
							XrRenderModelFlagsFB.XR_RENDER_MODEL_SUPPORTS_GLTF_2_0_SUBSET_2_BIT_FB)
					};
					var properties = new XrRenderModelPropertiesFB { type = XrStructureType.XR_TYPE_RENDER_MODEL_PROPERTIES_FB, next = &capabilities };
					var result = xrGetRenderModelPropertiesFB(session, path, &properties);
					if (result == XrResult.XR_RENDER_MODEL_UNAVAILABLE_FB || properties.modelKey.Handle == 0)
					{
						// UNAVAILABLE is a positive result code, not XR_SUCCESS with data.
						if (result != XrResult.XR_RENDER_MODEL_UNAVAILABLE_FB) CheckXRCall(result);
						fbControllerModels[hand] = null;
						continue;
					}
					CheckXRCall(result);
					string cacheId = $"fb:{properties.modelKey.Handle:X16}:{properties.modelVersion}";
					if (fbControllerModels[hand]?.CacheId == cacheId) continue;
					fbControllerModels[hand] = new FbControllerModel
					{
						ModelKey = properties.modelKey, CacheId = cacheId,
						Hands = hand == 0 ? ControllerHands.Left : ControllerHands.Right,
						AssetReady = HasCachedControllerAsset(cacheId, 0)
					};
					Logger.message($"FB controller model {cacheId}: {fbControllerModels[hand]!.Hands}");
				}
				fbRefreshErrorReported = false;
			}
			catch (Exception e)
			{
				// Do not keep drawing a model whose current identity could not be checked.
				Array.Clear(fbControllerModels);
				if (!fbRefreshErrorReported) Logger.error($"Refreshing FB controller models: {e}");
				fbRefreshErrorReported = true;
			}
		}

		private unsafe byte[]? LoadFbControllerGlb(XrSession loadSession, XrRenderModelKeyFB key)
		{
			// This is the only FB native operation on the worker. It may be slow.
			// It neither touches scene state nor publishes into the shared RAM cache.
			var info = new XrRenderModelLoadInfoFB { type = XrStructureType.XR_TYPE_RENDER_MODEL_LOAD_INFO_FB, modelKey = key };
			var buffer = new XrRenderModelBufferFB { type = XrStructureType.XR_TYPE_RENDER_MODEL_BUFFER_FB };
			var result = xrLoadRenderModelFB(loadSession, &info, &buffer);
			if (result == XrResult.XR_RENDER_MODEL_UNAVAILABLE_FB || result == XrResult.XR_ERROR_RENDER_MODEL_KEY_INVALID_FB) return null;
			CheckXRCall(result);
			if (buffer.bufferCountOutput == 0) return null;
			byte[] bytes = new byte[checked((int)buffer.bufferCountOutput)];
			buffer.bufferCapacityInput = (uint)bytes.Length;
			fixed (byte* pointer = bytes)
			{
				buffer.buffer = pointer;
				result = xrLoadRenderModelFB(loadSession, &info, &buffer);
			}
			if (result == XrResult.XR_RENDER_MODEL_UNAVAILABLE_FB || result == XrResult.XR_ERROR_RENDER_MODEL_KEY_INVALID_FB) return null;
			CheckXRCall(result);
			if (buffer.bufferCountOutput == 0) return null;
			if (buffer.bufferCountOutput != bytes.Length) throw new InvalidDataException("FB controller GLB size changed while loading.");
			return bytes;
		}

		private void CompleteFbControllerLoad(long now)
		{
			var pending = fbControllerLoad;
			if (pending == null || !pending.Task.IsCompleted) return;
			fbControllerLoad = null;
			var models = fbControllerModels.OfType<FbControllerModel>().Where(m => m.CacheId == pending.CacheId).ToArray();
			try
			{
				byte[]? bytes = pending.Task.GetAwaiter().GetResult();
				if (pending.Generation != fbControllerGeneration || models.Length == 0) return;
				if (bytes == null)
				{
					foreach (var model in models) model.RetryAfter = now + FbModelRetryMilliseconds;
					return;
				}
				CacheControllerAsset(pending.CacheId, bytes, []);
				foreach (var model in models) { model.AssetReady = true; model.ReportedError = false; }
			}
			catch (Exception e)
			{
				if (pending.Generation != fbControllerGeneration || models.Length == 0) return;
				if (models.Any(m => !m.ReportedError)) Logger.error($"Loading FB controller GLB {pending.CacheId}: {e}");
				foreach (var model in models)
				{
					model.ReportedError = true;
					model.RetryAfter = now + FbModelRetryMilliseconds;
				}
			}
		}

		private void UpdateFbControllerModels(bool refresh)
		{
			long now = Environment.TickCount64;
			// There is no FB model-change event. Poll also covers same-profile device
			// replacements. Recheck identities before publishing a completed load.
			if (refresh || now >= fbNextPropertiesPoll || fbControllerLoad?.Task.IsCompleted == true)
				RefreshFbControllerModels(now);
			CompleteFbControllerLoad(now);
			for (int hand = 0; hand < fbControllerModels.Length; ++hand)
			{
				var model = fbControllerModels[hand];
				if (model == null) continue;
				// The FB controller GLB origin is the grip pose, unlike EXT's own space.
				model.Pose = handGripPose[hand];
				model.Tracked = model.AssetReady && handGripTracked[hand];
			}
			if (fbControllerLoad != null) return;
			var next = fbControllerModels.OfType<FbControllerModel>().FirstOrDefault(m => !m.AssetReady && !m.AssetFailed && now >= m.RetryAfter);
			if (next == null) return;
			var loadSession = session;
			var key = next.ModelKey;
			fbControllerLoad = new FbControllerLoad(next.CacheId, fbControllerGeneration, Task.Run(() => LoadFbControllerGlb(loadSession, key)));
		}

		private void WaitForFbControllerLoad()
		{
			// Cancellation cannot interrupt xrLoadRenderModelFB. Drain the one worker
			// before ending/destroying its session. A pause retains the completed task
			// and model records, ready to revalidate/publish when focus returns.
			try { fbControllerLoad?.Task.GetAwaiter().GetResult(); }
			catch { /* Observe a failed load; lifecycle handling must still proceed. */ }
		}

		private void ClearFbControllerModels()
		{
			++fbControllerGeneration;
			WaitForFbControllerLoad();
			fbControllerLoad = null;
			Array.Clear(fbControllerModels);
			fbNextPropertiesPoll = 0;
			fbRefreshErrorReported = false;
		}
	}
}
