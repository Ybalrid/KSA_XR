using Evergine.Bindings.OpenXR;
using System.Runtime.InteropServices;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		private sealed class ExtControllerModel : TrackedControllerModel
		{
			internal required XrRenderModelEXT Model;
			internal required XrSpace Space;
			internal required XrUuid CacheUuid;
			internal required XrRenderModelNodeStateEXT[] NativeNodeStates;
		}

		private readonly Dictionary<ulong, ExtControllerModel> controllerModels = new();
		private bool controllerRefreshErrorReported;

		private static unsafe string UuidToString(XrUuid uuid) =>
			Convert.ToHexString(new ReadOnlySpan<byte>(uuid.data, checked((int)XR_UUID_SIZE)));

		private unsafe bool CacheExtControllerModelAsset(ExtControllerModel model)
		{
			lock (renderModelCacheLock)
			{
				if (HasCachedControllerAsset(model.CacheId, model.NodeStates.Length)) return true;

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
					if (data.bufferCountOutput != bytes.Length) throw new InvalidDataException("Controller GLB size changed while loading.");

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
					CacheControllerAsset(model.CacheId, bytes, names);
					return true;
				}
				finally
				{
					CheckXRCall(xrDestroyRenderModelAssetEXT(asset));
				}
			}
		}

		private unsafe ExtControllerModel CreateExtControllerModel(XrRenderModelIdEXT id)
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
				return new ExtControllerModel
				{
					Model = handle, Space = space, CacheUuid = properties.cacheId,
					CacheId = $"ext:{UuidToString(properties.cacheId)}",
					NodeStates = new ControllerNodeState[checked((int)properties.animatableNodeCount)],
					NativeNodeStates = new XrRenderModelNodeStateEXT[checked((int)properties.animatableNodeCount)]
				};
			}
			catch
			{
				if (space.Handle != 0) xrDestroySpace(space);
				xrDestroyRenderModelEXT(handle);
				throw;
			}
		}

		private void DestroyExtControllerModel(ExtControllerModel model)
		{
			model.Tracked = false;
			CheckXRCall(xrDestroySpace(model.Space));
			CheckXRCall(xrDestroyRenderModelEXT(model.Model));
		}

		private unsafe void LoadExtControllerModels()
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
					DestroyExtControllerModel(controllerModels[removed]);
					controllerModels.Remove(removed);
				}
				foreach (var id in ids.Take(checked((int)count)))
				{
					if (!controllerModels.TryGetValue(id.Handle, out var model))
					{
						model = CreateExtControllerModel(id);
						controllerModels.Add(id.Handle, model);
					}
					if (!model.AssetReady && !model.AssetFailed)
					{
						try
						{
							model.AssetReady = CacheExtControllerModelAsset(model);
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

		private unsafe void UpdateExtControllerModels(long displayTime)
		{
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
					if (!IsControllerPoseTracked(location.locationFlags)) continue;
					if (model.NodeStates.Length > 0)
					{
						var getInfo = new XrRenderModelStateGetInfoEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_STATE_GET_INFO_EXT, displayTime = displayTime };
						fixed (XrRenderModelNodeStateEXT* nodes = model.NativeNodeStates)
						{
							var state = new XrRenderModelStateEXT { type = XrStructureType.XR_TYPE_RENDER_MODEL_STATE_EXT, nodeStateCount = (uint)model.NodeStates.Length, nodeStates = nodes };
							CheckXRCall(xrGetRenderModelStateEXT(model.Model, &getInfo, &state));
						}
						for (int i = 0; i < model.NodeStates.Length; ++i)
							model.NodeStates[i] = new ControllerNodeState { Pose = model.NativeNodeStates[i].nodePose, Visible = model.NativeNodeStates[i].isVisible };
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
		}

		private void ClearExtControllerModels()
		{
			foreach (var model in controllerModels.Values) DestroyExtControllerModel(model);
			controllerModels.Clear();
			controllerRefreshErrorReported = false;
		}
	}
}
