using HarmonyLib;
using StarMap.API;
using KSA.XR.RenderPasses;
using System.Reflection.Emit;
using KSA.XR.Runtime;
using KSA.XR.Ui;
using KSA.XR.Editor;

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
			bool glass = GlassPassPatches.Install();
			return
			[
				("Render profiling", RenderProfilePatches.Install()),
				("Engine exhaust", ExhaustPassPatches.Install()),
				("Ocean", OceanPassPatches.Install()),
				("Planetary rings", RingPassPatches.Install()),
				("Volumetric trails and explosions", VolumetricTrailPassPatches.Install()),
				("Trail shadows", eyeOrder && VolumetricTrailPassPatches.Installed && TrailShadowPassPatches.Install()),
				("Scene-wide bloom", BloomPassPatches.Install()),
				("Raster glass", glass),
				("Close-up Sun mesh", SunMeshPassPatches.Install()),
				("Opaque prepass", opaquePrepass),
				("Ambient occlusion", opaquePrepass && AmbientOcclusionPatches.Install()),
				("Screen-space cloud shadows", opaquePrepass && eyeOrder && CloudShadowPassPatches.Install()),
				("Clustered local lighting", opaquePrepass && eyeOrder && ClusteredLightPassPatches.Install()),
				("IVA ray-traced lighting", opaquePrepass && eyeOrder && glass && IvaRaytracingPatches.Install()),
				("Eye render order", eyeOrder),
				("Vehicle editor stereo", eyeOrder && VehicleEditorPassPatches.Install()),
				("Editor panes", VehicleEditorPassPatches.Installed && EditorPanePatches.Install()),
				("Editor pane input", EditorPaneInputPatches.Install()),
				("Editor part interaction", VehicleEditorPassPatches.Installed && EditorPartPatches.Install()),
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
			long start = RenderProfileCapture.Timestamp();
			openxr?.OnFrame(dt);
			RenderProfileCapture.EndCallback(openxr, start);
		}

		[StarMapUnload]
		public void Unload()
		{
			RenderProfileCapture.Cancel();
			openxr?.Quit();
		}
	}

	// KSA disposes its borrowed Vulkan context later in Program.Dispose.
	[HarmonyPatch(typeof(Program), nameof(Program.Dispose))]
	internal static class RendererLifetimePatch
	{
		static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var jobSystemsType = typeof(Program).Assembly.GetType("KSA.JobSystems", throwOnError: true)!;
			var waitAll = AccessTools.Method(jobSystemsType, "WaitAll", Type.EmptyTypes)
				?? throw new MissingMethodException(jobSystemsType.FullName, "WaitAll()");
			var shutdown = AccessTools.Method(typeof(RendererLifetimePatch), nameof(BeforeRendererDispose))
				?? throw new MissingMethodException(typeof(RendererLifetimePatch).FullName, nameof(BeforeRendererDispose));
			var result = instructions.ToList();
			int matches = 0;
			for (int i = 0; i < result.Count; ++i)
			{
				if (!result[i].Calls(waitAll)) continue;
				result.Insert(i + 1, new CodeInstruction(OpCodes.Call, shutdown));
				++matches;
			}

			if (matches != 1)
				throw new InvalidOperationException($"Expected one KSA.JobSystems.WaitAll call in Program.Dispose, found {matches}.");

			return result;
		}

		static void BeforeRendererDispose()
		{
			Logger.message("Releasing XR resources before KSA disposes its Vulkan device context.");
			ModInit.openxr?.Quit();
		}
	}
}
