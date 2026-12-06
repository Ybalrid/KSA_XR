using HarmonyLib;
using StarMap.API;
using KSA.XR.RenderPasses;
using KSA.XR.Runtime;

namespace KSA.XR
{
	/// <summary>
	/// The mod's main entry point. This class sereves as the holder of state for the rest of the XR mod
	/// </summary>
	[StarMapMod]
	public class ModInit
	{
		public static OpenXR? openxr;
		public static DebugUI? ui;
		public static Harmony harmony = new Harmony("KSA_XR.patches");


		[StarMapBeforeMain]
		public void preMain()
		{
			Logger.message("Loading KSA_XR");

			try
			{
				//It is very important to install the patches to KSA before we initialize anything else.
				InstallPatches();
				Logger.message("Harmony patches have been installed.");
				openxr = new OpenXR();
				ui = new DebugUI();
			}
			catch(Exception e)
			{
				Logger.error(e.ToString());
			}
		}

		internal static (string Name, bool Installed)[] InstallPatches()
		{
			harmony.PatchAll(typeof(ModInit).Assembly);
			bool eyeOrder = EyeRenderOrderPatches.Install();
			bool opaquePrepass = OpaquePrepassPatches.Install();
			return
			[
				("Engine exhaust", ExhaustPassPatches.Install()),
				("Ocean", OceanPassPatches.Install()),
				("Planetary rings", RingPassPatches.Install()),
				("Volumetric trails and explosions", VolumetricTrailPassPatches.Install()),
				("Trail shadows", eyeOrder && VolumetricTrailPassPatches.Installed && TrailShadowPassPatches.Install()),
				("Scene-wide bloom", BloomPassPatches.Install()),
				("Raster glass", GlassPassPatches.Install()),
				("Close-up Sun mesh", SunMeshPassPatches.Install()),
				("Opaque prepass", opaquePrepass),
				("Ambient occlusion", opaquePrepass && AmbientOcclusionPatches.Install()),
				("Eye render order", eyeOrder),
				("Sun shadows", eyeOrder && SunShadowPassPatches.Install()),
				("Raster particles", eyeOrder && ParticlePassPatches.Install())
			];
		}

		[StarMapAfterGui]
		public void UIPulse(double dt)
		{
			if (Program.DrawUI)
			{
				ui?.DrawWindow(dt);
			}
		}

		[StarMapAfterOnFrame]
		public void OnFrame(double time, double dt)
		{
			openxr?.OnFrame(dt);
		}

		[StarMapUnload]
		public void Unload()
		{
			openxr?.Quit();
		}
	}
}
