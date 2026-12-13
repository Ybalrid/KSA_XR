using HarmonyLib;
using Brutal.VulkanApi.Abstractions;
using Evergine.Bindings.OpenXR;

namespace KSA.XR
{
	namespace Runtime
	{
		[HarmonyPatch(typeof(VulkanHelpers))]
		[HarmonyPatch(nameof(VulkanHelpers.AddSurfaceExtensions))] // The moment the game adds the requrired Vulkan Surface extension, is the best place for us to intercept and manipulate the extension list before vkCreateInstance()
		internal static class VulkanInstanceExtensionPatch
		{
			static void Postfix(HashSet<string> __0)
			{
				Logger.message("Adding other Vulkan Instance Extensions after VulkanHelpers.AddSurfaceExtensions");
				VulkanExtensionPatchHelpers.InjectOpenXrInstanceExtensions(__0, "VulkanHelpers.AddSurfaceExtensions");
			}
		}

		[HarmonyPatch(typeof(VulkanHelpers))]
		[HarmonyPatch(nameof(VulkanHelpers.AddSwapchainExtensions))] // The moment the game adds the requrired Vulkan Swapchain extension, is the best place for us to intercept and manipulate the extension list before vkCreateDevice()
		internal static class VulkanDeviceExtensionPatch
		{
			static void Postfix(HashSet<string> __0)
			{
				Logger.message("Adding other Vulkan Device Extensions after VulkanHelpers.AddSurfaceExtensions");
				VulkanExtensionPatchHelpers.InjectOpenXrDeviceExtensions(__0, "VulkanHelpers.AddSwapchainExtensions");
			}
		}

		[HarmonyPatch(typeof(Core.KSADeviceContextEx))]
		[HarmonyPatch(MethodType.Constructor)]
		[HarmonyPatch(new[] { typeof(Brutal.VulkanApi.Abstractions.VulkanHelpers.Api) })]
		internal static class VulkanKSADeviceContextExCtorPatch
		{
			static void Prefix(Brutal.VulkanApi.Abstractions.VulkanHelpers.Api __0)
			{
				// Program has initialized BRUTAL logging before it constructs the renderer.
				// This means that logging through the game infrastructure is now available.
				// Our system to log to the old console is cute, but we can now insert our message
				// in the actual game log, and it is saved to a file that way, and displayed in the console.
				Logger.SetSink(Logger.Sink.KsaLog);
				Logger.message("Prefix patch of Core.KSADeviceContextEx");

				var xr = ModInit.openxr;

				// Checking the version of Vulkan is actually a required step in the OpenXR initialization.
				// Despite the fact that the OpenXR Vulkan extension is a bit ass-backwards and specify a maximum supported version that will be very old.
				// This is a fault of the specification language, I have been told (thanks Rylie!) that it actually means "Runtime was tested under this Vulkan version".
				// ... In all cases, I am going to end this rant here, and capture the vulakn version used by this game and give it to my OpenXR abstraction!
				xr?.DeclareUsedVulkanVersion(__0);
			}

			static void Postfix(Core.KSADeviceContextEx __instance)
			{
				Logger.message("Postfix patch of Core.KSADeviceContextEx");

				var xr = ModInit.openxr;
				if (xr == null)
					Logger.error("Vulkan has been initialized before OpenXR was successuflly initialized. This cannot work...!!!");
				else
					VulkanExtensionPatchHelpers.ObtainAccessToVulkanContext(__instance, xr);
			}
		}

		static class VulkanExtensionPatchHelpers
		{
			internal static void InjectOpenXrInstanceExtensions(HashSet<string> extensions, string source)
			{
				try
				{
					var xr = ModInit.openxr;
					if (xr == null)
					{
						Logger.warning($"{source}: OpenXR is not initialized yet.");
						return;
					}

					var required = xr.GetRequiredVulkanInstanceExtensions();
					if (required == null || required.Length == 0)
					{
						Logger.warning($"{source}: OpenXR returned no Vulkan instance extensions.");
						return;
					}

					foreach (var ext in required)
					{
						if (extensions.Add(ext))
						{
							Logger.message($"{source}: added OpenXR Vulkan instance extension '{ext}'.");
						}
						else
						{
							Logger.message($"{source}: {ext} was already present in the extension list we manipulate");
						}
					}
				}
				catch (System.Exception e)
				{
					Logger.error($"{source}: failed to inject OpenXR Vulkan instance extensions: {e}");
				}
			}

			internal static void InjectOpenXrDeviceExtensions(HashSet<string> extensions, string source)
			{
				try
				{
					var xr = ModInit.openxr;
					if (xr == null)
					{
						Logger.warning($"{source}: OpenXR is not initialized yet.");
						return;
					}

					var required = xr.GetRequiredVulkanDeviceExtensions();
					if (required == null || required.Length == 0)
					{
						Logger.warning($"{source}: OpenXR returned no Vulkan device extensions.");
						return;
					}

					foreach (var ext in required)
					{
						if (extensions.Add(ext))
						{
							Logger.message($"{source}: added OpenXR Vulkan device extension '{ext}'.");
						}
						else
						{
							Logger.message($"{source}: {ext} was already present in the extension list we manipulate");
						}
					}
				}
				catch (System.Exception e)
				{
					Logger.error($"{source}: failed to inject OpenXR Vulkan device extensions: {e}");
				}
			}

			internal static void ObtainAccessToVulkanContext(Core.KSADeviceContextEx VulkanDeviceContext, OpenXR xrContext)
			{
				XrGraphicsBindingVulkanKHR vulkanBindings = new XrGraphicsBindingVulkanKHR();
				vulkanBindings.type = XrStructureType.XR_TYPE_GRAPHICS_BINDING_VULKAN_KHR;
				vulkanBindings.instance = VulkanDeviceContext.Instance.Handle.VkHandle;
				vulkanBindings.device = VulkanDeviceContext.Device.Handle.VkHandle;
				vulkanBindings.physicalDevice = VulkanDeviceContext.PhysicalDevice.Handle.VkHandle;
				// TrySubmitFrame uses Graphics. Bind OpenXR and its copy pool to
				// that same queue so the eye blits follow the render submission.
				vulkanBindings.queueFamilyIndex = (uint)VulkanDeviceContext.Graphics.Family;
				vulkanBindings.queueIndex = (uint)VulkanDeviceContext.Graphics.Index;

				xrContext.SetVulkanBinding(vulkanBindings);
				xrContext.SetBrutalVulkan(VulkanDeviceContext.Device, VulkanDeviceContext.Instance, VulkanDeviceContext.Graphics);
			}
		}
	}
}
