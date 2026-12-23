using Evergine.Bindings.OpenXR;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{
		public XrSessionState SessionState => currentSessionState;
		public bool IsSessionRunning => hasSessionBegan;
		private static readonly HashSet<XrResult> frameBeginAllowedResults = new() { XrResult.XR_FRAME_DISCARDED, XrResult.XR_SESSION_LOSS_PENDING };

		private void ResetSessionFrameState()
		{
			ResetRenderingStateTracking();
			Array.Clear(handGripTracked);
			ClearInputSamples();
			EditorInput.Reset();
			HideControllerModels();
		}

		private unsafe void HandleSessionStateChanged(XrEventDataSessionStateChanged change)
		{
			// Polling and lifecycle calls share the game thread. Ignore queued events
			// from a session destroyed by the UI; they must not affect a new session.
			if (session.Handle == 0 || change.session != session) return;
			var previous = currentSessionState;
			currentSessionState = change.state;
			Logger.message($"XR Session {session.Handle} changed state to {change.state}");
			if (change.state != XrSessionState.XR_SESSION_STATE_FOCUSED)
			{
				ClearInputSamples();
				EditorInput.Reset();
				HideControllerModels();
			}

			switch (change.state)
			{
				case XrSessionState.XR_SESSION_STATE_READY:
					if (hasSessionBegan) break;
					var beginInfo = new XrSessionBeginInfo
					{
						type = XrStructureType.XR_TYPE_SESSION_BEGIN_INFO,
						primaryViewConfigurationType = viewConfigurationType
					};
					CheckXRCall(xrBeginSession(session, &beginInfo));
					hasSessionBegan = true;
					ResetSessionFrameState();
					RequestControllerModelRefresh();
					Logger.message("XR session begun; starting a fresh stereo frame sequence.");
					break;

				case XrSessionState.XR_SESSION_STATE_STOPPING:
					// Removing a headset may legitimately stop its session. (e.g. Oculus runtime does that) Stop all
					// model worker calls before xrEndSession, but retain GPU/RAM assets.
					WaitForFbControllerLoad();
					ResetSessionFrameState();
					if (!hasSessionBegan) break;
					try { CheckXRCall(xrEndSession(session)); }
					finally { hasSessionBegan = false; }
					Logger.message("XR session ended; waiting for the runtime to become READY again.");
					break;

				case XrSessionState.XR_SESSION_STATE_FOCUSED:
					if (previous != change.state) RequestControllerModelRefresh();
					break;

				case XrSessionState.XR_SESSION_STATE_EXITING:
				case XrSessionState.XR_SESSION_STATE_LOSS_PENDING:
					// This is terminal for this session, unlike STOPPING -> IDLE -> READY.
					// Destroy only at this game-thread boundary, never from a poll worker.
					DestroySession();
					break;
			}
		}
	}
}
