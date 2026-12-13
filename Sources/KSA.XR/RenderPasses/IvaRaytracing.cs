using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using KSA.Rendering.Raytracing;
using RenderCore;
using RenderCore.Systems;
using Renderer = Core.Renderer;
using Tlas = KSA.Rendering.Raytracing.RaytraceTlasSystem<KSA.Rendering.Raytracing.RaytracingRenderer.RayTraceInstance>;

namespace KSA.XR.RenderPasses
{
	internal sealed class IvaRaytracing
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Tlas, int> TlasIndex =
				AccessTools.FieldRefAccess<Tlas, int>("CurrentFrameIndex");
			internal static readonly AccessTools.FieldRef<Tlas, int[]> TlasPrimitiveCounts =
				AccessTools.FieldRefAccess<Tlas, int[]>("builtPrimitiveCount");
		}

		private readonly record struct Scene(ulong Frame, int FrameIndex, CommandBuffer CommandBuffer,
			double3 Origin, TransientVkBuffer InstanceData, VkBuffer InstanceBuffer, VkAccelerationStructureKHR AccelerationStructure, uint LightCount);

		private readonly RaytracePipeline.LightData[] lights = new RaytracePipeline.LightData[RaytracePipeline.MAX_LIGHTS];
		private readonly RaytracePipeline.UniformData[] views = new RaytracePipeline.UniformData[2];
		private (IvaRaytracingEye Left, IvaRaytracingEye Right)? eyes;
		private IvaRaytracingEye.Downscales scales;
		private Renderer? renderer;
		private RaytracingRenderer? source;
		private RenderingInfo? translucentTemplate;
		private ulong? preparedFrame;
		private Scene? scene;
		private Scene? recording;
		private int tracedEyes;
		private bool failed;

		internal static RaytracingRenderer? GetSource() =>
			IvaRaytracingPatches.Installed && Program.Instance is { IsRaytracingActive: true } program &&
			Program.MainViewport.Mode == CameraMode.IVA ? program.RaytracingRenderer : null;

		internal void Prepare(Renderer currentRenderer, RaytracingRenderer? currentSource, IViewport left, IViewport right,
			PrePassData leftPrepass, PrePassData rightPrepass, PrePassRenderer prepass)
		{
			if (currentSource?.RaytraceTlasSystem is not { } tlas || failed ||
				prepass.TranslucentPrePassData is not { RenderingInfo: { } translucentInfo } currentTranslucent ||
				PartModel.InstancesRayTrace.Count == 0) return;

			var buffer = tlas.GetInstanceBuffer();
			if (buffer.VkHandle == 0) return;
			var currentScales = IvaRaytracingEye.Downscales.From(currentSource);
			try
			{
				if (eyes is not { } pair || !ReferenceEquals(renderer, currentRenderer) || !ReferenceEquals(source, currentSource) ||
					!ReferenceEquals(translucentTemplate, translucentInfo) || scales != currentScales ||
					!pair.Left.Parts.ModelTablesMatch || !pair.Right.Parts.ModelTablesMatch ||
					!pair.Left.Matches(left, leftPrepass, tlas.InstanceDataBuffer, buffer) ||
					!pair.Right.Matches(right, rightPrepass, tlas.InstanceDataBuffer, buffer))
				{
					if (eyes.HasValue) renderer!.Device.WaitIdle();
					Clear();
					var program = Program.Instance;
					var first = new IvaRaytracingEye(program, currentRenderer, currentSource, left, leftPrepass,
						currentTranslucent, currentScales, "XR Left IVA");
					try
					{
						eyes = (first, new IvaRaytracingEye(program, currentRenderer, currentSource, right, rightPrepass,
							currentTranslucent, currentScales, "XR Right IVA"));
					}
					catch
					{
						first.Dispose();
						throw;
					}
					renderer = currentRenderer;
					source = currentSource;
					translucentTemplate = translucentInfo;
					scales = currentScales;
				}
				preparedFrame = Program.FrameNumber;
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				ReportPreparationFailure(error);
			}
		}

		internal bool NeedsDeferredEyes => preparedFrame == Program.FrameNumber;

		internal IvaRaytracedParts? PartsForPreparation(IViewport viewport, int frameIndex)
		{
			if (!NeedsDeferredEyes || eyes is not { } pair || (uint)frameIndex >= (uint)renderer!.MaxFramesInFlight) return null;
			var eye = ReferenceEquals(viewport, pair.Left.Viewport) ? pair.Left :
				ReferenceEquals(viewport, pair.Right.Viewport) ? pair.Right : null;
			return eye?.Parts;
		}

		internal void ReportPreparationFailure(Exception error)
		{
			failed = true;
			preparedFrame = null;
			Logger.error($"XR IVA ray-tracing preparation failed. {error}");
		}

		internal void Capture(RaytracingRenderer desktop, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (!NeedsDeferredEyes || !ReferenceEquals(source, desktop) || !ReferenceEquals(viewport, Program.MainViewport)) return;
			var tlas = desktop.RaytraceTlasSystem;
			int index = NativeFields.TlasIndex(tlas);
			if ((uint)index >= (uint)tlas.AccelerationStructures.Length || NativeFields.TlasPrimitiveCounts(tlas)[index] == 0) return;

			var pipeline = desktop.RaytracePipeline;
			uint lightCount = pipeline.LightCount;
			if (lightCount == 0 || lightCount > lights.Length || lightCount > pipeline.Lights.Length) return;
			pipeline.Lights.AsSpan(0, (int)lightCount).CopyTo(lights);
			scene = new(Program.FrameNumber, frameIndex, commandBuffer, viewport.GetCamera().PositionEcl,
				tlas.InstanceDataBuffer, tlas.GetInstanceBuffer(), tlas.AccelerationStructures[index].Handle, lightCount);
		}

		internal void BeginRecording(CommandBuffer commandBuffer, int frameIndex, int deferredEyes)
		{
			EndRecording();
			if (deferredEyes != 3 || !NeedsDeferredEyes || scene is not { } sample || eyes is not { } pair ||
				sample.Frame != Program.FrameNumber || sample.FrameIndex != frameIndex || sample.CommandBuffer.VkHandle != commandBuffer.VkHandle ||
				GetSource() is not { } desktop || !ReferenceEquals(source, desktop) ||
				!ReferenceEquals(sample.InstanceData, pair.Left.InstanceData) || !ReferenceEquals(sample.InstanceData, pair.Right.InstanceData) ||
				sample.InstanceBuffer.VkHandle != pair.Left.InstanceBuffer.VkHandle ||
				sample.InstanceBuffer.VkHandle != pair.Right.InstanceBuffer.VkHandle || sample.AccelerationStructure.VkHandle == 0 ||
				!pair.Left.Parts.Ready(frameIndex) || !pair.Right.Parts.Ready(frameIndex)) return;

			var tlas = desktop.RaytraceTlasSystem;
			int index = NativeFields.TlasIndex(tlas);
			if ((uint)index >= (uint)tlas.AccelerationStructures.Length || !ReferenceEquals(sample.InstanceData, tlas.InstanceDataBuffer) ||
				sample.InstanceBuffer.VkHandle != tlas.GetInstanceBuffer().VkHandle ||
				sample.AccelerationStructure.VkHandle != tlas.AccelerationStructures[index].Handle.VkHandle) return;

			var prepass = Program.Instance.PrePassRenderer;
			var target = Program.OffscreenTarget;
			if (!ReferenceEquals(translucentTemplate, prepass.TranslucentPrePassData.RenderingInfo) ||
				!pair.Left.CanRecord(target, prepass.OpaquePrePassData.RenderingInfo, translucentTemplate!) ||
				!pair.Right.CanRecord(target, prepass.OpaquePrePassData.RenderingInfo, translucentTemplate!) ||
				!PrepareView(pair.Left.Viewport, 0) || !PrepareView(pair.Right.Viewport, 1)) return;
			recording = sample;

			bool PrepareView(IViewport viewport, int eye)
			{
				if (!IvaRaytracingEye.TryGetRayMatrices(viewport.GetCamera(), sample.Origin, out var view, out var projection)) return false;
				views[eye] = new RaytracePipeline.UniformData
				{
					ViewInverse = view, ProjInverse = projection, LightPos = lights[0].LightPosRadius
				};
				return true;
			}
		}

		internal IvaRaytracingEye? GetRecordingEye(IViewport viewport, CommandBuffer commandBuffer, int? frameIndex = null, bool traced = false)
		{
			if (!ReferenceEquals(Program.RenderedViewport, viewport) || recording is not { } sample ||
				sample.CommandBuffer.VkHandle != commandBuffer.VkHandle || (frameIndex.HasValue && sample.FrameIndex != frameIndex.Value) ||
				sample.Frame != Program.FrameNumber || eyes is not { } pair) return null;
			if (ReferenceEquals(viewport, pair.Left.Viewport) && (!traced || (tracedEyes & 1) != 0)) return pair.Left;
			if (ReferenceEquals(viewport, pair.Right.Viewport) && (!traced || (tracedEyes & 2) != 0)) return pair.Right;
			return null;
		}

		internal void TraceEye(IvaRaytracingEye eye, int index, CommandBuffer commandBuffer, int frameIndex)
		{
			EyePrepassTargets.Native.BeginRendering(commandBuffer, eye.Translucent);
			try
			{
				Program.SetViewport(commandBuffer);
				Program.Instance.SuperMeshRenderSystem?.RenderTranslucentPrePass(eye.Viewport, commandBuffer);
				eye.Parts.DrawGlassPrepass(commandBuffer, eye.Viewport, frameIndex);
			}
			finally { commandBuffer.EndRendering(); }

			eye.Record(commandBuffer, views[index], lights, recording!.Value.LightCount);
			tracedEyes |= 1 << index;
		}

		internal void EndRecording()
		{
			recording = null;
			tracedEyes = 0;
		}

		internal void ResetFrame()
		{
			preparedFrame = null;
			scene = null;
			EndRecording();
		}

		internal void Release(RaytracingRenderer desktop)
		{
			if (!ReferenceEquals(source, desktop)) return;
			if (eyes.HasValue) renderer!.Device.WaitIdle();
			Clear();
		}

		internal void Clear()
		{
			ResetFrame();
			renderer = null;
			source = null;
			translucentTemplate = null;
			failed = false;
			if (eyes is not { } pair) return;
			eyes = null;
			try { pair.Left.Dispose(); }
			finally { pair.Right.Dispose(); }
		}
	}

	internal static class IvaRaytracingPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.iva-raytracing");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(IvaRaytracing.NativeFields).TypeHandle);
				RuntimeHelpers.RunClassConstructor(typeof(IvaRaytracingEye.NativeFields).TypeHandle);
				Type[] viewDraw = [typeof(CommandBuffer), typeof(IViewport), typeof(int)];
				Type[] viewUpdate = [typeof(IViewport), typeof(int)];
				harmony.Patch(Target(typeof(RaytracingRenderer), nameof(RaytracingRenderer.RunRaytracePass), viewDraw),
					postfix: Hook(nameof(CaptureScene)));
				harmony.Patch(Target(typeof(RaytracingRenderer), nameof(RaytracingRenderer.Rebuild), []), prefix: Hook(nameof(Release)));
				harmony.Patch(Target(typeof(RaytracingRenderer), nameof(RaytracingRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				harmony.Patch(Target(typeof(RaytracingRenderer.RaytraceRasterizer),
					nameof(RaytracingRenderer.RaytraceRasterizer.RenderRasterization), viewDraw), transpiler: Hook(nameof(UseSecondaryLighting)));
				harmony.Patch(Target(typeof(PartModelRaytracingGlassData), nameof(PartModelRaytracingGlassData.WriteCommandsColor), viewDraw),
					transpiler: Hook(nameof(UseSecondaryLighting)));
				harmony.Patch(Target(typeof(PartModelRenderer), nameof(PartModelRenderer.UpdateRenderData), viewUpdate),
					prefix: Hook(nameof(CollectParts)), postfix: Hook(nameof(UploadMasks)));
				harmony.Patch(Target(typeof(PartModelRenderer), nameof(PartModelRenderer.UpdateDescriptorSets), viewUpdate),
					postfix: Hook(nameof(UpdatePartDescriptors)));
				harmony.Patch(Target(typeof(Program), "RenderViewport", viewDraw), transpiler: Hook(nameof(RouteOpaqueParts)));
				harmony.Patch(Target(typeof(MeshRenderTechnique), nameof(MeshRenderTechnique.Draw),
					[typeof(CommandBuffer), typeof(MeshDrawContext).MakeByRefType()]), prefix: Hook(nameof(UseEyeReceiver)),
					transpiler: Hook(nameof(RouteReceiverLights)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR IVA ray-tracing patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(IvaRaytracingPatches), name));

		private static void CaptureScene(RaytracingRenderer __instance, CommandBuffer __0, IViewport __1, int __2) =>
			ModInit.openxr?.ScenePrepass.IvaLighting.Capture(__instance, __0, __1, __2);

		private static void Release(RaytracingRenderer __instance) => ModInit.openxr?.ScenePrepass.IvaLighting.Release(__instance);

		private static IEnumerable<CodeInstruction> UseSecondaryLighting(IEnumerable<CodeInstruction> instructions) =>
			GlassPassPatches.RouteSecondaryLighting(instructions, OpCodes.Ldarg_2);

		private static void CollectParts(IViewport __0, int __1) => PrepareParts(__0, __1, static (parts, viewport, frame) => parts.Collect(viewport, frame));
		private static void UploadMasks(IViewport __0, int __1) => PrepareParts(__0, __1, static (parts, viewport, frame) => parts.UploadRasterMasks(viewport, frame));
		private static void UpdatePartDescriptors(IViewport __0, int __1) => PrepareParts(__0, __1, static (parts, _, frame) => parts.UpdateDescriptorSets(frame));

		private static void PrepareParts(IViewport viewport, int frameIndex, Action<IvaRaytracedParts, IViewport, int> update)
		{
			var lighting = ModInit.openxr?.ScenePrepass.IvaLighting;
			if (lighting?.PartsForPreparation(viewport, frameIndex) is not { } parts) return;
			try { update(parts, viewport, frameIndex); }
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				lighting.ReportPreparationFailure(error);
			}
		}

		private static void DrawOpaqueParts(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr?.ScenePrepass.IvaLighting.GetRecordingEye(viewport, commandBuffer, frameIndex, traced: true) is { } eye)
				eye.Parts.DrawOpaque(commandBuffer, viewport, frameIndex, eye.OpaqueSet);
			else PartModelRenderer.ColorData.WriteCommands(commandBuffer, viewport, frameIndex);
		}

		private static IEnumerable<CodeInstruction> RouteOpaqueParts(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var draw = Target(typeof(PartModelRenderer.ColorData), nameof(PartModelRenderer.ColorData.WriteCommands),
				[typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
			var matches = codes.Where(code => code.Calls(draw)).ToArray();
			if (matches.Length != 1) throw new InvalidOperationException("Expected one secondary opaque part color draw.");
			matches[0].opcode = OpCodes.Call;
			matches[0].operand = AccessTools.DeclaredMethod(typeof(IvaRaytracingPatches), nameof(DrawOpaqueParts));
			return codes;
		}

		private static bool UseEyeReceiver(MeshRenderTechnique __instance, CommandBuffer __0, in MeshDrawContext __1)
		{
			var program = Program.Instance;
			var viewport = Program.RenderedViewport;
			if (program?.RaytracingRenderer?.RasterizerOpaque is not { } raster ||
				viewport == null || viewport.ShaderSlot != __1.ViewportSlot ||
				ModInit.openxr?.ScenePrepass.IvaLighting.GetRecordingEye(viewport, __0, traced: true) is not { } eye)
				return true;

			var meshes = program.SuperMeshRenderSystem;
			var crew = program.CharacterRenderResources;
			var receiver = meshes != null && ReferenceEquals(__instance, meshes.MeshRendererSkinnedPbr) ? meshes.MeshRendererSkinnedPbrRaytraced :
				crew != null && ReferenceEquals(__instance, crew.FurRenderer) ? crew.FurRendererRaytraced : null;
			if (receiver == null || receiver.PipelineWrapper.Pipeline.VkHandle == 0) return true;

			// Buckets stay queued under their normal technique. Switch only the
			// native draw and its output set once the eye images are readable.
			var saved = raster.RaytracedOutputDescriptorSet;
			try
			{
				raster.RaytracedOutputDescriptorSet = eye.OpaqueSet;
				Program.SetViewport(__0);
				receiver.Draw(__0, __1);
			}
			finally { raster.RaytracedOutputDescriptorSet = saved; }
			return false;
		}

		private static void BindReceiverLights(ILightSystem lights, CommandBuffer commandBuffer, VkPipelineLayout layout,
			int binding, MeshRenderTechnique technique)
		{
			if (technique.RaytracedOutputSetBinding >= 0 && Program.RenderedViewport is { } viewport &&
				ModInit.openxr?.ScenePrepass.IvaLighting.GetRecordingEye(viewport, commandBuffer, traced: true) != null)
				lights.BindSecondaryDescriptorSet(commandBuffer, layout, binding);
			else lights.BindDescriptorSet(commandBuffer, layout, binding);
		}

		private static IEnumerable<CodeInstruction> RouteReceiverLights(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var bind = Target(typeof(ILightSystem), nameof(ILightSystem.BindDescriptorSet),
				[typeof(CommandBuffer), typeof(VkPipelineLayout), typeof(int)]);
			var matches = codes.Where(code => code.Calls(bind)).ToArray();
			if (matches.Length != 1) throw new InvalidOperationException("Expected one native mesh lighting bind.");
			var call = matches[0];
			var loadTechnique = new CodeInstruction(OpCodes.Ldarg_0);
			loadTechnique.MoveLabelsFrom(call);
			loadTechnique.MoveBlocksFrom(call);
			codes.Insert(codes.IndexOf(call), loadTechnique);
			call.opcode = OpCodes.Call;
			call.operand = AccessTools.DeclaredMethod(typeof(IvaRaytracingPatches), nameof(BindReceiverLights));
			return codes;
		}
	}
}
