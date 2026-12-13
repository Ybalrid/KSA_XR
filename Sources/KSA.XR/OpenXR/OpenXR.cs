using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Evergine.Bindings.OpenXR;
using System.Runtime.InteropServices;
using System.Text;
using static Evergine.Bindings.OpenXR.OpenXRNative;

namespace KSA.XR
{
	public partial class OpenXR
	{

		#region Feature Flags
		public class EnabledFeatures
		{
			bool canLoadControllerModel = false;
			bool canUseHandInteractions = false;

			public bool CanLoadControllerModels => canLoadControllerModel;
			public bool CanUseHandInteractions => canUseHandInteractions;

			public EnabledFeatures(bool controllerModels, bool handInteractions)
			{
				canLoadControllerModel = controllerModels;
				canUseHandInteractions = handInteractions;
			}

			public EnabledFeatures()
			{
			}
		}

		private EnabledFeatures features = new EnabledFeatures();
		public EnabledFeatures Features => features;

		#endregion

		#region RenderModel storage
		public struct RenderModelGLB
		{
			public byte[] data;
			public string[] animatedNodeNames;
		}

		// Keep lazy GLB reads synchronized with additions to the managed cache.
		private readonly object renderModelCacheLock = new object();
		private readonly Dictionary<string, RenderModelGLB> renderModelCache = new Dictionary<string, RenderModelGLB>();

		internal bool TryGetCachedControllerGlb(string cacheId, out byte[] data)
		{
			lock (renderModelCacheLock)
			{
				if (renderModelCache.TryGetValue(cacheId, out var model))
				{
					data = model.data;
					return true;
				}
			}

			data = Array.Empty<byte>();
			return false;
		}

		#endregion

		#region OpenXR Version Macros (ported from C to C#)
		static ulong XR_MAKE_VERSION(ulong major, ulong minor, ulong patch)
		{
			return ((((major) & 0xffff) << 48) | (((minor) & 0xffff) << 32) | ((patch) & 0xffffffff));
		}

		static ushort XR_VERSION_MAJOR(ulong version)
		{
			return (ushort)(((ulong)(version) >> 48) & 0xffff);
		}
		static ushort XR_VERSION_MINOR(ulong version)
		{
			return (ushort)(((ulong)(version) >> 32) & 0xffff);
		}
		static uint XR_VERSION_PATCH(ulong version)
		{
			return (uint)((ulong)(version) & 0xffffffff);
		}

		/// <summary>
		/// Packs the Kitten Space Agency version into a single unsigned integer value.
		///
		/// This format is required if we wish to push a version of the game towards
		/// the OpenXR runtime via the XrApplicationInfo structure.
		///
		/// KSA versionning scheme is a 4 number structure
		/// [Year].[Month].(Local Build Increment).[Git Revision Increment]
		///
		/// The game's version is effectively the [Git Revision Increment]. However
		/// it is nice to also have the time of release. The "Local Build Increment"
		/// seems to be effectively random as it depend on which RW build machine the
		/// build was from. We do not use it to represent the version of the game for 
		/// the OpenXR runtime.
		///
		/// This function packs these numbers into 32 bits in the folling layout (MSB to LSB)
		///
		/// YYYYYYYYMMMMRRRRRRRRRRRRRRRRRRRR
		///
		/// The Year is only encoed on 8 bits, using 0 as year 2000.
		/// The Month is encoed onto 4 bits.
		/// The Revision number occupies the remaining 20 bits.
		///
		/// </summary>
		/// <param name="year">The major version component. Must be in the range 2000 to 2255, inclusive.</param>
		/// <param name="month">The minor version component. Must be in the range 0 to 15, inclusive.</param>
		/// <param name="revisionIncrement">The patch version component. Must be in the range 0 to 1,048,575, inclusive.</param>
		/// <returns>An unsigned integer that represents the packed version, combining the major, minor, and patch components.</returns>
		/// <exception cref="ArgumentOutOfRangeException">Thrown when the value of <paramref name="year"/> is less than 2000 or greater than 2255, <paramref
		/// name="month"/> is less than 0 or greater than 15, or <paramref name="revisionIncrement"/> is less than 0 or greater than
		/// 1,048,575.</exception>
		static uint PackVersion(int year, int month, int revisionIncrement)
		{
			year -= 2000; //We offset the year by 2000, which is reasonable as the first pre-alpha of KSA was publically available in 2025 only.
			ArgumentOutOfRangeException.ThrowIfGreaterThan(year, 0xFF); //2000 to 2255
			ArgumentOutOfRangeException.ThrowIfGreaterThan(month, 0xF); // 0..15, of course in pracice it's >=1 and <= 12
			ArgumentOutOfRangeException.ThrowIfGreaterThan(revisionIncrement, 0xFFFFF); // 0..1048575

			return ((uint)year << 24) | ((uint)month << 20) | (uint)revisionIncrement;
		}


		#endregion

		#region Vulkan inputs from Brutal
		private uint VK_VERSION_MAJOR(VulkanHelpers.Api version)
		{
			return (uint)(version) >> 22;
		}

		private uint VK_VERSION_MINOR(VulkanHelpers.Api version)
		{
			return ((uint)(version) >> 12) & 0x3FF;
		}

		private uint VK_VERSION_PATCH(VulkanHelpers.Api version)
		{
			return (uint)(version) & 0xFFF;
		}

		private XrGraphicsBindingVulkanKHR vulkanContextInfo;
		VulkanHelpers.Api vulkanApiVersion;
		ulong vulkanOpenXRVersion;

		/// <summary>
		/// Sets the Vulkan API version to be used and verifies its compliance with the OpenXR runtime requirements.
		/// </summary>
		/// <remarks>
		/// This method **must** be called before the OpenXR session is created.
		/// This method checks the minimum and maximum Vulkan API versions supported by the OpenXR runtime
		/// and logs warnings if the declared version is outside these bounds. It is essential to ensure that the Vulkan
		/// version is compliant with the runtime's requirements to avoid potential compatibility issues.</remarks>
		/// <param name="version">The Vulkan API version to declare for use. Obtain it from the KSADeviceContext initialization</param>
		public void DeclareUsedVulkanVersion(VulkanHelpers.Api version)
		{
			vulkanApiVersion = version;

			Logger.message($"Vulkan {VK_VERSION_MAJOR(version)}.{VK_VERSION_MINOR(version)}.{VK_VERSION_PATCH(version)}");
			vulkanOpenXRVersion = XR_MAKE_VERSION(VK_VERSION_MAJOR(version), VK_VERSION_MINOR(version), VK_VERSION_PATCH(version));

			//We should check the Vulkan version in use, strictly speaking.
			var graphicsRequirements = new XrGraphicsRequirementsVulkanKHR();
			graphicsRequirements.type = XrStructureType.XR_TYPE_GRAPHICS_REQUIREMENTS_VULKAN_KHR;

			if (instance.Handle == 0)
				return;

			unsafe 
			{
				var allowedErrors = new HashSet<XrResult>
				{
					XrResult.XR_ERROR_SYSTEM_INVALID
				};

				var status = CheckXRCall(xrGetVulkanGraphicsRequirementsKHR(instance, systemId, &graphicsRequirements), allowedErrors); 

				if(status != XrResult.XR_SUCCESS)
				{
					Logger.error($"Failed to obtain OpenXR runtime graphics requirement : {status}");
					if(status == XrResult.XR_ERROR_SYSTEM_INVALID)
					{
						Logger.error("System ID is invalid. Need to make sure the HMD form factor was available.");
						Logger.error("We are not going to pursue checking the required Vulkan version now.");
						return;
					}
				}
			}
			Logger.message($"Runtime requires vulkan minimum version {XR_VERSION_MAJOR(graphicsRequirements.minApiVersionSupported)}.{XR_VERSION_MINOR(graphicsRequirements.minApiVersionSupported)}.{XR_VERSION_PATCH(graphicsRequirements.minApiVersionSupported)}");
			Logger.message($"Runtime requires vulkan maximum version {XR_VERSION_MAJOR(graphicsRequirements.maxApiVersionSupported)}.{XR_VERSION_MINOR(graphicsRequirements.maxApiVersionSupported)}.{XR_VERSION_PATCH(graphicsRequirements.maxApiVersionSupported)}");

			if (vulkanOpenXRVersion >= graphicsRequirements.minApiVersionSupported)
				Logger.message("The requested version is compliant with the minimal version supported.");
			else
				Logger.error("The Vulkan version requested by the engine is inferior to the minimal version required by the OpenXR runtime.");

			if (vulkanOpenXRVersion > graphicsRequirements.maxApiVersionSupported)
			{
				Logger.warning("The Vulkan version requested by BRUTAL is above the maximum required version by the OpenXR runtime.");
				Logger.warning("Per OpenXR 1.0 specification §12.20 `XR_KHR_vulkan_enable`:");
				Logger.warning(" maximum Vulkan Instance API version that the runtime has been tested on and is known to support.", "OpenXR SPEC");
				Logger.warning(" Newer Vulkan Instance API versions might work if they are compatible.", "OpenXR SPEC");
				Logger.warning($"We proceed assuming version {VK_VERSION_MAJOR(version)}.{VK_VERSION_MINOR(version)} is compatible with Vulkan {XR_VERSION_MAJOR(graphicsRequirements.maxApiVersionSupported)}.{XR_VERSION_MINOR(graphicsRequirements.maxApiVersionSupported)}");
			}
		}

		public void SetVulkanBinding(XrGraphicsBindingVulkanKHR vulkanContext)
		{
			vulkanContextInfo = vulkanContext;
		}

		public void SetBrutalVulkan(Brutal.VulkanApi.Device device, Brutal.VulkanApi.Instance instance, Brutal.VulkanApi.Queue queue)
		{
			vkInstance = instance;
			vkDevice = device;
			vkQueue = queue;
		}

		#endregion

		#region C string manipulation
		/// <summary>
		/// Allows printing C strings
		/// </summary>
		/// <param name="ptr">A pointer to a null terminated string</param>
		/// <returns>A string, or null</returns>
		private static unsafe string? PtrToString(byte* ptr)
		{
			return Marshal.PtrToStringUTF8((IntPtr)(ptr));
		}

		static unsafe void WriteStringToBuffer(string str, byte* buffer, int buffLen = 128)
		{
			int len = buffLen - 1 < str.Length ? buffLen : str.Length;
			for (int i = 0; i < len; ++i)
				buffer[i] = (byte)str[i];
			buffer[len] = 0;
		}
		#endregion

		#region Extension loading support 
		/// <summary>
		/// Allocates and initializes an array of pointers to byte buffers, each containing a C string extension name from the input list.
		/// </summary>
		/// <remarks>Each extension string is allocated a buffer of up to 128 bytes. The caller is responsible for
		/// freeing the allocated memory to prevent memory leaks.</remarks>
		/// <param name="extensions">A list of file extension strings to convert into a pointer to an array of C stirngs. The list must contain at least one element.</param>
		/// <returns>A pointer to an array of byte pointers, where each pointer references a buffer containing an extension name string
		/// Returns null if the input list is empty.</returns>
		private unsafe byte** BuildExtensionListPointer(List<string> extensions)
		{
			if (extensions.Count == 0)
				return null;

			var ptrArray = (byte**)Marshal.AllocHGlobal(sizeof(byte*) * extensions.Count);
			//The maximum len of a extension string is 128
			for (int i = 0; i < extensions.Count; ++i)
			{
				ptrArray[i] = (byte*)Marshal.AllocHGlobal(128);
				WriteStringToBuffer(extensions[i], ptrArray[i]);
			}

			return ptrArray;
		}

		/// <summary>
		/// Frees unmanaged memory allocated for an array of string pointers, including each individual string and the array
		/// itself.
		/// </summary>
		/// <remarks>Use this method to release memory previously allocated for a list of unmanaged strings,
		/// preventing memory leaks. This is required to clear the memeory from BuildExtensionListPointer
		///</remarks>
		/// <param name="stringListPointers">A pointer to an array of unmanaged memory addresses, each representing a string to be freed.</param>
		/// <param name="arrayLen">The number of string pointers in the array to be freed.</param>
		private unsafe void FreeExtensionListPointer(byte** stringListPointers, int arrayLen)
		{
			for (int i = 0; i < arrayLen; ++i)
				Marshal.FreeHGlobal((IntPtr)stringListPointers[i]);

			Marshal.FreeHGlobal((IntPtr)stringListPointers);
		}

		static List<string> mandatoryOpenXRExtensions = new List<string>
			{
				XR_KHR_VULKAN_ENABLE_EXTENSION_NAME
			};

		static List<string> optionalOpenXRExtensions = new List<string>
			{
				XR_EXT_HAND_INTERACTION_EXTENSION_NAME,
				XR_EXT_UUID_EXTENSION_NAME,
				XR_EXT_RENDER_MODEL_EXTENSION_NAME,
				XR_EXT_INTERACTION_RENDER_MODEL_EXTENSION_NAME,
				XR_FB_RENDER_MODEL_EXTENSION_NAME,
				XR_KHR_GENERIC_CONTROLLER_EXTENSION_NAME,

				"XR_VALVE_frame_controller_interaction", // This extension is not yet published in the official xr.xml
			};


		Dictionary<string, bool> enabledOptionalExtensions = new Dictionary<string, bool>();
		List<string> runtimeAvailableOpenXRExtensions = new List<string>();

		/// <summary>
		/// Obtain the list of instance extensions available from the OpenXR runtime. This call will populate `runtimeAvailableOpenXRExtensions`.
		/// </summary>
		/// <exception cref="Exception">In case an invalid structure is returned by the runtime and an extension properites do not have a valid name.</exception>
		private unsafe void GetListOfAvailableExtensions()
		{
			runtimeAvailableOpenXRExtensions.Clear();

			//This is the usual 2 call idiom for obtaining data from OpenXR (or Vulkan). You'll see it elswhere here.
			//We need to have a flat byte buffer of count * sizeof(XrInstanceExtensionProperties).
			//Also in the C api, the size is represented by a uint32_t. Hence the cast to (int) in the allocation. Becuase C#.
			uint count = 0;
			CheckXRCall(xrEnumerateInstanceExtensionProperties(null, count, &count, null));
			var props = stackalloc XrExtensionProperties[(int)count];
			for (int i = 0; i < count; ++i)
				props[i].type = XrStructureType.XR_TYPE_EXTENSION_PROPERTIES;
			CheckXRCall(xrEnumerateInstanceExtensionProperties(null, count, &count, props));

			for (int i = 0; i < count; ++i)
			{
				var prop = props[i];
				var extName = Marshal.PtrToStringAnsi((IntPtr)prop.extensionName);
				if (extName == null)
					throw new Exception("exts must have name!");
				Logger.message($"\t- {extName} version {prop.extensionVersion}");
				runtimeAvailableOpenXRExtensions.Add(extName);
			}
		}
		#endregion

		#region OpenXR state
		public enum EyeIndex
		{
			Left = 0,
			Right = 1,
		};

		public enum HandIndex
		{
			Left = 0,
			Right = 1,
		};

		private XrInstance instance;
		public XrInstance Instance => instance;

		string? runtimeName;
		string? systemName;
		public string? RuntimeName => runtimeName;
		public string? SystemName => systemName;

		private XrSession session;
		public XrSession Session => session;

		private bool hasSessionBegan = false;
		private bool quitCompleted;
		XrSpace applicationLocalSpace;
		XrSystemId systemId = 0;
		XrViewConfigurationType viewConfigurationType;
		public XrViewConfigurationType ViewConfigurationType => viewConfigurationType;
		XrViewConfigurationView[] eyeViewConfigurations = new XrViewConfigurationView[2];
		bool mutableFov = false;
		public XrViewConfigurationView[] EyeViewConfigurations => eyeViewConfigurations;
		XrFovf[] symetricalEyeFov = new XrFovf[2];
		XrFovf[] submittedEyeFov = new XrFovf[2];
		public XrFovf[] SysmetricalEyeFov => symetricalEyeFov;

		XrEnvironmentBlendMode? blendModeToUse = null;

		List<VkFormat> compatibleSwapchainVulkanFormat = new List<VkFormat>();

		XrSwapchain[] eyeSwapchains = new XrSwapchain[2];
		List<XrSwapchainImageVulkanKHR>[] eyeSwapchainImages = new List<XrSwapchainImageVulkanKHR>[2];

		int2[] eyeRenderTargetSizes = new int2[2];
		XrPosef[] eyeViewPoses = new XrPosef[2];
		public XrPosef[] MostRecentEyeViewPoses => eyeViewPoses;
		XrView[] eyeViews = new XrView[2];
		public XrView[] EyeViews => eyeViews;

		long xrDisplayTime = 0;
		XrCompositionLayerProjectionView[] layerProjectionViews = new XrCompositionLayerProjectionView[2];

		XrPath[] handPaths = new XrPath[2];
		XrAction handPoseAction;
		XrAction handAimAction;
		XrAction uiSelectAction;
		XrActionSet actionSet;

		XrSpace[] handActionSpaces = new XrSpace[2];
		private readonly XrSpace[] handAimActionSpaces = new XrSpace[2];
		XrPosef[] handGripPose = new XrPosef[2];
		bool[] handGripTracked = new bool[2];

		public XrPosef[] MostRecentHandPoses => handGripPose;

		internal readonly record struct HandPointerState(XrPosef AimPose, bool AimTracked, bool SelectActive, bool SelectDown);
		private readonly HandPointerState[] handPointerStates = new HandPointerState[2];
		internal HandPointerState GetHandPointerState(HandIndex hand) => handPointerStates[(int)hand];
		private void ClearHandPointerStates() => Array.Clear(handPointerStates);

		#endregion

		#region OpenXR Debug Infrastructure
#pragma warning disable CS0169 // Disable unused field warning for OpenXR debug infrastructure. They are only used in debug mode in the eventualty you use the debug messenger extension
#pragma warning disable CS0414 // Disable unused field warning for OpenXR debug infrastructure. They are only used in debug mode in the eventualty you use the debug messenger extension
		bool useDebugMessenger = false;
		
		//We need to define a type that matches the function pointer type used in the C api here.
		[UnmanagedFunctionPointer(CallingConvention.StdCall)]
		public unsafe delegate XrBool32 DebugCallbackType(XrDebugUtilsMessageSeverityFlagsEXT severity, 
			XrDebugUtilsMessageTypeFlagsEXT type, 
			XrDebugUtilsMessengerCallbackDataEXT* data, 
			void* userData);

		private DebugCallbackType? DebugCallbackObj;
		private GCHandle DebugMessengerHandle;
		private IntPtr DebugMessengerPtr = IntPtr.Zero;

		/// <summary>
		/// Returns a printable string for the OpenXR message type bit.
		/// </summary>
		/// <param name="type">Bitflag retunred to the debug messenger</param>
		/// <returns>Message type string</returns>
		private static string MessageType(XrDebugUtilsMessageTypeFlagsEXT type)
		{
			switch (type)
			{
				case XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT:
					return "General";
				case XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT:
					return "Validation";
				case XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_PERFORMANCE_BIT_EXT:
					return "Performance";
				case XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_CONFORMANCE_BIT_EXT:
					return "Conformance";
			}

			return "Unkown";
		}

		/// <summary>
		/// Debug callback implementation, redirects the OpenXR debug messages to the KSA logger with appropriate severity levels.
		/// </summary>
		public static unsafe XrBool32 DebugCallback(XrDebugUtilsMessageSeverityFlagsEXT severity, 
			XrDebugUtilsMessageTypeFlagsEXT type,
			XrDebugUtilsMessengerCallbackDataEXT* data,
			void* userData)
		{
			string message = $"{PtrToString(data->message)} {PtrToString(data->messageId)} {PtrToString(data->functionName)}";

			//We just want to feed the error message towards the right kind of log depending on the severity bitflag
			if (((ulong)severity & (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT) != 0)
				Logger.error(message, $"OpenXR {MessageType(type)}");
			else if (((ulong)severity & (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT) != 0)
				Logger.warning(message, $"OpenXR {MessageType(type)}");
			else
				Logger.message(message, $"OpenXR {MessageType(type)}");
			
			return XR_FALSE;
		}

		XrDebugUtilsMessengerEXT DebugUtilsMessenger = new XrDebugUtilsMessengerEXT();

#pragma warning restore CS0169
#pragma warning restore CS0414
		#endregion

		#region Vulkan state
		VkCommandPool copyCommandPool;
		CommandBuffer copyCommandBuffer;
		VkFence copyFence;
		Brutal.VulkanApi.Instance? vkInstance;
		Brutal.VulkanApi.Device? vkDevice;
		Brutal.VulkanApi.Queue? vkQueue;
		#endregion

		/// <summary>
		/// Initializes a new instance of the OpenXR class and prepares the necessary components for OpenXR functionality.
		/// </summary>
		/// <remarks>This constructor attempts to create an OpenXR instance, retrieve the head-mounted display (HMD)
		/// system, and enumerate available views. If initialization fails, an error is logged. Ensure that the OpenXR
		/// runtime is properly installed and configured before creating an instance of this class.</remarks>
		public OpenXR()
		{
			try
			{
				CreateInstance();
				GetHMDSystem();
				EnumerateViews();
				CheckOptionalExtensionsEnablement();
				SetupActions();
			}
			catch (Exception e)
			{
				Logger.error("The first stage initialization of OpenXR failed.");
				Logger.error(e.ToString());
			}
		}

		/// <summary>
		/// Converts an OpenXR path string into an XrPath.
		/// </summary>
		/// <param name="str">The null-terminated OpenXR path string to convert.</param>
		/// <returns>The XrPath corresponding to the specified string.</returns>
		private unsafe XrPath xrPath(string str)
		{
			XrPath path;
			var strBytes = Encoding.ASCII.GetBytes(str + '\0');
			fixed (byte* strBytesPtr = strBytes)
				CheckXRCall(xrStringToPath(instance, strBytesPtr, &path));
			return path;
		}

		/// <summary>
		/// Converts an XrPath into a null-terminated OpenXR path string.
		/// </summary>
		/// <param name="path">The XrPath to convert.</param>
		/// <returns>The null-terminated OpenXR path string corresponding to the specified path.</returns>
		private unsafe string? pathToString(XrPath path)
		{
			uint buffSize = 0;
			CheckXRCall(xrPathToString(instance, path, buffSize, &buffSize, null));
			var buffer = stackalloc byte[(int)buffSize];
			CheckXRCall(xrPathToString(instance, path, buffSize, &buffSize, buffer));
			return PtrToString(buffer);
		}

		/// <summary>
		/// Attaches the action set and creates separate grip and aim spaces for each hand.
		/// </summary>
		private unsafe void AttachActions()
		{
			var sessionActionSetAttachInfo = new XrSessionActionSetsAttachInfo();
			sessionActionSetAttachInfo.type = XrStructureType.XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO;
			var actionSets = stackalloc XrActionSet[1];
			actionSets[0] = actionSet;
			sessionActionSetAttachInfo.countActionSets = 1;
			sessionActionSetAttachInfo.actionSets = actionSets;
			CheckXRCall(xrAttachSessionActionSets(session, &sessionActionSetAttachInfo));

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

		HashSet<XrResult> allowedSyncAtionReturnCodes = new HashSet<XrResult>
		{
			XrResult.XR_SESSION_NOT_FOCUSED
		};

		/// <summary>
		/// Synchronizes the active action set with the OpenXR session.
		/// </summary>
		/// <remarks>Logs a warning if the session is not focused.</remarks>
		/// <returns>true if synchronization succeeds; otherwise, false.</returns>
		private unsafe bool SyncActions()
		{
			var activeActionSet = new XrActiveActionSet();
			activeActionSet.actionSet = actionSet;

			var actionsSyncInfo = new XrActionsSyncInfo();
			actionsSyncInfo.type = XrStructureType.XR_TYPE_ACTIONS_SYNC_INFO;
			actionsSyncInfo.activeActionSets = &activeActionSet;
			actionsSyncInfo.countActiveActionSets = 1;
			var result = CheckXRCall(xrSyncActions(session, &actionsSyncInfo), allowedSyncAtionReturnCodes);
			if (result == XrResult.XR_SESSION_NOT_FOCUSED)
				Logger.warning("Attempting to sync action on unfocused session.");
			return result == XrResult.XR_SUCCESS;
		}

		/// <summary>
		/// Creates grip, aim and select actions with Simple Controller bindings for both hands.
		/// </summary>
		private unsafe void SetupActions()
		{
			const string left = "/user/hand/left";
			const string right = "/user/hand/right";
			handPaths[0] = xrPath(left);
			handPaths[1] = xrPath(right);

			var actionSet = new XrActionSet();
			var actionSetCreateInfo = new XrActionSetCreateInfo();
			actionSetCreateInfo.type = XrStructureType.XR_TYPE_ACTION_SET_CREATE_INFO;
			WriteStringToBuffer("hands", actionSetCreateInfo.actionSetName);
			WriteStringToBuffer("Hands", actionSetCreateInfo.localizedActionSetName);
			CheckXRCall(xrCreateActionSet(instance, &actionSetCreateInfo, &actionSet));
			this.actionSet = actionSet;

			handPoseAction = CreateHandAction("hand_pose", "Hand pose", XrActionType.XR_ACTION_TYPE_POSE_INPUT);
			handAimAction = CreateHandAction("hand_aim", "Hand aim", XrActionType.XR_ACTION_TYPE_POSE_INPUT);
			uiSelectAction = CreateHandAction("ui_select", "UI select", XrActionType.XR_ACTION_TYPE_BOOLEAN_INPUT);

			// The runtime or the user's bindings choose the physical control for select/click.
			Span<XrActionSuggestedBinding> bindings = stackalloc XrActionSuggestedBinding[]
			{
				new() { action = handPoseAction, binding = xrPath(left + "/input/grip/pose") },
				new() { action = handPoseAction, binding = xrPath(right + "/input/grip/pose") },
				new() { action = handAimAction, binding = xrPath(left + "/input/aim/pose") },
				new() { action = handAimAction, binding = xrPath(right + "/input/aim/pose") },
				new() { action = uiSelectAction, binding = xrPath(left + "/input/select/click") },
				new() { action = uiSelectAction, binding = xrPath(right + "/input/select/click") }
			};
			var suggested = new XrInteractionProfileSuggestedBinding
			{
				type = XrStructureType.XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING,
				interactionProfile = xrPath("/interaction_profiles/khr/simple_controller"),
				countSuggestedBindings = (uint)bindings.Length
			};
			fixed (XrActionSuggestedBinding* bindingPtr = bindings)
			{
				suggested.suggestedBindings = bindingPtr;
				CheckXRCall(xrSuggestInteractionProfileBindings(instance, &suggested));
			}
		}

		private unsafe XrAction CreateHandAction(string name, string localizedName, XrActionType type)
		{
			XrAction action;
			var actionCreateInfo = new XrActionCreateInfo();
			actionCreateInfo.type = XrStructureType.XR_TYPE_ACTION_CREATE_INFO;
			WriteStringToBuffer(name, actionCreateInfo.actionName);
			WriteStringToBuffer(localizedName, actionCreateInfo.localizedActionName);
			actionCreateInfo.countSubactionPaths = (uint)handPaths.Length;
			actionCreateInfo.actionType = type;
			fixed (XrPath* handPathsPtr = handPaths)
			{
				actionCreateInfo.subactionPaths = handPathsPtr;
				CheckXRCall(xrCreateAction(actionSet, &actionCreateInfo, &action));
			}
			return action;
		}

		/// <summary>
		/// Selects the controller model backend and initializes features based on the enabled optional extensions.
		/// </summary>
		private void CheckOptionalExtensionsEnablement()
		{
			bool hasHandInteraction = enabledOptionalExtensions[XR_EXT_HAND_INTERACTION_EXTENSION_NAME];
			controllerModelBackend = SelectControllerModelBackend(enabledOptionalExtensions[XR_EXT_RENDER_MODEL_EXTENSION_NAME],
				enabledOptionalExtensions[XR_EXT_INTERACTION_RENDER_MODEL_EXTENSION_NAME],
				enabledOptionalExtensions[XR_FB_RENDER_MODEL_EXTENSION_NAME] && supportsFbRenderModels);
			features = new EnabledFeatures(controllerModelBackend != ControllerModelBackend.None, hasHandInteraction);
			Logger.message($"Controller model backend: {controllerModelBackend}");
		}

		HashSet<XrResult> pollEventAllowedResults = new HashSet<XrResult>() { XrResult.XR_EVENT_UNAVAILABLE };

		XrSessionState currentSessionState;

		/// <summary>
		/// Processes all pending OpenXR events on the game thread.
		/// </summary>
		/// <remarks>Handles session state changes and requests controller model refreshes when interaction models or
		/// profiles change.</remarks>
		private unsafe void HandleAllPendingXREvents()
		{
			// Consume every transition in order on the game thread. A second polling
			// thread can race STOPPING/READY against a frame or session destruction.
			XrResult status = XrResult.XR_SUCCESS;
			do
			{
				var eventBuffer = new XrEventDataBuffer();
				eventBuffer.type = XrStructureType.XR_TYPE_EVENT_DATA_BUFFER;
				status = CheckXRCall(xrPollEvent(instance, &eventBuffer), pollEventAllowedResults);
				if (status == XrResult.XR_SUCCESS) switch (eventBuffer.type)
					{
						case XrStructureType.XR_TYPE_EVENT_DATA_SESSION_STATE_CHANGED:
							var sessionStateChanged = *(XrEventDataSessionStateChanged*)&eventBuffer;
							HandleSessionStateChanged(sessionStateChanged);
							break;

						case XrStructureType.XR_TYPE_EVENT_DATA_INTERACTION_RENDER_MODELS_CHANGED_EXT:
							var interactinRenderModelsChanged = *(XrEventDataInteractionRenderModelsChangedEXT*)&eventBuffer;
#if DEBUG
							Logger.message($"Interaction Render Models have changed.");
#endif
							RequestControllerModelRefresh();
							break;

						case XrStructureType.XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED:
							RequestControllerModelRefresh();
							break;

						default:
#if DEBUG
							Logger.warning($"XR Event of type {eventBuffer.type} currently unhandled");
#endif
							break;
					}
			} while (status == XrResult.XR_SUCCESS);
		}

		/// <summary>
		/// Installs the OpenXR debug utilities messenger and registers the debug callback.
		/// </summary>
		/// <remarks>Available only in debug builds and only when debug messenger support is enabled.</remarks>
		private unsafe void InstallDebugMessenger()
		{
#if DEBUG
			if (!useDebugMessenger)
				return;
			var DebugUtilMessengerCreateInfo = new XrDebugUtilsMessengerCreateInfoEXT();
			DebugUtilMessengerCreateInfo.type = XrStructureType.XR_TYPE_DEBUG_UTILS_MESSENGER_CREATE_INFO_EXT;

			DebugUtilMessengerCreateInfo.messageSeverities = (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_INFO_BIT_EXT
				| (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_VERBOSE_BIT_EXT //may want to comment this one
				| (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT
				| (ulong)XrDebugUtilsMessageSeverityFlagsEXT.XR_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT;
			DebugUtilMessengerCreateInfo.messageTypes = (ulong)XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT
				| (ulong)XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT
				| (ulong)XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_CONFORMANCE_BIT_EXT
				| (ulong)XrDebugUtilsMessageTypeFlagsEXT.XR_DEBUG_UTILS_MESSAGE_TYPE_CONFORMANCE_BIT_EXT;

			DebugCallbackObj = DebugCallback;
			DebugMessengerPtr = Marshal.GetFunctionPointerForDelegate(DebugCallbackObj);
			DebugMessengerHandle = GCHandle.Alloc(DebugCallbackObj);

			DebugUtilMessengerCreateInfo.userCallback = DebugMessengerPtr;

			var messenger = new XrDebugUtilsMessengerEXT();
			var result = xrCreateDebugUtilsMessengerEXT(instance, &DebugUtilMessengerCreateInfo, &messenger);
			if (result == XrResult.XR_SUCCESS)
				DebugUtilsMessenger = messenger;
			else
				Logger.warning($"xrCreateDebugUtilsMessengerEXT failed: {result}");
#endif
		}

		/// <summary>
		/// Computes a symmetric field of view that encompasses the horizontal and vertical fields of both eyes.
		/// </summary>
		/// <remarks>The result uses the maximum tangent-space angle for each axis.</remarks>
		/// <param name="leftEyeFov">The field of view for the left eye.</param>
		/// <param name="rightEyeFov">The field of view for the right eye.</param>
		/// <returns>The combined symmetric field of view.</returns>
		private XrFovf ComputeBothEyesSymetricalFov(XrFovf leftEyeFov, XrFovf rightEyeFov)
		{
			// Match old Oculus logic in tangent space:
			// combinedTanHalfFovHorizontal = max(LeftTan, RightTan)
			// combinedTanHalfFovVertical   = max(UpTan, DownTan)
			// OpenXR uses signed radians where left/down are negative.
			var leftTan = MathF.Max(
				MathF.Tan(-leftEyeFov.angleLeft),
				MathF.Tan(-rightEyeFov.angleLeft));
			var rightTan = MathF.Max(
				MathF.Tan(leftEyeFov.angleRight),
				MathF.Tan(rightEyeFov.angleRight));
			var downTan = MathF.Max(
				MathF.Tan(-leftEyeFov.angleDown),
				MathF.Tan(-rightEyeFov.angleDown));
			var upTan = MathF.Max(
				MathF.Tan(leftEyeFov.angleUp),
				MathF.Tan(rightEyeFov.angleUp));

			var horizontalTan = MathF.Max(leftTan, rightTan);
			var verticalTan = MathF.Max(upTan, downTan);

			XrFovf symmetricFov = new XrFovf();
			symmetricFov.angleLeft = -MathF.Atan(horizontalTan);
			symmetricFov.angleRight = MathF.Atan(horizontalTan);
			symmetricFov.angleDown = -MathF.Atan(verticalTan);
			symmetricFov.angleUp = MathF.Atan(verticalTan);
			return symmetricFov;
		}

		/// <summary>
		/// Enumerates the runtime view configurations and selects the supported blend mode.
		/// </summary>
		private unsafe void EnumerateViews()
		{
			uint viewConfigCount = 0;
			xrEnumerateViewConfigurations(instance, systemId, viewConfigCount, &viewConfigCount, null);
			var viewConfigurationTypes = stackalloc XrViewConfigurationType[(int)viewConfigCount];
			xrEnumerateViewConfigurations(instance, systemId, viewConfigCount, &viewConfigCount, viewConfigurationTypes);
			viewConfigurationType = viewConfigurationTypes[0];
			Logger.message($"View configuration type {viewConfigurationType}");

			XrViewConfigurationProperties viewConfigurationProperties = new XrViewConfigurationProperties();
			viewConfigurationProperties.type = XrStructureType.XR_TYPE_VIEW_CONFIGURATION_PROPERTIES;
			CheckXRCall(xrGetViewConfigurationProperties(instance, systemId, viewConfigurationType, &viewConfigurationProperties));

			// The game always renders a symmetric frustum. A fixed-FOV runtime
			// receives a crop matching its native frustum instead of that full image.
			mutableFov = viewConfigurationProperties.fovMutable;
			if (mutableFov)
				Logger.message("View configuration has mutable fov");
			else
				Logger.message("View configuration has fixed fov; symmetric eye renders will be cropped to the runtime fov.");

			uint viewConfigViewCount = 0;
			xrEnumerateViewConfigurationViews(instance, systemId, viewConfigurationType, viewConfigViewCount, &viewConfigViewCount, null);
			var viewConfigViews = stackalloc XrViewConfigurationView[(int)viewConfigViewCount];
			for (int i = 0; i < viewConfigViewCount; ++i)
				viewConfigViews[i].type = XrStructureType.XR_TYPE_VIEW_CONFIGURATION_VIEW;
			xrEnumerateViewConfigurationViews(instance, systemId, viewConfigurationType, viewConfigViewCount, &viewConfigViewCount, viewConfigViews);

			//Should assert that we have at least 2 views (should also check that primary type is stereo then)
			eyeViewConfigurations[0] = viewConfigViews[0];
			eyeViewConfigurations[1] = viewConfigViews[1];

			Logger.message($"The view configuration is comprised of {viewConfigViewCount} views:");
			for (int i = 0; i < viewConfigViewCount; ++i)
			{
				Logger.message($"\tView config view #{i}");
				Logger.message($"\t\t- Recommended Width {viewConfigViews[i].recommendedImageRectWidth}");
				Logger.message($"\t\t- Recommended Height {viewConfigViews[i].recommendedImageRectHeight}");
				Logger.message($"\t\t- Recommnaded Sample count {viewConfigViews[i].recommendedSwapchainSampleCount}");
			}

			//Enumerate environement blend modes, and make sure OPAQUE is supported, as we are a VR appication that take over the view of the user
			uint blendModeCount = 0;
			xrEnumerateEnvironmentBlendModes(instance, systemId, viewConfigurationType, blendModeCount, &blendModeCount, null);
			var envBlendModes = stackalloc XrEnvironmentBlendMode[(int)blendModeCount];
			xrEnumerateEnvironmentBlendModes(instance, systemId, viewConfigurationType, blendModeCount, &blendModeCount, envBlendModes);
			Logger.message("Supported Environement Blend Modes:");
			for (int i = 0; i < blendModeCount; ++i)
			{
				Logger.message($"\t- {envBlendModes[i]}");
				if (envBlendModes[i] == XrEnvironmentBlendMode.XR_ENVIRONMENT_BLEND_MODE_OPAQUE)
					blendModeToUse = envBlendModes[i];
			}

			if (blendModeToUse != null)
				Logger.message("Runtime supports opaque blend mode, this is the blend mode we will use.");
		}

		/// <summary>
		/// Creates and initializes a new OpenXR instance with the specified application information and enabled extensions.
		/// </summary>
		/// <remarks>This method configures the OpenXR instance with required and optional extensions based on the
		/// current application settings. Ensure that all necessary extensions are enabled before calling this method. If the
		/// instance creation fails, an exception is thrown.</remarks>
		/// <returns>A handle to the newly created OpenXR instance, which can be used for subsequent OpenXR API calls.</returns>
		private unsafe void CreateInstance()
		{
			XrInstance instance;
			WrangleOpenXRExtensions();

			var instanceCreateInfo = new XrInstanceCreateInfo();
			instanceCreateInfo.type = XrStructureType.XR_TYPE_INSTANCE_CREATE_INFO;

			// As a good citizen of OpenXR, we should declare the version of the application and engine. This is not required, but it is a good practice.
			// I **know** that "BRUTAL" is a framework, not an engine alright? :wink:
			// BRUTAL also, does not have an actual version nubmber as far as I can tell. However, BRUTAL is mostly a thin C# wrapper around Vulkan.
			// We are going to use the version of the BRUTAL assembly as the engine version, and the version of KSA.App assembly as the application version.
			var KSAversion = typeof(KSA.App).Assembly.GetName().Version;
			var BrutalVulkanVersion = typeof(Brutal.VulkanApi.Instance).Assembly.GetName().Version;

			//TODO we set tou use API 1.0.0 while we were still using a loader made only for OpenXR 1.0. We should evaluate the actual supported versions of OpenXR for the runtimes.
			// OpenXR 1.1 might have convenience features in its maintenance extensions that we might want to use. Currently, this is not important.
			instanceCreateInfo.applicationInfo.apiVersion = XR_MAKE_VERSION(1, 0, 0); //OPENXR_API_VERSION_1_0

			//I am kind of happy with the version number bit packing funciton I made for storignt this, you should look at it. It should support up to 2255.15.1048575. Since the 2nd term is the month, we should be good to go up until December 2255. I am not sure if we will be around that long, but hey, you never know. 
			if (KSAversion != null)
				instanceCreateInfo.applicationInfo.applicationVersion = PackVersion(KSAversion.Major, KSAversion.Minor, KSAversion.Revision);
			if (BrutalVulkanVersion != null)
				instanceCreateInfo.applicationInfo.engineVersion = PackVersion(BrutalVulkanVersion.Major, BrutalVulkanVersion.Minor, BrutalVulkanVersion.Revision);
			
			
			WriteStringToBuffer("BRUTAL", instanceCreateInfo.applicationInfo.engineName);
			WriteStringToBuffer("KittenSpaceAgency (KSA_XR mod)", instanceCreateInfo.applicationInfo.applicationName);

			var enabledExtensionsCS = new List<string>();
			//The following extensions MUST be available, and have been checked before:
			enabledExtensionsCS.Add(XR_KHR_VULKAN_ENABLE_EXTENSION_NAME);
#if DEBUG
			if (useDebugMessenger)
				enabledExtensionsCS.Add(XR_EXT_DEBUG_UTILS_EXTENSION_NAME);
#endif
			//These are optional, and stored as a <string, bool> Dictionary.
			//If the bool was flagged true, it is legal to enable it.
			foreach (var extension in enabledOptionalExtensions)
			{
				if (extension.Value)
					enabledExtensionsCS.Add(extension.Key);
			}

			instanceCreateInfo.enabledExtensionCount = (uint)enabledExtensionsCS.Count;
			instanceCreateInfo.enabledExtensionNames = BuildExtensionListPointer(enabledExtensionsCS);

			Logger.message("Attempt to create XrInstance with extensions:");
			foreach (string extensionName in enabledExtensionsCS)
				Logger.message($"\t- {extensionName}");

			var res = xrCreateInstance(&instanceCreateInfo, &instance);
			FreeExtensionListPointer(instanceCreateInfo.enabledExtensionNames, enabledExtensionsCS.Count);
			CheckXRCall(res);
			OpenXRNative.LoadFunctionPointers(instance);
			Logger.message($"Successfully created instance {instance.Handle} with all required and optional extensions");
			this.instance = instance;
			InstallDebugMessenger();

			var instanceProperties = new XrInstanceProperties();
			instanceProperties.type = XrStructureType.XR_TYPE_INSTANCE_PROPERTIES;
			CheckXRCall(xrGetInstanceProperties(instance, &instanceProperties));
			runtimeName = PtrToString(instanceProperties.runtimeName);
		}

		/// <summary>
		/// Initializes and verifies the availability of mandatory and optional OpenXR extensions required for the
		/// application.
		/// </summary>
		/// <remarks>This method checks for the presence of mandatory extensions and adds available optional
		/// extensions to the enabled list. It also conditionally checks for the debug messenger extension based on the build
		/// configuration.</remarks>
		private void WrangleOpenXRExtensions()
		{
			GetListOfAvailableExtensions();

			foreach (string extension in mandatoryOpenXRExtensions)
				CheckRequiredExtensionIsAvailable(extension);

			foreach (string extension in optionalOpenXRExtensions)
				enabledOptionalExtensions.Add(extension, CheckOptionalExtensionIsAvailable(extension));

			// Prefer the multivendor pair. Never mix native backends or fall back just
			// because one particular EXT asset is temporarily unavailable.
			if (enabledOptionalExtensions[XR_EXT_RENDER_MODEL_EXTENSION_NAME] && enabledOptionalExtensions[XR_EXT_INTERACTION_RENDER_MODEL_EXTENSION_NAME])
				enabledOptionalExtensions[XR_FB_RENDER_MODEL_EXTENSION_NAME] = false;

#if DEBUG //This extension lives outisde of the optional extension system, as it's enablement is guarded by build type, not runtime
			useDebugMessenger = CheckOptionalExtensionIsAvailable(XR_EXT_DEBUG_UTILS_EXTENSION_NAME);
#endif
		}

		/// <summary>
		/// Initializes and retrieves system information for the head-mounted display (HMD) XR system, including the system ID
		/// and system name.
		/// </summary>
		/// <remarks>This method must be called after the XR instance has been properly initialized. It updates the
		/// internal system ID and system name properties based on the current runtime's HMD system. If the XR runtime does
		/// not support an HMD form factor, this method may throw an exception from the underlying XR call.</remarks>
		private unsafe void GetHMDSystem()
		{
			XrSystemGetInfo systemGetInfo = new XrSystemGetInfo();
			systemGetInfo.type = XrStructureType.XR_TYPE_SYSTEM_GET_INFO;
			systemGetInfo.formFactor = XrFormFactor.XR_FORM_FACTOR_HEAD_MOUNTED_DISPLAY;
			XrSystemId systemId;
			CheckXRCall(xrGetSystem(instance, &systemGetInfo, &systemId));

			Logger.message($"Found an HMD Formfactor XR System on runtime (ID = {systemId.Handle})");
			this.systemId = systemId;

			var systemProperties = new XrSystemProperties();
			systemProperties.type = XrStructureType.XR_TYPE_SYSTEM_PROPERTIES;
			var renderModelProperties = new XrSystemRenderModelPropertiesFB { type = XrStructureType.XR_TYPE_SYSTEM_RENDER_MODEL_PROPERTIES_FB };
			if (enabledOptionalExtensions[XR_FB_RENDER_MODEL_EXTENSION_NAME]) systemProperties.next = &renderModelProperties;
			CheckXRCall(xrGetSystemProperties(instance, systemId, &systemProperties));
			supportsFbRenderModels = renderModelProperties.supportsRenderModelLoading;

			Logger.message($"System Name: {PtrToString(systemProperties.systemName)}");
			systemName = PtrToString(systemProperties.systemName);
		}

		/// <summary>
		/// Initializes an OpenXR session and allocates Vulkan swapchains for each eye, configuring rendering resources based
		/// on the specified pixel scale.
		/// </summary>
		/// <remarks>This method sets up the OpenXR session and allocates all necessary Vulkan resources for stereo
		/// rendering. It must be called after the Vulkan instance, device, and queue are set, and after the OpenXR instance
		/// is initialized. If any required resource is missing or initialization fails, the method logs an error and returns
		/// false. The method is not thread-safe and should be called from the main thread or during initialization.</remarks>
		/// <param name="pixelScale">The scaling factor applied to the recommended image size for each eye's render target. Must be greater than 0. A
		/// value of 1 uses the recommended size; values greater or less than 1 increase or decrease the render target
		/// resolution, respectively.</param>
		/// <returns>true if the session and swapchains are successfully created and allocated; otherwise, false.</returns>
		public bool CreateSesionAndAllocateSwapchains(float pixelScale = 1f)
		{
			if (session.Handle != 0) return false;
			try
			{
				if (!float.IsFinite(pixelScale) || pixelScale <= 0f)
					throw new ArgumentOutOfRangeException(nameof(pixelScale));
				if (vkInstance == null)
					throw new Exception("Vulkan Instance not set");
				if (vkDevice == null)
					throw new Exception("Vulkan Device not set");
				if (vkQueue == null)
					throw new Exception("Vulkan Queue not set");

				if (instance.Handle == 0)
					throw new Exception("OpenXR instance not initialized");

				var renderer = Program.GetRenderer();
				var graphicsBinding = vulkanContextInfo;
				if (renderer.Graphics.VkHandle != vkQueue.VkHandle ||
					graphicsBinding.queueFamilyIndex != (uint)vkQueue.Family ||
					graphicsBinding.queueIndex != (uint)vkQueue.Index)
					throw new InvalidOperationException("XR needs the same graphics queue for KSA rendering, copies and the OpenXR binding.");

				// Drain events for a previously destroyed session before handle reuse.
				HandleAllPendingXREvents();

				for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
				{
					var view = eyeViewConfigurations[eye];
					int width = checked((int)(view.recommendedImageRectWidth * pixelScale));
					int height = checked((int)(view.recommendedImageRectHeight * pixelScale));
					if (width <= 0 || height <= 0 || (uint)width > view.maxImageRectWidth || (uint)height > view.maxImageRectHeight)
						throw new ArgumentOutOfRangeException(nameof(pixelScale), $"XR {(EyeIndex)eye} extent {width}x{height} exceeds the runtime's supported range.");
					eyeRenderTargetSizes[eye] = new int2(width, height);
				}

				xrViewports.Claim(eyeRenderTargetSizes);

				var sessionCreateInfo = new XrSessionCreateInfo();
				sessionCreateInfo.type = XrStructureType.XR_TYPE_SESSION_CREATE_INFO;
				sessionCreateInfo.systemId = systemId;
				sessionCreateInfo.createFlags = (ulong)XrSessionCreateFlags.None;

				unsafe
				{
					nint selectedPhysicalDevice = 0;
					CheckXRCall(xrGetVulkanGraphicsDeviceKHR(instance, systemId, graphicsBinding.instance, (nint)(&selectedPhysicalDevice)));

					if (selectedPhysicalDevice != graphicsBinding.physicalDevice)
						throw new InvalidOperationException($"OpenXR selected physical device {selectedPhysicalDevice}, KSA uses {graphicsBinding.physicalDevice}.");

					sessionCreateInfo.next = &graphicsBinding;//Khronos do love structure chains
					graphicsBinding.next = null;
					var session = new XrSession();
					CheckXRCall(xrCreateSession(instance, &sessionCreateInfo, &session));
					this.session = session;
					currentSessionState = XrSessionState.XR_SESSION_STATE_UNKNOWN;
					Logger.message($"Created OpenXR Session with handle {session.Handle}");

					//The fact that we have created an OpenXR session using the Instance/Device/Queue obtained from BRUTAL means that 
					//we can effectively do Vulkan related work

					//Allocate a separate command buffer pool for internal OpenXR work.
					var commandPoolCreateInfo = new VkCommandPoolCreateInfo();
					commandPoolCreateInfo.QueueFamilyIndex = (int)graphicsBinding.queueFamilyIndex;
					commandPoolCreateInfo.Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit;
					copyCommandPool = VkDeviceExtensions.CreateCommandPool(vkDevice, in commandPoolCreateInfo, null);

					var commandBufferAllocateInfo = new VkCommandBufferAllocateInfo();
					commandBufferAllocateInfo.CommandPool = copyCommandPool;
					commandBufferAllocateInfo.Level = VkCommandBufferLevel.Primary;
					//Note: Need to use this overload as there are no way to set the CommandBufferCount parameter of the above struct without hacks (it's `internal`)
					Span<CommandBuffer> copyCommandbuffers = stackalloc CommandBuffer[1];
					DeviceExtensions.AllocateCommandBuffers(vkDevice, commandBufferAllocateInfo, copyCommandbuffers);
					copyCommandBuffer = copyCommandbuffers[0];

					var fenceCreateInfo = new VkFenceCreateInfo();
					copyFence = VkDeviceExtensions.CreateFence(vkDevice, in fenceCreateInfo, null);

					// Allocate/attach everything now. Begin only after the runtime's READY
					// event is processed on the game thread, including on resume.
					//Define a global reference space that is LOCAL, as this will be intended as a seated/simulator experience
					XrReferenceSpaceCreateInfo referenceSpaceCreateInfo = new XrReferenceSpaceCreateInfo();
					referenceSpaceCreateInfo.type = XrStructureType.XR_TYPE_REFERENCE_SPACE_CREATE_INFO;
					referenceSpaceCreateInfo.referenceSpaceType = XrReferenceSpaceType.XR_REFERENCE_SPACE_TYPE_LOCAL;
					referenceSpaceCreateInfo.poseInReferenceSpace.orientation.w = 1;//With the rest of the stuct defaulted to zero, this is effectively a identity pose
					XrSpace applicationLocalSpace = new XrSpace();
					CheckXRCall(xrCreateReferenceSpace(session, &referenceSpaceCreateInfo, &applicationLocalSpace));
					this.applicationLocalSpace = applicationLocalSpace;

					compatibleSwapchainVulkanFormat.Clear();
					uint formatCount = 0;
					CheckXRCall(xrEnumerateSwapchainFormats(session, formatCount, &formatCount, null));
					var formats = stackalloc long[(int)formatCount];
					CheckXRCall(xrEnumerateSwapchainFormats(session, formatCount, &formatCount, formats));

					Logger.message("Runtime Swapchain compatible formats");
					for (int i = 0; i < formatCount; ++i)
					{
						var candidate = (VkFormat)formats[i];
						Logger.message($"\t- {candidate}");
						compatibleSwapchainVulkanFormat.Add(candidate);
					}

					var format = ConfigureEyeTransfer(renderer);

					for (int eye = 0; eye < eyeRenderTargetSizes.Length; ++eye)
					{
						var swapchainCreateInfo = new XrSwapchainCreateInfo();
						swapchainCreateInfo.type = XrStructureType.XR_TYPE_SWAPCHAIN_CREATE_INFO;
						swapchainCreateInfo.usageFlags = (ulong)XrSwapchainUsageFlags.XR_SWAPCHAIN_USAGE_COLOR_ATTACHMENT_BIT | (ulong)XrSwapchainUsageFlags.XR_SWAPCHAIN_USAGE_TRANSFER_DST_BIT;
						swapchainCreateInfo.mipCount = 1;
						swapchainCreateInfo.sampleCount = 1;
						swapchainCreateInfo.format = (long)format;
						swapchainCreateInfo.faceCount = 1;
						swapchainCreateInfo.arraySize = 1;
						swapchainCreateInfo.width = (uint)eyeRenderTargetSizes[eye].X;
						swapchainCreateInfo.height = (uint)eyeRenderTargetSizes[eye].Y;

						var swapchain = new XrSwapchain();
						CheckXRCall(xrCreateSwapchain(session, &swapchainCreateInfo, &swapchain));
						eyeSwapchains[eye] = swapchain;

						uint imageCount = 0;
						CheckXRCall(xrEnumerateSwapchainImages(swapchain, imageCount, &imageCount, null));
#pragma warning disable CA2014 // Do not use stackalloc in loops
						var swapchainImageVulkan = stackalloc XrSwapchainImageVulkanKHR[(int)imageCount];
#pragma warning restore CA2014 // Do not use stackalloc in loops
						for (int img = 0; img < imageCount; ++img)
							swapchainImageVulkan[img].type = XrStructureType.XR_TYPE_SWAPCHAIN_IMAGE_VULKAN_KHR;
						CheckXRCall(xrEnumerateSwapchainImages(swapchain, imageCount, &imageCount, (XrSwapchainImageBaseHeader*)swapchainImageVulkan));
						eyeSwapchainImages[eye] = new List<XrSwapchainImageVulkanKHR>();
						for (int img = 0; img < imageCount; ++img)
							eyeSwapchainImages[eye].Add(swapchainImageVulkan[img]);

						Logger.message($"Allocated XR {(EyeIndex)eye} swapchain {swapchainCreateInfo.width}x{swapchainCreateInfo.height} ({format}).");
					}
				}

				AttachActions();
				RequestControllerModelRefresh();
				fbNextPropertiesPoll = 0;
				stereoTransferFailed = false;
				loggedFirstStereoFrame = false;
				lastStereoError = null;

				return true;
			}

			catch (Exception e)
			{
				Logger.error(e.ToString());
				// A failed setup must not leave a half-created session whose pending
				// READY event could start the frame loop without all its resources.
				try { DestroySession(); }
				catch (Exception cleanup) { Logger.error($"Cleaning up failed XR session setup: {cleanup}"); }
				return false;
			}
		}

		/// <summary>
		/// Synchronizes with the OpenXR runtime and begins the next frame.
		/// </summary>
		/// <returns>The OpenXR frame state returned by the runtime, with rendering disabled when the session is pending loss.</returns>
		private unsafe XrFrameState SynchronizeAndBeginFrame()
		{
			var frameState = new XrFrameState();
			frameState.type = XrStructureType.XR_TYPE_FRAME_STATE;

			var waitFrameInfo = new XrFrameWaitInfo();
			waitFrameInfo.type = XrStructureType.XR_TYPE_FRAME_WAIT_INFO;
			long waitStart = RenderProfileCapture.Timestamp();
			var waitResult = CheckXRCall(xrWaitFrame(session, &waitFrameInfo, &frameState), sessionLossAllowedResults);
			RenderProfileCapture.RecordXrWait(waitStart, frameState.predictedDisplayPeriod);

			var frameBeginInfo = new XrFrameBeginInfo();
			frameBeginInfo.type = XrStructureType.XR_TYPE_FRAME_BEGIN_INFO;
			var beginResult = CheckXRCall(xrBeginFrame(session, &frameBeginInfo), frameBeginAllowedResults);
			if (waitResult == XrResult.XR_SESSION_LOSS_PENDING || beginResult == XrResult.XR_SESSION_LOSS_PENDING)
				frameState.shouldRender = false;
			return frameState;
		}

		/// <summary>
		/// Ends the current OpenXR frame and submits the projection layer.
		/// </summary>
		/// <remarks>Uses opaque environment blending for the submitted projection layer.</remarks>
		/// <param name="projectionLayerViews">The pointer to the two projection layer views, or null to submit no layers.</param>
		/// <param name="displayTime">The display time associated with the frame.</param>
		private unsafe void EndAndSubmitFrame(XrCompositionLayerProjectionView* projectionLayerViews, long displayTime)
		{
			//We render VR, perspective projections that goes right in front of your eyes
			XrCompositionLayerProjection layerProjection = new XrCompositionLayerProjection();
			layerProjection.type = XrStructureType.XR_TYPE_COMPOSITION_LAYER_PROJECTION;
			layerProjection.space = applicationLocalSpace;
			layerProjection.viewCount = 2;
			layerProjection.views = projectionLayerViews;
			var layers = stackalloc XrCompositionLayerProjection*[1];
			layers[0] = &layerProjection;

			var frameEndInfo = new XrFrameEndInfo();
			frameEndInfo.type = XrStructureType.XR_TYPE_FRAME_END_INFO;
			if (projectionLayerViews != null)
				frameEndInfo.layerCount = 1;
			else
				frameEndInfo.layerCount = 0;

			frameEndInfo.layers = projectionLayerViews != null ? (XrCompositionLayerBaseHeader**)layers : null;
			frameEndInfo.environmentBlendMode = XrEnvironmentBlendMode.XR_ENVIRONMENT_BLEND_MODE_OPAQUE;
			frameEndInfo.displayTime = displayTime;
			CheckXRCall(xrEndFrame(session, &frameEndInfo), sessionLossAllowedResults);
		}

		/// <summary>
		/// Locates the OpenXR views and action spaces for the specified display time.
		/// </summary>
		/// <param name="displayTime">The display time at which to locate the views and action spaces.</param>
		/// <returns><see langword="true"/> when the views and action spaces are located successfully; otherwise, <see
		/// langword="false"/>.</returns>
		private bool LocateViewsAndActionSpaces(long displayTime)
		{
			if (!LocateViews(displayTime)) return false;
			LocateActionSpaces(displayTime);
			return true;
		}

		/// <summary>
		/// Samples grip, aim and select once for the current display time.
		/// </summary>
		/// <param name="displayTime">The display time used to locate controller poses.</param>
		private unsafe void LocateActionSpaces(long displayTime)
		{
			Array.Clear(handGripTracked);
			HideControllerModels();
			if (currentSessionState != XrSessionState.XR_SESSION_STATE_FOCUSED || !SyncActions()) return;

			for (int i = 0; i < handPaths.Length; ++i)
			{
				handGripTracked[i] = TryLocateHandPose(handPoseAction, handActionSpaces[i], handPaths[i], displayTime, out handGripPose[i]);
				bool aimTracked = TryLocateHandPose(handAimAction, handAimActionSpaces[i], handPaths[i], displayTime, out var aimPose);
				var getInfo = new XrActionStateGetInfo
				{
					type = XrStructureType.XR_TYPE_ACTION_STATE_GET_INFO, action = uiSelectAction, subactionPath = handPaths[i]
				};
				var select = new XrActionStateBoolean { type = XrStructureType.XR_TYPE_ACTION_STATE_BOOLEAN };
				CheckXRCall(xrGetActionStateBoolean(session, &getInfo, &select));
				handPointerStates[i] = new(aimPose, aimTracked, select.isActive, select.isActive && select.currentState);
			}

			// Grip poses can drive bundled fallbacks even without model extensions.
			UpdateControllerModels(displayTime);
		}

		private unsafe bool TryLocateHandPose(XrAction action, XrSpace space, XrPath hand, long displayTime, out XrPosef pose)
		{
			pose = default;
			var getInfo = new XrActionStateGetInfo
			{
				type = XrStructureType.XR_TYPE_ACTION_STATE_GET_INFO, action = action, subactionPath = hand
			};
			var state = new XrActionStatePose { type = XrStructureType.XR_TYPE_ACTION_STATE_POSE };
			CheckXRCall(xrGetActionStatePose(session, &getInfo, &state));
			if (!state.isActive) return false;

			var location = new XrSpaceLocation { type = XrStructureType.XR_TYPE_SPACE_LOCATION };
			CheckXRCall(xrLocateSpace(space, applicationLocalSpace, displayTime, &location));
			if (!IsControllerPoseTracked(location.locationFlags)) return false;
			pose = location.pose;
			return true;
		}

		/// <summary>
		/// Locates the eye views for the specified display time.
		/// </summary>
		/// <remarks>Latches symmetric or native eye field of view settings for the current frame.</remarks>
		/// <param name="displayTime">The predicted display time at which to locate the views.</param>
		/// <returns><see langword="true"/> when valid, two-eye view poses are located; otherwise, <see langword="false"/>.</returns>
		private unsafe bool LocateViews(long displayTime)
		{
			//locate views
			var viewState = new XrViewState();
			viewState.type = XrStructureType.XR_TYPE_VIEW_STATE;
			var views = stackalloc XrView[2];
			views[0].type = XrStructureType.XR_TYPE_VIEW;
			views[1].type = XrStructureType.XR_TYPE_VIEW;
			uint viewCount = 0;
			var viewLocateInfo = new XrViewLocateInfo();
			viewLocateInfo.type = XrStructureType.XR_TYPE_VIEW_LOCATE_INFO;
			viewLocateInfo.displayTime = displayTime;
			viewLocateInfo.space = applicationLocalSpace;
			viewLocateInfo.viewConfigurationType = viewConfigurationType;
			var result = CheckXRCall(xrLocateViews(session, &viewLocateInfo, &viewState, 2, &viewCount, views), sessionLossAllowedResults);
			const ulong validPose = (ulong)(XrViewStateFlags.XR_VIEW_STATE_POSITION_VALID_BIT | XrViewStateFlags.XR_VIEW_STATE_ORIENTATION_VALID_BIT);
			if (result == XrResult.XR_SESSION_LOSS_PENDING || viewCount != 2 || (viewState.viewStateFlags & validPose) != validPose)
				return false;

			var sharedSymmetricFov = ComputeBothEyesSymetricalFov(views[0].fov, views[1].fov);
			symetricalEyeFov[0] = sharedSymmetricFov;
			symetricalEyeFov[1] = sharedSymmetricFov;

			// Latch the policy with the located views so both eye copies and their
			// submitted layers agree even if the debug option changes mid-frame.
			bool useNativeFov = !mutableFov || ModInit.ui?.DisableSymetricFOV == true;
			submittedEyeFov[0] = useNativeFov ? views[0].fov : sharedSymmetricFov;
			submittedEyeFov[1] = useNativeFov ? views[1].fov : sharedSymmetricFov;

			for (int i = 0; i < eyeViews.Length; ++i)
			{
				eyeViews[i] = views[i];
				eyeViewPoses[i] = views[i].pose;
			}
			return true;
		}

		/// <summary>
		/// Destroys the OpenXR session and releases its associated resources.
		/// </summary>
		public void DestroySession()
		{
			ResetSessionFrameState();
			xrViewports.Release();
			WaitForFbControllerLoad();

			bool needsDeviceIdle = session.Handle != 0 || copyCommandPool.VkHandle != 0 || copyFence.VkHandle != 0 ||
				eyeCompositeTransferImage != null || EngineExhaust.HasResources || Ocean.HasResources ||
				Rings.HasResources || VolumetricTrails.HasResources || SceneBloom.HasResources || Particles.HasResources ||
				SunShadows.HasResources || ScenePrepass.HasResources || controllerScene.HasResources;
			if (needsDeviceIdle && vkDevice is { } device && device.Handle.VkHandle != 0)
			{
				device.WaitIdle();
				ClearEyeTransferImage();
				EngineExhaust.Clear();
				Ocean.Clear();
				Rings.Clear();
				VolumetricTrails.Clear();
				SceneBloom.Clear();
				Particles.Clear();
				SunShadows.Clear();
				ScenePrepass.Clear();
				EditorParts?.Dispose();
				//Cleanup all our Vulkan objects, if allocated
				if (copyCommandBuffer.VkHandle != 0)
				{
					Span<CommandBuffer> commandBuffersToFree = stackalloc CommandBuffer[1];
					commandBuffersToFree[0] = copyCommandBuffer;
					device.FreeCommandBuffers(copyCommandPool, commandBuffersToFree);
					copyCommandBuffer = new CommandBuffer();
				}
				if (copyCommandPool.VkHandle != 0)
				{
					device.DestroyCommandPool(copyCommandPool, null);
					copyCommandPool = new VkCommandPool();
				}
				if (copyFence.VkHandle != 0)
				{
					device.DestroyFence(copyFence, null);
					copyFence = new VkFence();
				}
			}

			EditorParts = null;
			ClearControllerModels();
			if (session.Handle != 0)
			{
				// Direct destruction is legal in any state. xrEndSession is legal only
				// in STOPPING; the UI may destroy a FOCUSED or idle session immediately.
				if (hasSessionBegan && currentSessionState == XrSessionState.XR_SESSION_STATE_STOPPING)
					xrEndSession(session);

				for (int i = 0; i < 2; ++i)
				{
					if (eyeSwapchains[i].Handle != 0)
						xrDestroySwapchain(eyeSwapchains[i]);
					eyeSwapchains[i] = new XrSwapchain();
					eyeSwapchainImages[i]?.Clear();
				}

				if (applicationLocalSpace.Handle != 0) xrDestroySpace(applicationLocalSpace);

				xrDestroySession(session);
				session = new XrSession();
				hasSessionBegan = false;
				currentSessionState = XrSessionState.XR_SESSION_STATE_UNKNOWN;
				applicationLocalSpace = default;
				Array.Clear(handActionSpaces);
				Array.Clear(handAimActionSpaces);
			}
		}

		/// <summary>
		/// Shutdowns the OpenXR session and instance.
		/// </summary>
		public void Quit()
		{
			if (quitCompleted) return;
			DestroySession();

			// The loader can emit log messages during DLL unload after CLR thread
			// teardown. Unregister its managed callback while the CLR is still alive.
			if (DebugUtilsMessenger.Handle != 0)
			{
				var result = xrDestroyDebugUtilsMessengerEXT(DebugUtilsMessenger);
				if (result == XrResult.XR_SUCCESS)
					DebugUtilsMessenger = default;
				else
					Logger.warning($"xrDestroyDebugUtilsMessengerEXT failed: {result}");
			}

			if (instance.Handle != 0)
			{
				var result = xrDestroyInstance(instance);
				if (result != XrResult.XR_SUCCESS)
				{
					Logger.error($"xrDestroyInstance failed: {result}");
					return;
				}
				instance = default;
				systemId = 0;
				DebugUtilsMessenger = default; // The instance owns the messenger even if explicit removal failed.
			}

			if (DebugMessengerHandle.IsAllocated) DebugMessengerHandle.Free();
			DebugCallbackObj = null;
			DebugMessengerPtr = IntPtr.Zero;
			quitCompleted = true;
		}

		/// <summary>
		/// Checks if the specified optional OpenXR extension is available in the runtime.
		/// If the extension is not available, it returns false without throwing an exception.
		/// </summary>
		/// <param name="extName"></param>
		/// <returns>true if the extension is available, false otherwise</returns>
		private bool CheckOptionalExtensionIsAvailable(string extName)
		{
			return runtimeAvailableOpenXRExtensions.Contains(extName);
		}

		/// <summary>
		/// Ensures that the specified OpenXR extension is available.
		/// </summary>
		/// <param name="extName">The name of the required OpenXR extension.</param>
		/// <exception cref="Exception">Thrown when the specified OpenXR extension is not available.</exception>
		private void CheckRequiredExtensionIsAvailable(string extName)
		{
			if (!runtimeAvailableOpenXRExtensions.Contains(extName))
				throw new Exception($"A mandatory OpenXR extension is not available : {extName}");
		}

		/// <summary>
		/// Gets the Vulkan instance extensions required by the OpenXR runtime.
		/// </summary>
		/// <returns>An array of required Vulkan instance extension names, or null when no valid OpenXR instance exists or the runtime
		/// does not provide the list.</returns>
		public string[]? GetRequiredVulkanInstanceExtensions()
		{

			if (instance.Handle == 0 && systemId == 0)
				return null;

			unsafe
			{
				uint count = 0;
				CheckXRCall(xrGetVulkanInstanceExtensionsKHR(instance, systemId, count, &count, null));
				var buffer = (byte*)Marshal.AllocHGlobal((int)count);
				CheckXRCall(xrGetVulkanInstanceExtensionsKHR(instance, systemId, count, &count, buffer));

				string? output = buffer != null ? PtrToString(buffer) : null;
				Marshal.FreeHGlobal((IntPtr)buffer);

				if (output != null)
					return output.Split(" ");
			}
			return null;
		}

		/// <summary>
		/// Gets the Vulkan device extensions required by the OpenXR runtime.
		/// </summary>
		/// <returns>An array of required Vulkan device extension names, or null when no valid OpenXR instance exists or the runtime
		/// does not provide the list.</returns>
		public string[]? GetRequiredVulkanDeviceExtensions()
		{
			if (instance.Handle == 0 && systemId == 0)
				return null;

			unsafe
			{
				uint count = 0;
				CheckXRCall(xrGetVulkanDeviceExtensionsKHR(instance, systemId, count, &count, null));
				var buffer = (byte*)Marshal.AllocHGlobal((int)count);
				CheckXRCall(xrGetVulkanDeviceExtensionsKHR(instance, systemId, count, &count, buffer));

				string? output = buffer != null ? PtrToString(buffer) : null;
				Marshal.FreeHGlobal((IntPtr)buffer);

				if (output != null)
					return output.Split(" ");
			}

			return null;
		}

		/// <summary>
		/// Validates the result of an OpenXR API call and throws an exception if the result indicates failure and is not in
		/// the list of allowed return codes.
		/// </summary>
		/// <remarks>Use this method to centralize error handling for OpenXR API calls. It allows certain non-success
		/// result codes to be treated as valid outcomes, simplifying control flow when specific non-error codes are
		/// expected.</remarks>
		/// <param name="result">The result value returned by the OpenXR API call to validate.</param>
		/// <param name="allowedReturnCodes">An optional list of additional OpenXR result codes that are considered acceptable and will not cause an exception
		/// to be thrown. If null, only a result of XR_SUCCESS is considered successful.</param>
		/// <exception cref="Exception">Thrown if the result is not XR_SUCCESS and is not included in the allowedReturnCodes list.</exception>
		/// <returns>Forward the XrResult recived, useful to handle a non-failure error code that was allowed by this API call</returns>
		private XrResult CheckXRCall(XrResult result, HashSet<XrResult>? allowedReturnCodes = null)
		{
			if (result == XrResult.XR_SUCCESS)
				return result;

			else if (allowedReturnCodes != null && allowedReturnCodes.Contains(result))
				return result;

			throw new Exception($"OpenXR API call failed {result}");
		}
	}
}
