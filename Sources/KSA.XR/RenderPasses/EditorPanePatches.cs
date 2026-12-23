using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.ImGuiApi;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.XR.Editor;
using KSA.XR.Runtime;
using KSA.XR.Ui;

namespace KSA.XR.RenderPasses
{
	internal static class EditorPanePatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.editor-panes");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ImGuiPane.Native).TypeHandle);
				Patch(Target(FindNested(typeof(VehicleEditor), "PartWindow"), "OnDrawUi", [typeof(IGameViewport)]),
					nameof(CaptureCatalog));
				Patch(Target(typeof(VehicleEditingSpace), "DrawStageWindow", [typeof(IViewport)]), nameof(CaptureStaging));
				Patch(Target(typeof(VehicleEditor), "DrawLaunchUi", [typeof(IGameViewport)]), nameof(CaptureLaunch));
				harmony.Patch(Target(FindNested(typeof(CrewAssignmentWindow), "Window"), "DrawContent", [typeof(IViewport)]),
					prefix: PatchMethod(nameof(CaptureCrew)));
				Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]), nameof(DrawInEyeScene));
				Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Installed = false;
				Logger.error($"XR editor pane patches could not be installed. {error}");
			}
			return Installed;

			void Patch(MethodInfo method, string transpiler) => harmony.Patch(method, transpiler: PatchMethod(transpiler));
		}

		private static HarmonyMethod PatchMethod(string name) => new(AccessTools.DeclaredMethod(typeof(EditorPanePatches), name));
		private static Type FindNested(Type type, string name) =>
			AccessTools.Inner(type, name) ?? throw new MissingMemberException(type.FullName, name);
		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static IEnumerable<CodeInstruction> CaptureCatalog(IEnumerable<CodeInstruction> instructions) =>
			CaptureBeforeEnd(instructions, Target(typeof(ImGui), nameof(ImGui.End), []), nameof(CaptureCatalogWindow));
		private static IEnumerable<CodeInstruction> CaptureStaging(IEnumerable<CodeInstruction> instructions) =>
			CaptureBeforeEnd(instructions, Target(typeof(ImGui), nameof(ImGui.End), []), nameof(CaptureStagingWindow));
		private static IEnumerable<CodeInstruction> CaptureLaunch(IEnumerable<CodeInstruction> instructions) =>
			CaptureBeforeEnd(instructions, Target(typeof(ConsoleStyle), "EndWindow", []), nameof(CaptureLaunchWindow));

		private static IEnumerable<CodeInstruction> CaptureBeforeEnd(IEnumerable<CodeInstruction> instructions, MethodInfo end, string capture)
		{
			var codes = instructions.ToList();
			int index = codes.FindIndex(code => code.Calls(end));
			if (index < 0 || codes.Count(code => code.Calls(end)) != 1)
				throw new InvalidOperationException($"Expected one {end} call for {capture}.");
			EyeRenderOrderPatches.InsertBefore(codes, index, [CodeInstruction.Call(typeof(EditorPanePatches), capture)]);
			return codes;
		}

		private static void CaptureCatalogWindow() => CaptureWindow(EditorPanes.Kind.Catalog);
		private static void CaptureStagingWindow() => CaptureWindow(EditorPanes.Kind.Staging);
		private static void CaptureLaunchWindow() => CaptureWindow(EditorPanes.Kind.Launch);
		private static void CaptureCrew() => CaptureWindow(EditorPanes.Kind.Crew);

		private static void CaptureWindow(EditorPanes.Kind kind)
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr && xr.Session.Handle != 0)
				(xr.EditorPanes ??= new()).Capture(kind, ImGui.Internal.GetCurrentWindowRead());
		}

		private static IEnumerable<CodeInstruction> DrawInEyeScene(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var blended = Target(typeof(StaticObjectRenderer), nameof(StaticObjectRenderer.WriteCommandsBlended),
				[typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
			var end = Target(typeof(RenderTarget), nameof(RenderTarget.EndRendering), [typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			int index = codes.FindIndex(code => code.Calls(blended)) + 1;
			if (index == 0 || codes.Count(code => code.Calls(blended)) != 1 || index + 5 >= codes.Count ||
				!codes[index].IsLdarg(2) || !codes[index + 1].Calls(AccessTools.PropertyGetter(typeof(IViewport), nameof(IViewport.OffscreenTarget))) ||
				!codes[index + 5].Calls(end))
				throw new InvalidOperationException("Expected the static blended draw before the end of the secondary scene render scope.");
			EyeRenderOrderPatches.InsertBefore(codes, index,
				[new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
					CodeInstruction.Call(typeof(EditorPanePatches), nameof(DrawPanes))]);
			return codes;
		}

		private static void DrawPanes(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr)
				xr.EditorPanes?.Draw(xr, commandBuffer, viewport, frameIndex);
		}
	}
}
