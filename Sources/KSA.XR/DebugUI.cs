using Brutal.ImGuiApi;
using Brutal.Numerics;
using HarmonyLib;
using KSA.XR.Runtime.Extensions;

namespace KSA.XR
{

	/// <summary>
	/// Patches Brutal's ImGui wrapper to insert code either at the begining or the end of an existing Menu
	/// </summary>
	/// <remarks>
	/// A registered callback might be called multiple times, if multiple menus are present.
	/// </remarks>
	internal class ImGuiMenuPatcher
	{

		/// <summary>
		/// Brutal does create a specicif ImGui Window just to hold a custom menubar. This flag will be true if we are between the Begin() and End() call for this window.
		/// </summary>
		static private bool IsInMenuBarWindow = false;
		
		/// <summary>
		/// Due to the fact that sub-menus exist, we need to store the list of menu names that have been open, so the EndMenu() hook can know which menu it is terminating
		/// </summary>
		static Stack<string> MenuNames = new Stack<string>();

		/// <summary>
		/// Actions that will be inserted in the begining of a menu. The key is the name of the menu, the Action is a `void function()` called just after BeginMenu("Name") returns true.
		/// </summary>
		static public Dictionary<string, Action> ActionAddedAtMenuBegin = new Dictionary<string, Action>();

		/// <summary>
		/// Actions that will be inserted at the end of a menu. The key is the name of the menu, the Action is a `void function()` that will be called just before EndMenu() runs for the chosen menu
		/// </summary>
		static public Dictionary<string, Action> ActionAddedAtMenuEnd = new Dictionary<string, Action>();

		[HarmonyPatch(typeof(Brutal.ImGuiApi.ImGui))]
		[HarmonyPatch("BeginMenu")]
		[HarmonyPatch(new[] { typeof(ImString), typeof(bool) })]
		internal static class ImGuiBeginMenuBarPatch
		{
			private static Action? callbackAfterBeginMenu = null;
			public static void Prefix(ImString __0, bool __1)
			{
				var menuName = (string)__0;
				MenuNames.Push(menuName);

				//We need to defer the calling of the found callback to the Postfix patch function. Store the reference to the action internally
				if (ActionAddedAtMenuBegin.TryGetValue(menuName, out Action? callback))
					callbackAfterBeginMenu = callback;
				else
					callbackAfterBeginMenu = null;
			}

			public static void Postfix(ref bool __result)
			{
				if (!__result) // Menu is not open, EndMenu will not be called. This is effectively a closed menu
					MenuNames.Pop(); // Manually removed from the stack, because ImGuiEndMenuBarPatch.Prefix() will not be called for us
				else if (callbackAfterBeginMenu != null)
					if(IsInMenuBarWindow)
						callbackAfterBeginMenu();
			}
		}


		//In case a menu callback should happen at the end of the current menu (found by poping it's name of the name stack) call it
		[HarmonyPatch(typeof(Brutal.ImGuiApi.ImGui))]
		[HarmonyPatch("EndMenu")]
		internal static class ImGuiEndMenuBarPatch
		{
			public static void Prefix()
			{
				if (MenuNames.TryPop(out string? MenuName))
					if (MenuName != null && ActionAddedAtMenuEnd.TryGetValue(MenuName, out Action? callback))
						if(IsInMenuBarWindow)
							callback();
			}
		}

		//Note: There are multiple overloads of this method.
		//But the one that interest us is only this one
		[HarmonyPatch(typeof(Brutal.ImGuiApi.ImGui))]
		[HarmonyPatch("Begin")]
		[HarmonyPatch(new[] { typeof(ImString), typeof(ImGuiWindowFlags) })]
		internal static class ImGuiBeginPatch
		{
			public static void Prefix(ImString __0, ImGuiWindowFlags __1)
			{
				string name = (string)__0;
				IsInMenuBarWindow = name == "Menu Bar";
			}
		}
	}

	public class DebugUI
	{
		public DebugUI()
		{
			Logger.message("Initialize Debug UI");

			ImGuiMenuPatcher.ActionAddedAtMenuEnd.Add("View", () =>
			{
				ImGui.Separator();
				ImGui.MenuItem("OpenXR Debug Window", "", ref windowOpen);
			});
		}

		public bool DisableSymetricFOV = false;
		bool XrSessionStarted = false;
		float renderBufferResoltuionScale = 1f;

		private bool windowOpen = true;

		public void DrawWindow(double dt)
		{
			if (!windowOpen) {
				return;
			}

			if (ImGui.Begin("KSA_XR", ref windowOpen))
			{
				ImGui.TextDisabled("You can close this window and re-open it from the View menu");

				var xr = ModInit.openxr;
				if (xr != null && xr.Instance.Handle != 0)
				{
					// The UI tracks resource ownership, not whether the runtime is paused.
					XrSessionStarted = xr.Session.Handle != 0;
					
					var runtimeName = xr.RuntimeName != null ? xr.RuntimeName : "Unknown";
					var systemName = xr.SystemName != null ? xr.SystemName : "Unknown";

					ImGui.Text($"OpenXR Runtime {runtimeName}");
					ImGui.Text($"OpenXR System {systemName}");
					ImGui.Text($"System's viewconfig type {xr.ViewConfigurationType}");

					if (!XrSessionStarted)
					{
						if (ImGui.Button("Start XrSession"))
							XrSessionStarted = xr.CreateSesionAndAllocateSwapchains(renderBufferResoltuionScale);

						ImGui.DragFloat("XR Resolution Scaler", ref renderBufferResoltuionScale, 0.01f, 0.5f, 2f);
						if (ImGui.Button("Reset Scale"))
							renderBufferResoltuionScale = 1;

						for (int eye = 0; eye < xr.EyeViewConfigurations.Length; ++eye)
						{
							var config = xr.EyeViewConfigurations[eye];
							uint width = (uint)(config.recommendedImageRectWidth * renderBufferResoltuionScale);
							uint height = (uint)(config.recommendedImageRectHeight * renderBufferResoltuionScale);
							ImGui.Text($"{(OpenXR.EyeIndex)eye} eye resolution: {width}x{height}");
						}

						ImGui.Text($"Secondary camera slots available: {ViewportRegistry.AvailableSecondaryCount} (XR uses 2)");
					}
					
					if(XrSessionStarted)
					{
						if (ImGui.Button("End XrSession"))
						{
							xr.DestroySession();
							XrSessionStarted = false;
						}

						var yellowColor = new float4(1F, 1F, 0F, 1F);
						ImGui.TextColored(yellowColor, $"XrSession {xr.Session.Handle}");
						ImGui.Text($"Session state: {xr.SessionState}; running: {xr.IsSessionRunning}");

						for (int i = 0; i < 2; ++i)
						{
							var pose = xr.MostRecentEyeViewPoses[i];
							if (xr.GetEyeViewport(i) is { } viewport)
								ImGui.Text($"{(OpenXR.EyeIndex)i} viewport: slot {viewport.ShaderSlot}, {viewport.Size.X}x{viewport.Size.Y}");
							ImGui.Text($"{(OpenXR.EyeIndex)i} eye view pose in LOCAL space:");
							ImGui.Text($"Pos{pose.position.ToString("f5")}");
							ImGui.Text($"Rot{pose.orientation.ToString("f5")}");
						}

						for (int i = 0; i < 2; ++i)
						{
							var pose = xr.MostRecentHandPoses[i];
							var hand = (OpenXR.HandIndex)i;
							ImGui.Text($"{hand} grip pose in LOCAL space:");
							ImGui.Text($"Pos{pose.position.ToString("f5")}");
							ImGui.Text($"Rot{pose.orientation.ToString("f5")}");
							var aim = xr.GetHandAim(hand);
							ImGui.Text(aim.Tracked ? $"Aim rot{aim.Pose.orientation.ToString("f5")}" : "Aim unavailable");
							if (Program.EditorFlag)
							{
								var editor = xr.GetEditorHandInput(hand);
								ImGui.Text(editor.SelectActive ? (editor.SelectDown ? "Select pressed" : "Select released") : "Select inactive");
								ImGui.Text(editor.DepthActive ? $"Grab distance input {editor.Depth:F2}" : "Grab distance input inactive");
								if (aim.Tracked && xr.EditorInput.GetPartDistance(hand) is double distance)
									ImGui.Text(xr.EditorInput.Parts.HoldingHand == hand ? $"Part held at {distance:F2} m" : $"Part hit at {distance:F2} m");
								else if (aim.Tracked && xr.EditorPanes?.GetPointerHit(xr, hand) is { } hit)
									ImGui.Text($"Editor pane hit {hit.X:F1}, {hit.Y:F1}");
							}
						}

						ImGui.Checkbox("Force runtime FoV using cropped eye images", ref DisableSymetricFOV);
					}
				}
				else
				{
					ImGui.Text("OpenXR did not initialize.");
					ImGui.Text("The mod needs to interop with Vulkan initialization.");
					ImGui.Text("Please check the log for errors about your OpenXR, make sure it is running, and restart the game.");
				}

				ImGui.Separator();
				if (RenderProfileCapture.IsCapturing)
				{
					if (ImGui.Button("Cancel render capture")) RenderProfileCapture.Cancel();
				}
				else if (ImGui.Button("Capture render timings")) RenderProfileCapture.Start(xr);
				if (RenderProfileCapture.Status is { } status) ImGui.TextWrapped(status);
			}
			ImGui.End();
		}
	}
}
