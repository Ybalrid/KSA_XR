using System.Reflection;
using System.Reflection.Emit;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.XR.Runtime;
using RenderCore;

namespace KSA.XR.RenderPasses
{
	internal static class VehicleEditorPassPatches
	{
		private static Action<ViewportBase, ViewportOptionFlags> setOptions = null!;
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.vehicle-editor");
			try
			{
				setOptions = AccessTools.PropertySetter(typeof(ViewportBase), nameof(IViewport.OptionFlags))
					.CreateDelegate<Action<ViewportBase, ViewportOptionFlags>>();
				Patch("UpdateRenderingResources", [typeof(int)], nameof(UseEyeAssemblyOrigin));
				Patch("RenderEditor", [typeof(AcquiredFrame), typeof(double)], nameof(AppendEditorViews));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR vehicle editor patches could not be installed. {error}");
				return Installed = false;
			}

			void Patch(string method, Type[] arguments, string transpiler) =>
				harmony.Patch(Target(typeof(Program), method, arguments),
					transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(VehicleEditorPassPatches), transpiler)));
		}

		internal static bool HasEyeAttachments(IGameViewport? viewport)
		{
			if (viewport is not ViewportBase || viewport.OffscreenTarget is not { ColorImage: { } color, DepthImage: { } depth } scene ||
				viewport.MainTarget?.ColorImage is not { Samples: VkSampleCountFlags._1Bit } composite)
				return false;

			var size = viewport.Size;
			return Matches(color, size) && Matches(depth, size) && Matches(composite, size) &&
				(scene.ColorMsaa is not { } msaaColor || Matches(msaaColor, size)) &&
				(scene.DepthMsaa is not { } msaaDepth || Matches(msaaDepth, size));
		}

		private static bool Matches(RenderImage image, int2 size) =>
			image.Image.VkHandle != 0 && image.Width == size.X && image.Height == size.Y;

		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static Camera AssemblyCamera(IGameViewport desktop, IViewport viewport) =>
			Program.EditorFlag && ModInit.openxr?.GetRecordingEyeIndex(viewport) >= 0 ? viewport.GetCamera() : desktop.GetCamera();

		private static IEnumerable<CodeInstruction> UseEyeAssemblyOrigin(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var matrix = Target(typeof(VehicleEditingSpace), nameof(VehicleEditingSpace.GetMatrixAsmb2Ego), [typeof(Camera)]);
			var getCamera = Target(typeof(IViewport), nameof(IViewport.GetCamera), []);
			var updateParts = Target(typeof(PartTree), nameof(PartTree.UpdateRenderData),
				[typeof(double4x4).MakeByRefType(), typeof(bool), typeof(IViewport), typeof(int)]);
			int matrixIndex = codes.FindIndex(code => code.Calls(matrix));
			if (matrixIndex < 2 || codes.Count(code => code.Calls(matrix)) != 1 ||
				!codes[matrixIndex - 2].Calls(AccessTools.PropertyGetter(typeof(Program), nameof(Program.MainViewport))) ||
				!codes[matrixIndex - 1].Calls(getCamera))
				throw new InvalidOperationException("Expected the desktop camera as the editor assembly origin.");

			// Use the very same viewport local as the native part-tree update.
			int partsIndex = codes.FindIndex(matrixIndex + 1, code => code.Calls(updateParts));
			if (partsIndex < matrixIndex + 5 || !codes[partsIndex - 2].IsLdloc() || !codes[partsIndex - 1].IsLdarg(1))
				throw new InvalidOperationException("Expected the per-viewport editor part-tree update.");

			var viewport = codes[partsIndex - 2];
			codes[matrixIndex - 1].opcode = OpCodes.Call;
			codes[matrixIndex - 1].operand = AccessTools.DeclaredMethod(typeof(VehicleEditorPassPatches), nameof(AssemblyCamera));
			EyeRenderOrderPatches.InsertBefore(codes, matrixIndex - 1, [new(viewport.opcode, viewport.operand)]);
			return codes;
		}

		private static IEnumerable<CodeInstruction> AppendEditorViews(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var endFrame = Target(typeof(GpuProfiler), nameof(GpuProfiler.EndFrame), [typeof(CommandBuffer)]);
			int endIndex = codes.FindIndex(code => code.Calls(endFrame));
			if (endIndex < 2 || endIndex + 3 != codes.Count - 1 || codes.Count(code => code.Calls(endFrame)) != 1 ||
				!codes[endIndex - 2].LoadsField(AccessTools.DeclaredField(typeof(Profiler), nameof(Profiler.Gpu))) ||
				!codes[endIndex - 1].IsLdloc() || codes[endIndex + 1].opcode != codes[endIndex - 1].opcode ||
				!Equals(codes[endIndex + 1].operand, codes[endIndex - 1].operand) ||
				codes[endIndex + 2].operand is not MethodInfo commandEnd ||
				commandEnd.DeclaringType != typeof(VkDeviceExtensions) || commandEnd.Name != nameof(VkDeviceExtensions.End) ||
				codes[endIndex + 3].opcode != OpCodes.Ret)
				throw new InvalidOperationException("Expected an open graphics command buffer after the desktop editor render.");

			var commandBuffer = codes[endIndex - 1];
			EyeRenderOrderPatches.InsertBefore(codes, endIndex - 2,
				[new(OpCodes.Ldarg_0), new(commandBuffer.opcode, commandBuffer.operand),
					CodeInstruction.Call(typeof(VehicleEditorPassPatches), nameof(RecordEditorViews))]);
			return codes;
		}

		private static void RecordEditorViews(Program program, CommandBuffer commandBuffer)
		{
			if (!Program.EditorFlag || ModInit.openxr is not { } xr ||
				xr.GetEyeViewport(0) is not ViewportBase left || xr.GetEyeViewport(1) is not ViewportBase right ||
				xr.GetRecordingEyeIndex(left) != 0 || xr.GetRecordingEyeIndex(right) != 1) return;

			var previous = EyeRenderOrderPatches.NativeFields.RenderedViewport();
			try
			{
				xr.EditorParts?.Record(xr, commandBuffer, left, right);
				RecordEye(program, commandBuffer, left);
				RecordEye(program, commandBuffer, right);
			}
			finally { EyeRenderOrderPatches.NativeFields.RenderedViewport() = previous; }
		}

		private static void RecordEye(Program program, CommandBuffer commandBuffer, ViewportBase viewport)
		{
			var previous = viewport.OptionFlags;
			// RenderEditor prepares the rocket and enclosure, with no flight terrain or atmosphere pass.
			setOptions(viewport, ViewportOptionFlags.RenderVehicles | ViewportOptionFlags.RenderPartModels);
			try { EyeRenderOrderPatches.RecordView(program, commandBuffer, viewport, program.ResourceFrameIndex); }
			finally { setOptions(viewport, previous); }
		}
	}
}
