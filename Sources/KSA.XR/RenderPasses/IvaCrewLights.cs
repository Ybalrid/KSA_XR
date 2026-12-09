using Brutal.Numerics;
using HarmonyLib;

namespace KSA.XR.RenderPasses
{
	[HarmonyPatch(typeof(LightModule), nameof(LightModule.UpdateRenderData),
		new[] { typeof(double4x4), typeof(IViewport), typeof(bool), typeof(int) },
		new[] { ArgumentType.Ref, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal })]
	internal static class IvaCrewLightsPatch
	{
		// KSA turns off the seated crew's portrait fill lights in IVA. The
		// leased cameras retain their secondary viewport mode in the cabin.
		static bool Prefix(LightModule __instance, IViewport __1) =>
			!__instance.Template.DisableInIva ||
			ModInit.openxr?.TryGetStereoEye(__1, out _, out _) != true ||
			Program.MainViewport.Mode != CameraMode.IVA;
	}
}
