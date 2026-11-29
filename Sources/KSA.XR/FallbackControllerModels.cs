namespace KSA.XR
{
	public partial class OpenXR
	{
		private readonly TrackedControllerModel?[] fallbackControllerModels = new TrackedControllerModel?[2];

		private void UpdateFallbackControllerModels()
		{
			for (int hand = 0; hand < fallbackControllerModels.Length; ++hand)
			{
				var model = fallbackControllerModels[hand];
				if (model != null) model.Tracked = false;
				if (!handGripTracked[hand]) continue;
				var hands = hand == 0 ? ControllerHands.Left : ControllerHands.Right;
				if (RuntimeControllerModels.Any(runtime => runtime.Tracked && (runtime.Hands & hands) != 0 && controllerScene.IsAssetLoaded(runtime.CacheId)))
					continue;

				string side = hand == 0 ? "left" : "right";
				model ??= fallbackControllerModels[hand] = new TrackedControllerModel
				{
					CacheId = $"fallback:generic:{side}",
					Hands = hands
				};
				if (!model.AssetReady && !model.AssetFailed)
				{
					try
					{
						if (!HasCachedControllerAsset(model.CacheId, 0))
						{
							using var stream = typeof(OpenXR).Assembly.GetManifestResourceStream($"KSA.XR.Assets.GenericXRMotionController.{side}.glb")
								?? throw new FileNotFoundException($"Embedded {side} fallback controller GLB is missing.");
							using var bytes = new MemoryStream();
							stream.CopyTo(bytes);
							CacheControllerAsset(model.CacheId, bytes.ToArray(), []);
						}
						model.AssetReady = true;
					}
					catch (Exception e)
					{
						model.AssetFailed = true;
						Logger.error($"Loading {side} fallback controller GLB: {e}");
					}
				}
				// WebXR assets are authored at real-world scale around the grip origin.
				// Keep their hierarchy in its neutral pose and use the XR grip unchanged.
				model.Pose = handGripPose[hand];
				model.Tracked = model.AssetReady;
			}
		}
	}
}
