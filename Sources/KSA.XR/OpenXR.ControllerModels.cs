using Brutal.VulkanApi;
using Evergine.Bindings.OpenXR;
using System.Runtime.InteropServices;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		[Flags]
		internal enum ControllerHands { None = 0, Left = 1, Right = 2 }

		internal sealed class TrackedControllerModel
		{
			internal required XrRenderModelEXT Model;
			internal required XrSpace Space;
			internal required XrUuid CacheUuid;
			internal required string CacheId;
			internal required XrRenderModelNodeStateEXT[] NodeStates;
			internal ControllerHands Hands;
			internal XrPosef Pose;
			internal bool Tracked;
			internal bool AssetReady;
			internal bool AssetFailed;
			internal bool ReportedError;
		}

		private readonly Dictionary<ulong, TrackedControllerModel> controllerModels = new();
		private readonly XrControllerScene controllerScene = new();
		private int controllerModelsDirty = 1;
		private bool controllerRefreshErrorReported;
		internal IEnumerable<TrackedControllerModel> ControllerModels => controllerModels.Values;
		internal XrControllerScene ControllerScene => controllerScene;
		internal bool CanRenderControllers => hasSessionBegan && currentSessionState == XrSessionState.XR_SESSION_STATE_FOCUSED;

		private void RequestControllerModelRefresh() => Interlocked.Exchange(ref controllerModelsDirty, 1);

		private static unsafe string UuidToString(XrUuid uuid) =>
			Convert.ToHexString(new ReadOnlySpan<byte>(uuid.data, checked((int)XR_UUID_SIZE)));

		private unsafe bool CacheControllerModelAsset(TrackedControllerModel model)
		{
			lock (renderModelCacheLock)
			{
				if (renderModelCache.TryGetValue(model.CacheId, out var cached))
				{
					if (cached.animatedNodeNames.Length != model.NodeStates.Length)
						throw new InvalidDataException("Controller models sharing a GLB UUID report different node counts.");
					return true;
				}

				var createInfo = new XrRenderModelAssetCreateInfoEXT
				{
					type = XrStructureType.XR_TYPE_RENDER_MODEL_ASSET_CREATE_INFO_EXT,
					cacheId = model.CacheUuid
				};
				XrRenderModelAssetEXT asset = default;
				var result = xrCreateRenderModelAssetEXT(session, &createInfo, &asset);
				if (result == XrResult.XR_ERROR_RENDER_MODEL_ASSET_UNAVAILABLE_EXT)
					return false;
				CheckXRCall(result);
				try
				{
					var getInfo = new XrRenderModelAssetDataGetInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_ASSET_DATA_GET_INFO_EXT };
					var data = new XrRenderModelAssetDataEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_ASSET_DATA_EXT };
					CheckXRCall(xrGetRenderModelAssetDataEXT(asset, &getInfo, &data));
					byte[] bytes = new byte[checked((int)data.bufferCountOutput)];
					data.bufferCapacityInput = (uint)bytes.Length;
					fixed (byte* buffer = bytes)
					{
						data.buffer = buffer;
						CheckXRCall(xrGetRenderModelAssetDataEXT(asset, &getInfo, &data));
					}

					var nodeProperties = new XrRenderModelAssetNodePropertiesEXT[model.NodeStates.Length];
					var names = new string[nodeProperties.Length];
					var propertiesInfo = new XrRenderModelAssetPropertiesGetInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_ASSET_PROPERTIES_GET_INFO_EXT };
					fixed (XrRenderModelAssetNodePropertiesEXT* nodes = nodeProperties)
					{
						var properties = new XrRenderModelAssetPropertiesEXT
						{
							type = XrStructureType.XR_TYPE_RENDER_MODEL_ASSET_PROPERTIES_EXT,
							nodePropertyCount = (uint)nodeProperties.Length,
							nodeProperties = nodes
						};
						CheckXRCall(xrGetRenderModelAssetPropertiesEXT(asset, &propertiesInfo, &properties));
						for (int i = 0; i < names.Length; ++i)
							names[i] = Marshal.PtrToStringUTF8((nint)nodes[i].uniqueName) ?? string.Empty;
					}

					// Keep the managed data across model changes and session restarts.
					// The native asset handle is only needed while copying bytes/names.
					renderModelCache.Add(model.CacheId, new RenderModelGLB { data = bytes, animatedNodeNames = names });
					return true;
				}
				finally
				{
					CheckXRCall(xrDestroyRenderModelAssetEXT(asset));
				}
			}
		}

		private unsafe TrackedControllerModel CreateControllerModel(XrRenderModelIdEXT id)
		{
			var createInfo = new XrRenderModelCreateInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_CREATE_INFO_EXT, renderModelId = id };
			XrRenderModelEXT handle = default;
			XrSpace space = default;
			CheckXRCall(xrCreateRenderModelEXT(session, &createInfo, &handle));
			try
			{
				var getInfo = new XrRenderModelPropertiesGetInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_PROPERTIES_GET_INFO_EXT };
				var properties = new XrRenderModelPropertiesEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_PROPERTIES_EXT };
				CheckXRCall(xrGetRenderModelPropertiesEXT(handle, &getInfo, &properties));
				var spaceInfo = new XrRenderModelSpaceCreateInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_SPACE_CREATE_INFO_EXT, renderModel = handle };
				CheckXRCall(xrCreateRenderModelSpaceEXT(session, &spaceInfo, &space));
				return new TrackedControllerModel
				{
					Model = handle, Space = space, CacheUuid = properties.cacheId,
					CacheId = UuidToString(properties.cacheId),
					NodeStates = new XrRenderModelNodeStateEXT[checked((int)properties.animatableNodeCount)]
				};
			}
			catch
			{
				if (space.Handle != 0) xrDestroySpace(space);
				xrDestroyRenderModelEXT(handle);
				throw;
			}
		}

		private void DestroyControllerModel(TrackedControllerModel model)
		{
			model.Tracked = false;
			CheckXRCall(xrDestroySpace(model.Space));
			CheckXRCall(xrDestroyRenderModelEXT(model.Model));
		}

		private unsafe void LoadControllerModels()
		{
			// Only called after xrSyncActions on the game thread. Events merely set
			// a dirty flag, so model handles and GPU assets never change mid-eye pair.
			try
			{
				var info = new XrInteractionRenderModelIdsEnumerateInfoEXT { type = XrStructureType.XR_TYPE_INTERACTION_RENDER_MODEL_IDS_ENUMERATE_INFO_EXT };
				uint count = 0;
				CheckXRCall(xrEnumerateInteractionRenderModelIdsEXT(session, &info, 0, &count, null));
				var ids = new XrRenderModelIdEXT[checked((int)count)];
				fixed (XrRenderModelIdEXT* pointer = ids)
					CheckXRCall(xrEnumerateInteractionRenderModelIdsEXT(session, &info, (uint)ids.Length, &count, pointer));
				var active = ids.Take(checked((int)count)).Select(id => id.Handle).ToHashSet();
				foreach (ulong removed in controllerModels.Keys.Where(id => !active.Contains(id)).ToArray())
				{
					DestroyControllerModel(controllerModels[removed]);
					controllerModels.Remove(removed);
				}
				foreach (var id in ids.Take(checked((int)count)))
				{
					if (!controllerModels.TryGetValue(id.Handle, out var model))
					{
						model = CreateControllerModel(id);
						controllerModels.Add(id.Handle, model);
					}
					if (!model.AssetReady && !model.AssetFailed)
					{
						try
						{
							model.AssetReady = CacheControllerModelAsset(model);
							if (!model.AssetReady) RequestControllerModelRefresh();
						}
						catch (Exception e)
						{
							model.AssetFailed = true;
							Logger.error($"Caching controller GLB {model.CacheId}: {e}");
						}
					}
				}
				controllerRefreshErrorReported = false;
			}
			catch (Exception e)
			{
				RequestControllerModelRefresh();
				if (!controllerRefreshErrorReported) Logger.error($"Refreshing controller models: {e}");
				controllerRefreshErrorReported = true;
			}
		}

		private unsafe void UpdateControllerModels(long displayTime)
		{
			if (Interlocked.Exchange(ref controllerModelsDirty, 0) != 0)
				LoadControllerModels();

			foreach (var model in controllerModels.Values)
			{
				model.Tracked = false;
				try
				{
					// Subaction path order has no meaning, and one model may serve both
					// hands. Associations may change on every xrSyncActions call.
					var pathInfo = new XrInteractionRenderModelSubactionPathInfoEXT { type = XrStructureType.XR_TYPE_INTERACTION_RENDER_MODEL_SUBACTION_PATH_INFO_EXT };
					uint count = 0;
					CheckXRCall(xrEnumerateRenderModelSubactionPathsEXT(model.Model, &pathInfo, 0, &count, null));
					var paths = new XrPath[checked((int)count)];
					fixed (XrPath* pointer = paths)
						CheckXRCall(xrEnumerateRenderModelSubactionPathsEXT(model.Model, &pathInfo, (uint)paths.Length, &count, pointer));
					ControllerHands hands = ControllerHands.None;
					foreach (var path in paths.Take(checked((int)count)))
					{
						if (path == handPaths[0]) hands |= ControllerHands.Left;
						if (path == handPaths[1]) hands |= ControllerHands.Right;
					}
					if (hands != model.Hands)
						Logger.message($"Controller model {model.CacheId}: {hands}");
					model.Hands = hands;
					if (hands == ControllerHands.None || !model.AssetReady) continue;

					var location = new XrSpaceLocation { type = XrStructureType.XR_TYPE_SPACE_LOCATION };
					CheckXRCall(xrLocateSpace(model.Space, applicationLocalSpace, displayTime, &location));
					const XrSpaceLocationFlags required = XrSpaceLocationFlags.XR_SPACE_LOCATION_POSITION_VALID_BIT |
						XrSpaceLocationFlags.XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XrSpaceLocationFlags.XR_SPACE_LOCATION_POSITION_TRACKED_BIT |
						XrSpaceLocationFlags.XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
					if ((location.locationFlags & (ulong)required) != (ulong)required) continue;
					if (model.NodeStates.Length > 0)
					{
						var getInfo = new XrRenderModelStateGetInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_STATE_GET_INFO_EXT, displayTime = displayTime };
						fixed (XrRenderModelNodeStateEXT* nodes = model.NodeStates)
						{
							var state = new XrRenderModelStateEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_STATE_EXT, nodeStateCount = (uint)model.NodeStates.Length, nodeStates = nodes };
							CheckXRCall(xrGetRenderModelStateEXT(model.Model, &getInfo, &state));
						}
					}
					model.Pose = location.pose;
					model.Tracked = true;
					model.ReportedError = false;
				}
				catch (Exception e)
				{
					if (!model.ReportedError) Logger.error($"Tracking controller model {model.CacheId}: {e}");
					model.ReportedError = true;
				}
			}

			// This callback runs after the normal game submission. Upload only here,
			// never from the event thread or while recording either eye's scene pass.
			controllerScene.Prepare(this);
		}

		internal string[] GetControllerNodeNames(string cacheId)
		{
			lock (renderModelCacheLock) return renderModelCache[cacheId].animatedNodeNames;
		}

		internal void WaitForControllerUploads() => vkDevice?.WaitIdle();

		private void ClearControllerModels()
		{
			foreach (var model in controllerModels.Values) DestroyControllerModel(model);
			controllerModels.Clear();
			controllerScene.Clear();
			RequestControllerModelRefresh();
		}
	}
}
