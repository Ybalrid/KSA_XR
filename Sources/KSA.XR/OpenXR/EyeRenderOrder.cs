using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering.Lighting;
using KSA.XR.RenderPasses;
using RenderCore;
using SunMap = KSA.Rendering.Lighting.SunShadowTechnique.SunShadowMap;

namespace KSA.XR.Runtime
{
	internal static class EyeRenderOrderPatches
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<IViewport?> RenderedViewport =
				AccessTools.StaticFieldRefAccess<IViewport?>(AccessTools.DeclaredField(typeof(Program), "_renderedViewport"));
		}

		private static Action<Program, CommandBuffer, IViewport, int> renderViewport = null!;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.eye-render-order");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(NativeFields).TypeHandle);
				renderViewport = Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					.CreateDelegate<Action<Program, CommandBuffer, IViewport, int>>();
				harmony.Patch(Target(typeof(Program), "RenderGame", [typeof(AcquiredFrame), typeof(double)]),
					transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(EyeRenderOrderPatches), nameof(DeferEyeViews))));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR eye render order patches could not be installed. {error}");
				return false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static void RecordOrDefer(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex, ref int eyes)
		{
			if (ModInit.openxr is { } xr && xr.TryGetStereoEye(viewport, out int eye, out _) &&
				(xr.SunShadows.HasSamples(Program.FrameNumber, frameIndex) || ParticlePassPatches.NeedsEyeView(program, frameIndex) ||
					xr.VolumetricTrails.NeedsTrailShadows || xr.ScenePrepass.NeedsCloudShadows(viewport, eye) ||
					xr.ScenePrepass.NeedsLocalShadows(viewport, eye) || xr.ScenePrepass.IvaLighting.NeedsDeferredEyes))
			{
				eyes |= 1 << eye;
				return;
			}
			RecordView(program, commandBuffer, viewport, frameIndex);
		}

		internal static void RecordView(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			using var region = Profiler.Gpu.IsActive && ModInit.openxr?.GetRecordingEyeIndex(viewport) is int eye && eye >= 0
				? RenderProfileCapture.Tag(commandBuffer, eye == 0 ? RenderProfileCapture.LeftEye : RenderProfileCapture.RightEye)
				: null;
			renderViewport(program, commandBuffer, viewport, frameIndex);
		}

		private static void RecordDeferredViews(Program program, CommandBuffer commandBuffer, int frameIndex, int eyes)
		{
			if (eyes == 0 || ModInit.openxr is not { } xr) return;
			var ivaLighting = xr.ScenePrepass.IvaLighting;
			ivaLighting.BeginRecording(commandBuffer, frameIndex, eyes);
			try { xr.SunShadows.RecordDeferredViews(xr, program, commandBuffer, frameIndex, eyes, RecordView); }
			finally { ivaLighting.EndRecording(); }
		}

		private static IEnumerable<CodeInstruction> DeferEyeViews(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
		{
			var codes = instructions.ToList();
			var viewDraw = renderViewport.Method;
			var endFrame = Target(typeof(GpuProfiler), nameof(GpuProfiler.EndFrame), [typeof(CommandBuffer)]);
			var endSun = Target(typeof(SunMap), nameof(SunMap.EndDepthPass), [typeof(CommandBuffer)]);
			var filterCascades = Target(typeof(CascadedShadowSystem), nameof(CascadedShadowSystem.DispatchPostFilterPass), [typeof(CommandBuffer)]);
			int viewIndex = codes.FindIndex(code => code.Calls(viewDraw));
			int endIndex = codes.FindIndex(code => code.Calls(endFrame));
			int sunIndex = codes.FindIndex(code => code.Calls(endSun));
			int cascadeIndex = codes.FindIndex(code => code.Calls(filterCascades));
			if (viewIndex < 4 || sunIndex <= viewIndex || cascadeIndex <= sunIndex || endIndex <= cascadeIndex + 2 ||
				endIndex + 3 != codes.Count - 1 ||
				codes.Count(code => code.Calls(viewDraw)) != 1 || codes.Count(code => code.Calls(endFrame)) != 1 ||
				codes.Count(code => code.Calls(endSun)) != 1 || codes.Count(code => code.Calls(filterCascades)) != 1 ||
				!codes[viewIndex - 4].IsLdarg(0) || !codes[viewIndex - 3].IsLdloc() || !codes[viewIndex - 1].IsLdloc() ||
				!codes[endIndex - 2].LoadsField(AccessTools.DeclaredField(typeof(Profiler), nameof(Profiler.Gpu))) ||
				codes[endIndex - 1].opcode != codes[viewIndex - 3].opcode ||
				!Equals(codes[endIndex - 1].operand, codes[viewIndex - 3].operand) ||
				codes[endIndex + 1].opcode != codes[endIndex - 1].opcode ||
				!Equals(codes[endIndex + 1].operand, codes[endIndex - 1].operand) ||
				codes[endIndex + 2].operand is not MethodInfo commandEnd ||
				commandEnd.DeclaringType != typeof(VkDeviceExtensions) || commandEnd.Name != nameof(VkDeviceExtensions.End) ||
				codes[endIndex + 3].opcode != OpCodes.Ret)
				throw new InvalidOperationException("Expected secondary views before Sun shadows and an open graphics command buffer after the desktop render.");

			var eyes = generator.DeclareLocal(typeof(int));
			// Record exactly the leased views encountered in this RenderGame call.
			// The desktop and other secondary views keep their native draw order.
			InsertBefore(codes, endIndex - 2, [new(OpCodes.Ldarg_0), new(codes[viewIndex - 3].opcode, codes[viewIndex - 3].operand),
				new(codes[viewIndex - 1].opcode, codes[viewIndex - 1].operand), new(OpCodes.Ldloc, eyes),
				CodeInstruction.Call(typeof(EyeRenderOrderPatches), nameof(RecordDeferredViews))]);
			codes[viewIndex].opcode = OpCodes.Call;
			codes[viewIndex].operand = AccessTools.DeclaredMethod(typeof(EyeRenderOrderPatches), nameof(RecordOrDefer));
			InsertBefore(codes, viewIndex, [new(OpCodes.Ldloca, eyes)]);
			return codes;
		}

		internal static void InsertBefore(List<CodeInstruction> codes, int index, CodeInstruction[] inserted)
		{
			inserted[0].labels.AddRange(codes[index].labels);
			inserted[0].blocks.AddRange(codes[index].blocks);
			codes[index].labels.Clear();
			codes[index].blocks.Clear();
			codes.InsertRange(index, inserted);
		}
	}
}
