using System.Runtime.InteropServices;
using Evergine.Bindings.OpenXR;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		private const string LeftHand = "/user/hand/left";
		private const string RightHand = "/user/hand/right";
		private static readonly HashSet<XrResult> syncAllowedResults = [XrResult.XR_SESSION_NOT_FOCUSED, XrResult.XR_SESSION_LOSS_PENDING];

		private readonly List<XrActionSet> actionSets = [];
		private XrActionSet trackingActions;
		private XrActionSet editorActions;
		private XrAction handPoseAction, handAimAction;
		private XrAction editorSelectAction, editorDepthAction;

		private readonly XrPath[] handPaths = new XrPath[2];
		private readonly XrSpace[] handActionSpaces = new XrSpace[2];
		private readonly XrSpace[] handAimActionSpaces = new XrSpace[2];
		private readonly XrPosef[] handGripPose = new XrPosef[2];
		private readonly bool[] handGripTracked = new bool[2];
		public XrPosef[] MostRecentHandPoses => handGripPose;

		internal readonly record struct HandAim(XrPosef Pose, bool Tracked);
		internal readonly record struct EditorHandInput(bool SelectActive, bool SelectDown, bool DepthActive, float Depth);
		private readonly HandAim[] handAims = new HandAim[2];
		private readonly EditorHandInput[] editorHandInputs = new EditorHandInput[2];
		internal HandAim GetHandAim(HandIndex hand) => handAims[(int)hand];
		internal EditorHandInput GetEditorHandInput(HandIndex hand) => editorHandInputs[(int)hand];

		private void ClearInputSamples()
		{
			Array.Clear(handAims);
			Array.Clear(editorHandInputs);
		}

		private void SetupActions()
		{
			handPaths[(int)HandIndex.Left] = xrPath(LeftHand);
			handPaths[(int)HandIndex.Right] = xrPath(RightHand);
			trackingActions = CreateActionSet("hands", "Hand tracking");
			editorActions = CreateActionSet("editor", "Vehicle editor");
			handPoseAction = CreateHandAction(trackingActions, "hand_pose", "Hand pose", XrActionType.XR_ACTION_TYPE_POSE_INPUT);
			handAimAction = CreateHandAction(trackingActions, "hand_aim", "Hand aim", XrActionType.XR_ACTION_TYPE_POSE_INPUT);
			editorSelectAction = CreateHandAction(editorActions, "select", "Select or grab", XrActionType.XR_ACTION_TYPE_BOOLEAN_INPUT);
			editorDepthAction = CreateHandAction(editorActions, "adjust_depth", "Adjust grab distance", XrActionType.XR_ACTION_TYPE_FLOAT_INPUT);

			// A suggestion supplies the complete binding table for a profile, across all sets.
			SuggestBindings("/interaction_profiles/oculus/touch_controller",
			[
				(handPoseAction, "/input/grip/pose", "/input/grip/pose"),
				(handAimAction, "/input/aim/pose", "/input/aim/pose"),
				(editorSelectAction, "/input/trigger/value", "/input/trigger/value"),
				(editorDepthAction, "/input/thumbstick/y", "/input/thumbstick/y")
			]);
			SuggestBindings("/interaction_profiles/khr/simple_controller",
			[
				(handPoseAction, "/input/grip/pose", "/input/grip/pose"),
				(handAimAction, "/input/aim/pose", "/input/aim/pose"),
				(editorSelectAction, "/input/select/click", "/input/select/click")
			]);
		}

		private unsafe XrActionSet CreateActionSet(string name, string localizedName)
		{
			var info = new XrActionSetCreateInfo { type = XrStructureType.XR_TYPE_ACTION_SET_CREATE_INFO };
			WriteStringToBuffer(name, info.actionSetName);
			WriteStringToBuffer(localizedName, info.localizedActionSetName);
			XrActionSet set;
			CheckXRCall(xrCreateActionSet(instance, &info, &set));
			actionSets.Add(set);
			return set;
		}

		private unsafe XrAction CreateHandAction(XrActionSet set, string name, string localizedName, XrActionType type)
		{
			var info = new XrActionCreateInfo
			{
				type = XrStructureType.XR_TYPE_ACTION_CREATE_INFO,
				actionType = type,
				countSubactionPaths = (uint)handPaths.Length
			};
			WriteStringToBuffer(name, info.actionName);
			WriteStringToBuffer(localizedName, info.localizedActionName);
			XrAction action;
			fixed (XrPath* paths = handPaths)
			{
				info.subactionPaths = paths;
				CheckXRCall(xrCreateAction(set, &info, &action));
			}
			return action;
		}

		private unsafe void SuggestBindings(string profile, ReadOnlySpan<(XrAction Action, string? Left, string? Right)> components)
		{
			var bindings = stackalloc XrActionSuggestedBinding[components.Length * handPaths.Length];
			uint count = 0;
			foreach (var (action, left, right) in components)
			{
				if (left != null) bindings[count++] = new() { action = action, binding = xrPath(LeftHand + left) };
				if (right != null) bindings[count++] = new() { action = action, binding = xrPath(RightHand + right) };
			}

			var info = new XrInteractionProfileSuggestedBinding
			{
				type = XrStructureType.XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING,
				interactionProfile = xrPath(profile),
				countSuggestedBindings = count,
				suggestedBindings = bindings
			};
			var result = xrSuggestInteractionProfileBindings(instance, &info);
			if (result == XrResult.XR_ERROR_PATH_UNSUPPORTED)
				Logger.warning($"OpenXR runtime did not accept suggested bindings for {profile}.");
			else
				CheckXRCall(result);
		}

		private unsafe void AttachActions()
		{
			// All action sets are attached once. A mode change only changes the sync list.
			fixed (XrActionSet* sets = CollectionsMarshal.AsSpan(actionSets))
			{
				var info = new XrSessionActionSetsAttachInfo
				{
					type = XrStructureType.XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO,
					countActionSets = (uint)actionSets.Count,
					actionSets = sets
				};
				CheckXRCall(xrAttachSessionActionSets(session, &info));
			}

			for (int i = 0; i < handPaths.Length; ++i)
			{
				handActionSpaces[i] = CreateHandActionSpace(handPoseAction, handPaths[i]);
				handAimActionSpaces[i] = CreateHandActionSpace(handAimAction, handPaths[i]);
			}
		}

		private unsafe XrSpace CreateHandActionSpace(XrAction action, XrPath hand)
		{
			var info = new XrActionSpaceCreateInfo
			{
				type = XrStructureType.XR_TYPE_ACTION_SPACE_CREATE_INFO, action = action, subactionPath = hand
			};
			info.poseInActionSpace.orientation.w = 1;
			XrSpace space;
			CheckXRCall(xrCreateActionSpace(session, &info, &space));
			return space;
		}

		private XrActionSet GetModeActionSet() => Program.EditorFlag ? editorActions : default;

		private unsafe void LogHandInteractionProfiles()
		{
			for (int i = 0; i < handPaths.Length; ++i)
			{
				var state = new XrInteractionProfileState { type = XrStructureType.XR_TYPE_INTERACTION_PROFILE_STATE };
				if (xrGetCurrentInteractionProfile(session, handPaths[i], &state) == XrResult.XR_SUCCESS)
				{
					string? profile = state.interactionProfile == default ? null : pathToString(state.interactionProfile);
					Logger.message($"OpenXR {(HandIndex)i} interaction profile is {profile ?? "unbound"}.");
				}
			}
		}

		private unsafe bool SyncActions(XrActionSet mode)
		{
			var sets = stackalloc XrActiveActionSet[2];
			sets[0] = new() { actionSet = trackingActions };
			sets[1] = new() { actionSet = mode };
			var info = new XrActionsSyncInfo
			{
				type = XrStructureType.XR_TYPE_ACTIONS_SYNC_INFO,
				activeActionSets = sets,
				countActiveActionSets = mode.Handle == 0 ? 1u : 2u
			};
			return CheckXRCall(xrSyncActions(session, &info), syncAllowedResults) == XrResult.XR_SUCCESS;
		}

		private void LocateActionSpaces(long displayTime)
		{
			Array.Clear(handGripTracked);
			HideControllerModels();
			var mode = GetModeActionSet();
			if (currentSessionState != XrSessionState.XR_SESSION_STATE_FOCUSED || !SyncActions(mode)) return;

			for (int i = 0; i < handPaths.Length; ++i)
			{
				handGripTracked[i] = TryLocateHandPose(handPoseAction, handActionSpaces[i], handPaths[i], displayTime, out handGripPose[i]);
				bool aimTracked = TryLocateHandPose(handAimAction, handAimActionSpaces[i], handPaths[i], displayTime, out var aimPose);
				handAims[i] = new(aimPose, aimTracked);
				if (mode == editorActions) editorHandInputs[i] = ReadEditorHandInput(handPaths[i]);
			}

			// Grip poses can drive bundled fallbacks even without model extensions.
			UpdateControllerModels(displayTime);
		}

		private unsafe EditorHandInput ReadEditorHandInput(XrPath hand)
		{
			var info = new XrActionStateGetInfo
			{
				type = XrStructureType.XR_TYPE_ACTION_STATE_GET_INFO, action = editorSelectAction, subactionPath = hand
			};
			var select = new XrActionStateBoolean { type = XrStructureType.XR_TYPE_ACTION_STATE_BOOLEAN };
			CheckXRCall(xrGetActionStateBoolean(session, &info, &select));
			info.action = editorDepthAction;
			var depth = new XrActionStateFloat { type = XrStructureType.XR_TYPE_ACTION_STATE_FLOAT };
			CheckXRCall(xrGetActionStateFloat(session, &info, &depth));
			return new(select.isActive, select.isActive && select.currentState, depth.isActive, depth.isActive ? depth.currentState : 0f);
		}

		private unsafe bool TryLocateHandPose(XrAction action, XrSpace space, XrPath hand, long displayTime, out XrPosef pose)
		{
			pose = default;
			var info = new XrActionStateGetInfo
			{
				type = XrStructureType.XR_TYPE_ACTION_STATE_GET_INFO, action = action, subactionPath = hand
			};
			var state = new XrActionStatePose { type = XrStructureType.XR_TYPE_ACTION_STATE_POSE };
			CheckXRCall(xrGetActionStatePose(session, &info, &state));
			if (!state.isActive) return false;

			var location = new XrSpaceLocation { type = XrStructureType.XR_TYPE_SPACE_LOCATION };
			CheckXRCall(xrLocateSpace(space, applicationLocalSpace, displayTime, &location));
			if (!IsControllerPoseTracked(location.locationFlags)) return false;
			pose = location.pose;
			return true;
		}
	}
}
