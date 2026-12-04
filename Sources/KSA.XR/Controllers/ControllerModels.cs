using System.Buffers.Binary;
using Brutal.VulkanApi;
using Evergine.Bindings.OpenXR;
using KSA.XR.Controllers;

namespace KSA.XR
{
	public partial class OpenXR
	{
		internal enum ControllerModelBackend { None, Ext, Fb }
		[Flags]
		internal enum ControllerHands { None = 0, Left = 1, Right = 2 }

		internal struct ControllerNodeState
		{
			internal XrPosef Pose;
			internal bool Visible;
		}

		// Only managed scene state crosses the backend boundary. Native model handles,
		// spaces, UUIDs and keys remain with the backend that owns them.
		internal class TrackedControllerModel
		{
			internal required string CacheId;
			internal ControllerNodeState[] NodeStates = [];
			internal ControllerHands Hands;
			internal XrPosef Pose;
			internal bool Tracked;
			internal bool AssetReady;
			internal bool AssetFailed;
			internal bool ReportedError;
		}

		private readonly XrControllerScene controllerScene = new();
		private ControllerModelBackend controllerModelBackend;
		private bool supportsFbRenderModels;
		private int controllerModelsDirty = 1;
		private IEnumerable<TrackedControllerModel> RuntimeControllerModels => controllerModelBackend switch
		{
			ControllerModelBackend.Ext => controllerModels.Values,
			ControllerModelBackend.Fb => fbControllerModels.OfType<FbControllerModel>(),
			_ => Enumerable.Empty<TrackedControllerModel>()
		};
		internal IEnumerable<TrackedControllerModel> ControllerModels => RuntimeControllerModels.Concat(fallbackControllerModels.OfType<TrackedControllerModel>());
		internal XrControllerScene ControllerScene => controllerScene;
		internal bool CanRenderControllers => hasSessionBegan && currentSessionState == XrSessionState.XR_SESSION_STATE_FOCUSED;

		internal static ControllerModelBackend SelectControllerModelBackend(bool extModels, bool extInteractionModels, bool fbModels) =>
			extModels && extInteractionModels ? ControllerModelBackend.Ext : fbModels ? ControllerModelBackend.Fb : ControllerModelBackend.None;

		private void RequestControllerModelRefresh() => Interlocked.Exchange(ref controllerModelsDirty, 1);

		private bool HasCachedControllerAsset(string cacheId, int nodeCount)
		{
			lock (renderModelCacheLock)
			{
				if (!renderModelCache.TryGetValue(cacheId, out var cached)) return false;
				if (cached.animatedNodeNames.Length != nodeCount)
					throw new InvalidDataException("Controller models sharing a cache key report different node counts.");
				return true;
			}
		}

		private void CacheControllerAsset(string cacheId, byte[] bytes, string[] nodeNames)
		{
			// All controller sources use GLBs, including their header and declared length.
			if (bytes.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x46546C67 ||
				BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != 2 ||
				BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) != bytes.Length)
				throw new InvalidDataException("Controller asset is not a complete glTF 2.0 GLB.");
			lock (renderModelCacheLock)
			{
				if (renderModelCache.TryGetValue(cacheId, out var cached))
				{
					if (!cached.animatedNodeNames.SequenceEqual(nodeNames) || !cached.data.AsSpan().SequenceEqual(bytes))
						throw new InvalidDataException("Controller assets sharing a cache key have different contents.");
					return;
				}
				// Retain bytes for lazy buffer reads, model changes and session restarts.
				renderModelCache.Add(cacheId, new RenderModelGLB { data = bytes, animatedNodeNames = nodeNames });
			}
		}

		internal string[] GetControllerNodeNames(string cacheId)
		{
			lock (renderModelCacheLock) return renderModelCache[cacheId].animatedNodeNames;
		}

		private static bool IsControllerPoseTracked(ulong flags)
		{
			const XrSpaceLocationFlags required = XrSpaceLocationFlags.XR_SPACE_LOCATION_POSITION_VALID_BIT |
				XrSpaceLocationFlags.XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XrSpaceLocationFlags.XR_SPACE_LOCATION_POSITION_TRACKED_BIT |
				XrSpaceLocationFlags.XR_SPACE_LOCATION_ORIENTATION_TRACKED_BIT;
			return (flags & (ulong)required) == (ulong)required;
		}

		private void HideControllerModels()
		{
			foreach (var model in ControllerModels) model.Tracked = false;
		}

		private void UpdateControllerModels(long displayTime)
		{
			bool refresh = Interlocked.Exchange(ref controllerModelsDirty, 0) != 0;
			switch (controllerModelBackend)
			{
				case ControllerModelBackend.Ext:
					if (refresh) LoadExtControllerModels();
					UpdateExtControllerModels(displayTime);
					break;
				case ControllerModelBackend.Fb:
					UpdateFbControllerModels(refresh);
					break;
			}
			// After the normal game submission, before either eye records its scene.
			// Worker completions and GPU uploads are published on this thread only.
			controllerScene.Prepare(this, RuntimeControllerModels);
			// Prefer a runtime model only after it can actually be drawn. This also
			// covers absent hands, pending downloads and assets the importer rejects.
			UpdateFallbackControllerModels();
			controllerScene.Prepare(this, fallbackControllerModels.OfType<TrackedControllerModel>());
		}

		internal void WaitForControllerUploads() => vkDevice?.WaitIdle();

		private void ClearControllerModels()
		{
			ClearFbControllerModels(); // Drain native loads before xrDestroySession.
			ClearExtControllerModels();
			Array.Clear(fallbackControllerModels);
			controllerScene.Clear();
			RequestControllerModelRefresh();
		}
	}
}
