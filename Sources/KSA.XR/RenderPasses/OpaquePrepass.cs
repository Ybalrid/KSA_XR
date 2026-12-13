using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Atmosphere.Rendering;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using Barriers = KSA.Rendering.ImageBarrierInfo.Presets;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class OpaquePrepass
	{
		private Renderer? renderer;
		private PrePassRenderer? owner;
		private RenderingInfo? template;
		private (EyeOpaquePrepassData Left, EyeOpaquePrepassData Right)? eyes;
		private (AmbientOcclusionPass Left, AmbientOcclusionPass Right)? occlusion;
		private (CloudShadowPass Left, CloudShadowPass Right)? cloudShadows;
		private (ClusteredLightPass Left, ClusteredLightPass Right)? clusteredLighting;
		private GameSettings.AmbientOcclusionQuality aoQuality;
		private ulong? preparedFrame;
		private bool failed;
		private bool aoFailed;
		private CloudShadowPass.CloudInputs? failedCloudInputs;
		private CloudShadowPass.VolumeSample? cloudVolume;
		private ClusteredLightSystem? failedLightSystem;
		private ClusteredLightPass.ShadowSample? localShadows;

		internal bool HasResources => eyes.HasValue;
		internal IvaRaytracing IvaLighting { get; } = new();

		internal void Prepare(Renderer currentRenderer, IViewport? left, IViewport? right)
		{
			preparedFrame = null;
			cloudVolume = null;
			localShadows = null;
			IvaLighting.ResetFrame();
			bool editor = Program.EditorFlag;
			var useAo = !editor && AmbientOcclusionPatches.Installed && GameSettings.ShowAmbientOcclusion();
			var cloudInputs = !editor && CloudShadowPassPatches.Installed && GameSettings.ShowClouds() &&
				GameSettings.Current.Graphics.CloudShadows != GameSettings.CloudShadows.Off && Program.Instance is { } program
				? CloudShadowPass.FindInputs(program, left) ?? CloudShadowPass.FindInputs(program, right)
				: null;
			var lightSystem = ClusteredLightPassPatches.Installed ? Program.LightSystem as ClusteredLightSystem : null;
			var raytracing = editor ? null : IvaRaytracing.GetSource();
			if (!useAo && cloudInputs == null && lightSystem == null && raytracing == null)
			{
				if (!editor) ReleaseWhenIdle();
				return;
			}

			if (failed || left == null || right == null ||
				Program.Instance.PrePassRenderer is not { OpaquePrePassData: { RenderingInfo: { } info } source } currentOwner ||
				left.OffscreenTarget?.ColorAttachment is not { } leftColor || right.OffscreenTarget?.ColorAttachment is not { } rightColor ||
				PartModelRenderer.PrePassData.Pipeline.VkHandle == 0 || PartModelRenderer.PrePassData.PipelineDynamic.VkHandle == 0)
				return;

			var leftSize = left.Size;
			var rightSize = right.Size;
			if (!MatchesColor(leftColor, leftSize, info) || !MatchesColor(rightColor, rightSize, info)) return;

			if (eyes is not { } pair || !ReferenceEquals(renderer, currentRenderer) || !ReferenceEquals(owner, currentOwner) ||
				!ReferenceEquals(template, info) || !Matches(pair.Left, leftColor, leftSize) || !Matches(pair.Right, rightColor, rightSize))
			{
				try
				{
					ReleaseWhenIdle();
					eyes = CreatePair(eye => eye == 0
						? CreateEye(leftColor, leftSize, "XR Left opaque prepass")
						: CreateEye(rightColor, rightSize, "XR Right opaque prepass"));
					renderer = currentRenderer;
					owner = currentOwner;
					template = info;
				}
				catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
				{
					failed = true;
					Logger.error($"XR opaque prepass resources could not be prepared. {error}");
					return;
				}
			}

			PrepareClusteredLighting(lightSystem);
			if (!editor)
			{
				PrepareAmbientOcclusion(useAo);
				PrepareCloudShadows(cloudInputs);
				var targets = eyes!.Value;
				IvaLighting.Prepare(currentRenderer, raytracing, left, right, targets.Left, targets.Right, currentOwner);
			}
			if (clusteredLighting.HasValue || (!editor && (occlusion.HasValue || cloudShadows.HasValue || IvaLighting.NeedsDeferredEyes)))
				preparedFrame = Program.FrameNumber;

			EyeOpaquePrepassData CreateEye(RenderImage color, int2 size, string name) =>
				EyePrepassTargets.Create(currentRenderer, new EyeOpaquePrepassData(name, color), source, size, name);
		}

		private void PrepareClusteredLighting(ClusteredLightSystem? source)
		{
			if (!ReferenceEquals(failedLightSystem, source)) failedLightSystem = null;
			try
			{
				if (clusteredLighting is { } active && !ReferenceEquals(active.Left.Source, source))
				{
					renderer!.Device.WaitIdle();
					DisposePair(ref clusteredLighting);
				}
				if (source == null || failedLightSystem != null || clusteredLighting.HasValue || eyes is not { } pair) return;

				clusteredLighting = CreatePair<ClusteredLightPass>(eye => new(eye == 0 ? pair.Left : pair.Right, source));
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				failedLightSystem = source;
				Logger.error($"XR clustered lighting resources could not be prepared. {error}");
			}
		}

		private void PrepareCloudShadows(CloudShadowPass.CloudInputs? inputs)
		{
			if (failedCloudInputs != inputs) failedCloudInputs = null;
			try
			{
				if (cloudShadows is { } active && active.Left.Inputs != inputs)
				{
					renderer!.Device.WaitIdle();
					DisposePair(ref cloudShadows);
				}
				if (inputs is not { } source || failedCloudInputs.HasValue || cloudShadows.HasValue || eyes is not { } pair) return;

				cloudShadows = CreatePair<CloudShadowPass>(eye => new(renderer!, eye == 0 ? pair.Left : pair.Right, source));
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				failedCloudInputs = inputs;
				Logger.error($"XR screen-space cloud shadow resources could not be prepared. {error}");
			}
		}

		private void PrepareAmbientOcclusion(bool enabled)
		{
			var quality = GameSettings.Current.Graphics.AmbientOcclusionQuality;
			try
			{
				if (occlusion.HasValue && (!enabled || quality != aoQuality))
				{
					renderer!.Device.WaitIdle();
					DisposePair(ref occlusion);
				}
				if (!enabled || quality != aoQuality) aoFailed = false;
				if (!enabled || aoFailed || occlusion.HasValue || eyes is not { } pair) return;

				aoQuality = quality;
				occlusion = CreatePair<AmbientOcclusionPass>(eye => new(eye == 0 ? pair.Left : pair.Right));
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				aoFailed = true;
				Logger.error($"XR ambient occlusion resources could not be prepared. {error}");
			}
		}

		private static (T Left, T Right) CreatePair<T>(Func<int, T> create) where T : IDisposable
		{
			var left = create(0);
			try { return (left, create(1)); }
			catch
			{
				left.Dispose();
				throw;
			}
		}

		private static void DisposePair<T>(ref (T Left, T Right)? pair) where T : IDisposable
		{
			if (pair is not { } released) return;
			pair = null;
			try { released.Left.Dispose(); }
			finally { released.Right.Dispose(); }
		}

		private static bool MatchesColor(RenderImage color, int2 size, RenderingInfo info) =>
			size.X > 0 && size.Y > 0 && color.Width == size.X && color.Height == size.Y &&
			info.ColorFormats.Length == 4 && color.Format == info.ColorFormats[0] && color.Samples == info.SampleCount;

		private static bool Matches(EyeOpaquePrepassData target, RenderImage color, int2 size)
		{
			var extent = target.Extent;
			return ReferenceEquals(target.SceneColor, color) && extent.Width == size.X && extent.Height == size.Y;
		}

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			int eye = xr.GetRecordingEyeIndex(viewport);
			if (preparedFrame != Program.FrameNumber || eyes is not { } pair ||
				eye < 0 || !ReferenceEquals(Program.RenderedViewport, viewport) ||
				(uint)frameIndex >= (uint)renderer!.MaxFramesInFlight)
				return;

			var data = eye == 0 ? pair.Left : pair.Right;
			var size = viewport.Size;
			if (viewport.OffscreenTarget.ColorAttachment is not { } color || !Matches(data, color, size) ||
				!ReferenceEquals(template, owner!.OpaquePrePassData.RenderingInfo) || !MatchesColor(color, size, template!) ||
				(Program.CompositeViewportSizeOverride is { } viewportOverride && viewportOverride != size)) return;

			var lighting = clusteredLighting is { } clusters ? eye == 0 ? clusters.Left : clusters.Right : null;
			bool needsClusteredLighting = lighting?.NeedsPrepass(viewport) == true;
			// The editor enclosure shader samples the clustered irradiance images.
			// Keep the cached flight effects ready for the return to flight.
			bool editor = Program.EditorFlag;
			var skyShadows = editor ? null : cloudShadows;
			var ambientOcclusion = editor ? null : occlusion;
			var iva = editor ? null : IvaLighting.GetRecordingEye(viewport, commandBuffer, frameIndex);
			if (!needsClusteredLighting && !skyShadows.HasValue && !ambientOcclusion.HasValue && iva == null) return;

			ref var camera = ref GlobalShaderBindings.CameraData(viewport.ShaderSlot);
			using (RenderProfileCapture.Tag(commandBuffer, RenderProfileCapture.OpaquePrepass))
			{
				EyePrepassTargets.Native.BeginRendering(commandBuffer, data);
				try
				{
					Program.SetViewport(commandBuffer);
					DrawOpaqueGeometry(commandBuffer, viewport, frameIndex, camera, iva?.Parts);
				}
				finally { commandBuffer.EndRendering(); }
				var barriers = new BarrierBatch(stackalloc VkImageMemoryBarrier2[3]);
				barriers.Add(data.NormalTextureForSampling, Barriers.SampledReadVfc);
				barriers.Add(data.DepthTextureForSampling, Barriers.DepthSampledReadVfc);
				// Order the prepass clear before the secondary viewport clears the same color attachment.
				barriers.Add(color, Barriers.ColorAttachmentReadWrite, inForceBarrier: true);
				barriers.SubmitAndFlush(commandBuffer);
			}
			if (skyShadows is { } clouds)
				using (RenderProfileCapture.Tag(commandBuffer, RenderProfileCapture.CloudShadows))
					(eye == 0 ? clouds.Left : clouds.Right).Render(commandBuffer, viewport, frameIndex, cloudVolume);
			if (ambientOcclusion is { } ao)
				using (RenderProfileCapture.Tag(commandBuffer, RenderProfileCapture.AmbientOcclusion))
					(eye == 0 ? ao.Left : ao.Right).Render(commandBuffer, camera);
			if (needsClusteredLighting)
				using (RenderProfileCapture.Tag(commandBuffer, RenderProfileCapture.ClusteredLights))
					lighting!.Render(commandBuffer, viewport, frameIndex, localShadows);
			if (iva != null)
				using (RenderProfileCapture.Tag(commandBuffer, RenderProfileCapture.IvaRaytracing))
					IvaLighting.TraceEye(iva, eye, commandBuffer, frameIndex);
		}

		internal void RestoreClusteredLighting(int eye)
		{
			if (clusteredLighting is { } pair) (eye == 0 ? pair.Left : pair.Right).RestoreBinding();
		}

		internal bool NeedsLocalShadows(IViewport viewport, int eye) =>
			preparedFrame == Program.FrameNumber && clusteredLighting is { } pair &&
			(eye == 0 ? pair.Left : pair.Right).NeedsPrepass(viewport) && ClusteredLightPass.HasLocalShadows(pair.Left.Source);

		internal void CaptureLocalShadows(ClusteredLightSystem source, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			// The desktop shadow pass has recorded the depth-write to compute-read barrier.
			if (preparedFrame == Program.FrameNumber && clusteredLighting is { } pair && ReferenceEquals(pair.Left.Source, source) &&
				ReferenceEquals(viewport, Program.MainViewport) && ClusteredLightPass.HasLocalShadows(source))
				localShadows = new(source.ShadowMap, viewport.GetCamera().PositionEcl, Program.FrameNumber, frameIndex, commandBuffer);
		}

		internal bool NeedsCloudShadows(IViewport viewport, int eye) =>
			preparedFrame == Program.FrameNumber && cloudShadows is { } pair && (eye == 0 ? pair.Left : pair.Right).AppliesTo(viewport);

		internal void CaptureCloudShadows(CloudShadowsRenderer desktop, KeyHash body, int frameIndex, CloudLayerRenderData[] layers,
			int shaderSlot, CommandBuffer commandBuffer, IViewport viewport)
		{
			if (preparedFrame != Program.FrameNumber || cloudShadows is not { } pair) return;
			pair.Left.Capture(desktop, body, frameIndex, layers, shaderSlot, commandBuffer, viewport);
			pair.Right.Capture(desktop, body, frameIndex, layers, shaderSlot, commandBuffer, viewport);
		}

		internal void CaptureCloudShadowVolume(AtmosphericBody body, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (preparedFrame != Program.FrameNumber || !cloudShadows.HasValue) return;

			// The native update can swap its working volumes. Capture the handle
			// that KSA published for scene shading with its matching transform.
			ref var lighting = ref GlobalShaderBindings.LightingData(viewport.ShaderSlot);
			cloudVolume = lighting.CloudShadowVolumeHandle >= 0
				? new(body, frameIndex, commandBuffer, viewport.GetCamera().PositionEcl,
					lighting.CloudShadowVolumeHandle, lighting.EgoToCloudShadowVolume, lighting.CloudShadowVolumeOrigin,
					lighting.CloudShadowBottomRadius, lighting.CloudShadowTopRadius)
				: null;
		}

		internal VkDescriptorSet GetAmbientOcclusionSet(int eye) =>
			preparedFrame == Program.FrameNumber && occlusion is { } pair
				? (eye == 0 ? pair.Left : pair.Right).GetSamplingSet()
				: default;

		private static void DrawOpaqueGeometry(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, in UboCameraData camera,
			IvaRaytracedParts? iva)
		{
			var terrain = viewport.HasAny(ViewportOptionFlags.RenderTerrain) ? Program.GetPlanetRenderer() : null;
			if (terrain != null)
			{
				var viewData = terrain.ViewportData(viewport);
				bool renderedInPrePass = viewData.RenderedInPrePass;
				// The color pass can use depth-equal only when terrain has written
				// to its depth attachment. This draw writes to the eye prepass target.
				try { terrain.RenderPrePass(commandBuffer, viewport, frameIndex); }
				finally { viewData.RenderedInPrePass = renderedInPrePass; }
			}

			if (viewport.HasAny(ViewportOptionFlags.RenderPartModels))
			{
				if (iva != null) iva.DrawOpaquePrepass(commandBuffer, viewport, frameIndex);
				else PartModelRenderer.PrePassData.WriteCommands(commandBuffer, viewport, frameIndex);
			}
			StaticObjectRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);
			GenericMeshRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);
			SplineRenderer.WriteCommandsPrePass(commandBuffer, viewport, frameIndex);

			if (Program.Instance.SuperMeshRenderSystem is { } meshes)
			{
				meshes.SetCamMatrices(camera.View, camera.Projection);
				meshes.RenderOpaquePrePass(viewport, commandBuffer);
			}
			terrain?.RenderClutterDepthNormalPrePass(commandBuffer, viewport, frameIndex);
		}

		private void ReleaseWhenIdle()
		{
			if (HasResources) renderer!.Device.WaitIdle();
			Clear();
		}

		// Program.Dispose waits for the device before disposing its prepass renderer.
		internal void Release(PrePassRenderer disposed)
		{
			if (ReferenceEquals(owner, disposed)) Clear();
		}

		internal void Clear()
		{
			renderer = null;
			owner = null;
			template = null;
			preparedFrame = null;
			cloudVolume = null;
			localShadows = null;
			failed = false;
			aoFailed = false;
			failedCloudInputs = null;
			failedLightSystem = null;
			try { IvaLighting.Clear(); }
			finally
			{
				try { DisposePair(ref clusteredLighting); }
				finally
				{
					try { DisposePair(ref cloudShadows); }
					finally
					{
						try { DisposePair(ref occlusion); }
						finally { DisposePair(ref eyes); }
					}
				}
			}
		}
	}

	internal static class OpaquePrepassPatches
	{
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.opaquePrepass");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(EyePrepassTargets.Native).TypeHandle);
				var render = AccessTools.DeclaredMethod(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					?? throw new MissingMethodException(typeof(Program).FullName, "RenderViewport");
				harmony.Patch(render, transpiler: Hook(nameof(InsertPrepass)));
				harmony.Patch(AccessTools.DeclaredMethod(typeof(PrePassRenderer), nameof(PrePassRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR opaque prepass patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(OpaquePrepassPatches), name));

		private static void Release(PrePassRenderer __instance) => ModInit.openxr?.ScenePrepass.Release(__instance);

		private static void Record(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr) xr.ScenePrepass.Record(xr, commandBuffer, viewport, frameIndex);
		}

		private static IEnumerable<CodeInstruction> InsertPrepass(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var transition = AccessTools.DeclaredMethod(typeof(AtmosphereRenderer), nameof(AtmosphereRenderer.TransitionLuts),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo)]);
			int index = Enumerable.Range(1, codes.Count - 2).SingleOrDefault(i => codes[i - 1].Calls(transition) &&
				codes[i].IsLdarg(2) && codes[i + 1].LoadsConstant((long)ViewportOptionFlags.RenderTerrain));
			if (index == 0)
				throw new InvalidOperationException("Expected the LUT transition before the secondary viewport's terrain depth gate.");

			// Record in the native eye command buffer, before either the optional
			// clutter depth pass or the opaque color pass begins rendering.
			var first = new CodeInstruction(OpCodes.Ldarg_1);
			first.labels.AddRange(codes[index].labels);
			first.blocks.AddRange(codes[index].blocks);
			codes[index].labels.Clear();
			codes[index].blocks.Clear();
			codes.InsertRange(index, [first, new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
				new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(OpaquePrepassPatches), nameof(Record)))]);
			return codes;
		}
	}
}
