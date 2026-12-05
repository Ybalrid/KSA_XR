using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA.Rendering;
using KSA.Rendering.Particles;
using KSA.Rendering.Particles.MeshBuffers;
using RenderCore;
using RenderCore.Systems;
using ParticleSystem = KSA.Rendering.Particles.ParticleSystem<KSA.Rendering.Particles.ParticleUpdateData, KSA.Rendering.Particles.ParticleRenderData>;
using RasterParticleRenderer = KSA.Rendering.Particles.ParticleRenderer<KSA.Rendering.Particles.ParticleUpdateData, KSA.Rendering.Particles.ParticleRenderData>;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class ParticlePass
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, DeviceVector[]> DrawCommands =
				AccessTools.FieldRefAccess<RasterParticleRenderer, DeviceVector[]>("_drawCommandVectors");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, VkPipeline> Pipeline =
				AccessTools.FieldRefAccess<RasterParticleRenderer, VkPipeline>("_pipeline");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, VkPipelineLayout> PipelineLayout =
				AccessTools.FieldRefAccess<RasterParticleRenderer, VkPipelineLayout>("_pipelineLayout");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, VkDescriptorSet[]> ParticleSets =
				AccessTools.FieldRefAccess<RasterParticleRenderer, VkDescriptorSet[]>("_renderBufferDescriptorSets");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, VkDescriptorSet[]> ExtraSets =
				AccessTools.FieldRefAccess<RasterParticleRenderer, VkDescriptorSet[]>("_extraDescriptorSets");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, ParticleMeshBuffer> Meshes =
				AccessTools.FieldRefAccess<RasterParticleRenderer, ParticleMeshBuffer>("_meshBuffer");
			internal static readonly AccessTools.FieldRef<RasterParticleRenderer, bool> SamplesDepth =
				AccessTools.FieldRefAccess<RasterParticleRenderer, bool>("_useDepthTexture");
			internal static readonly AccessTools.FieldRef<RenderTarget, bool> PreservesMsaa =
				AccessTools.FieldRefAccess<RenderTarget, bool>("_preserveMultisampleAttachments");
			internal static readonly AccessTools.FieldRef<ByteSize> GlobalStride =
				AccessTools.StaticFieldRefAccess<ByteSize>(AccessTools.DeclaredField(typeof(GlobalShaderBindings), "_frameStride"));
			internal static readonly AccessTools.FieldRef<ByteSize> CameraOffset =
				AccessTools.StaticFieldRefAccess<ByteSize>(AccessTools.DeclaredField(typeof(GlobalShaderBindings), "_cameraOffset"));
		}

		private sealed class EyeUniforms : IDisposable
		{
			private readonly DescriptorPoolEx pool;
			private readonly TransientVkBuffer buffer;
			private readonly VkDescriptorSet[] sets;
			internal readonly Renderer Renderer;
			internal readonly DescriptorSetLayoutEx Layout;
			internal readonly ByteSize Stride;

			internal unsafe EyeUniforms(Program program, Renderer renderer, DescriptorSetLayoutEx layout, ByteSize stride)
			{
				Renderer = renderer;
				Layout = layout;
				Stride = stride;
				int count = 2 * renderer.MaxFramesInFlight;
				sets = new VkDescriptorSet[count];
				var alignment = Utils.MinUniformBufferOffsetAlignment;
				var device = renderer.Device;
				buffer = new TransientVkBuffer(renderer, stride * count, alignment, program.RenderGlobals.Allocator, VkBufferUsageFlags.UniformBufferBit);
				try
				{
					pool = device.CreateDescriptorPool(new DescriptorPoolEx.CreateInfo
					{
						MaxSets = count,
						PoolSizes = [
							new VkDescriptorPoolSize { Type = VkDescriptorType.UniformBuffer, DescriptorCount = 2 * count },
							new VkDescriptorPoolSize { Type = VkDescriptorType.StorageBuffer, DescriptorCount = count }]
					}, null);
					for (int slot = 0; slot < count; ++slot)
					{
						sets[slot] = device.AllocateDescriptorSet(pool, layout);
						var info = new VkDescriptorBufferInfo { Buffer = buffer.Buffer, Offset = stride * slot, Range = stride };
						var write = new VkWriteDescriptorSet
						{
							DstSet = sets[slot], DstBinding = GlobalShaderBindings.BindingGlobalUbo,
							DescriptorType = VkDescriptorType.UniformBuffer, DescriptorCount = 1, BufferInfo = &info
						};
						device.UpdateDescriptorSets(new ReadOnlySpan<VkWriteDescriptorSet>(in write), default);
					}
				}
				catch
				{
					pool?.Dispose();
					buffer.Dispose();
					throw;
				}
			}

			internal VkDescriptorSet Write(int frameIndex, int eye, int desktopSlot, in UboCameraData camera)
			{
				int slot = 2 * frameIndex + eye;
				var memory = buffer.MappedMemory.Offset(Stride * slot);
				// Binding zero starts with the camera and also contains lighting and
				// celestial data in the same origin as the native particle instances.
				ref byte globals = ref Unsafe.As<UboCameraData, byte>(ref GlobalShaderBindings.CameraData(desktopSlot));
				MemoryMarshal.CreateReadOnlySpan(ref globals, checked((int)(ulong)Stride)).CopyTo(memory.AsSpan<byte>());
				memory.As<UboCameraData>() = camera;

				var desktopSet = GlobalShaderBindings.DescriptorSet(desktopSlot);
				var set = sets[slot];
				Span<VkCopyDescriptorSet> copies = [
					CopyBinding(desktopSet, set, GlobalShaderBindings.BindingConstants),
					CopyBinding(desktopSet, set, GlobalShaderBindings.BindingSunTransmittance)];
				Renderer.Device.UpdateDescriptorSets(default(ReadOnlySpan<VkWriteDescriptorSet>), copies);
				return set;
			}

			private static VkCopyDescriptorSet CopyBinding(VkDescriptorSet source, VkDescriptorSet destination, int binding) =>
				new() { SrcSet = source, DstSet = destination, SrcBinding = binding, DstBinding = binding, DescriptorCount = 1 };

			public void Dispose()
			{
				pool.Dispose();
				buffer.Dispose();
			}
		}

		private readonly record struct Simulation(ParticleSystem System, ulong Frame, int FrameIndex, CommandBuffer CommandBuffer,
			double3 Origin, int ShaderSlot);
		private readonly record struct EyeBinding(ulong Frame, RenderTarget Target, VkDescriptorSet Set);
		private readonly EyeBinding[] bindings = new EyeBinding[2];
		private Simulation? simulation;
		private EyeUniforms? uniforms;
		private bool failed;

		internal bool HasResources => uniforms != null;

		internal void CaptureUpdate(ParticleSystem system, CommandBuffer commandBuffer, int frameIndex, IViewport desktop) =>
			simulation = new(system, Program.FrameNumber, frameIndex, commandBuffer, desktop.GetCamera().PositionEcl, desktop.ShaderSlot);

		internal bool NeedsEyeView(ParticleSystem system, int frameIndex) => !failed &&
			(HasOpaque(system, frameIndex) || ActiveRaster(system.BillboardRenderer, frameIndex) != null);

		private static bool HasOpaque(ParticleSystem system, int frameIndex) =>
			ActiveRaster(system.SimpleColorRenderer, frameIndex) != null || ActiveRaster(system.PbrRenderer, frameIndex) != null ||
			ActiveRaster(system.PlanetColorRenderer, frameIndex) != null || ActiveRaster(system.PbrNoCullRenderer, frameIndex) != null;

		private static RasterParticleRenderer? ActiveRaster(IParticleRenderer renderer, int frameIndex)
		{
			if (renderer is not RasterParticleRenderer raster || NativeFields.SamplesDepth(raster)) return null;
			var commands = NativeFields.DrawCommands(raster);
			return (uint)frameIndex < (uint)commands.Length && commands[frameIndex].ElementCount != 0 ? raster : null;
		}

		internal void Record(OpenXR xr, Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex, bool translucent)
		{
			if (failed || simulation is not { } current || current.Frame != Program.FrameNumber ||
				current.FrameIndex != frameIndex || current.CommandBuffer.VkHandle != commandBuffer.VkHandle ||
				!ReferenceEquals(current.System, program.ParticleSystem) ||
				!xr.TryGetStereoEye(viewport, out int eye, out _) || !GameSettings.Current.Graphics.Particles) return;

			var target = viewport.OffscreenTarget;
			var system = current.System;
			if (!translucent)
			{
				bindings[eye] = default;
				if (!NeedsEyeView(system, frameIndex) || !AttachmentsMatch(viewport, target, Program.OffscreenTarget)) return;
				var set = PrepareBinding(program, viewport, eye, current);
				if (set.VkHandle == 0) return;
				bindings[eye] = new(current.Frame, target, set);
				if (!HasOpaque(system, frameIndex)) return;
			}
			else if (ActiveRaster(system.BillboardRenderer, frameIndex) == null)
				return;

			var binding = bindings[eye];
			if (binding.Frame != current.Frame || !ReferenceEquals(binding.Target, target)) return;

			// Native particle draw helpers use the desktop target and render area.
			// Reuse their pipelines and draw buffers inside the eye's load/resolve scope.
			target.BeginRendering(commandBuffer, default, default, VkAttachmentLoadOp.Load, VkAttachmentLoadOp.Load);
			try
			{
				Program.SetViewport(commandBuffer);
				if (translucent)
					Draw(system.BillboardRenderer, commandBuffer, frameIndex, binding.Set);
				else
				{
					Draw(system.SimpleColorRenderer, commandBuffer, frameIndex, binding.Set);
					Draw(system.PbrRenderer, commandBuffer, frameIndex, binding.Set);
					Draw(system.PlanetColorRenderer, commandBuffer, frameIndex, binding.Set);
					Draw(system.PbrNoCullRenderer, commandBuffer, frameIndex, binding.Set);
				}
			}
			finally
			{
				target.EndRendering(commandBuffer, ImageBarrierInfo.Presets.ColorAttachmentWrite, ImageBarrierInfo.Presets.DepthStencilAttachmentWrite);
			}
		}

		private static bool AttachmentsMatch(IViewport viewport, RenderTarget eye, RenderTarget desktop)
		{
			var samples = GameSettings.GetSampleCount();
			return eye.ColorAttachment is { } color && eye.DepthAttachment is { } depth &&
				desktop.ColorAttachment is { } desktopColor && desktop.DepthAttachment is { } desktopDepth &&
				color.Format == desktopColor.Format && depth.Format == desktopDepth.Format &&
				color.Samples == samples && depth.Samples == samples &&
				(samples == VkSampleCountFlags._1Bit || NativeFields.PreservesMsaa(eye)) &&
				color.Width == viewport.Width && color.Height == viewport.Height &&
				depth.Width == viewport.Width && depth.Height == viewport.Height;
		}

		private VkDescriptorSet PrepareBinding(Program program, IViewport viewport, int eye, Simulation current)
		{
			try
			{
				var renderer = Program.GetRenderer();
				var layout = GlobalShaderBindings.DescriptorSetLayout;
				var stride = NativeFields.GlobalStride();
				if ((uint)current.FrameIndex >= (uint)renderer.MaxFramesInFlight ||
					NativeFields.CameraOffset() != ByteSize.Zero || stride < ByteSize.Of<UboCameraData>())
					throw new InvalidOperationException("XR particles need a compatible KSA global uniform block and resource slot.");

				if (uniforms == null || !ReferenceEquals(uniforms.Renderer, renderer) ||
					!ReferenceEquals(uniforms.Layout, layout) || uniforms.Stride != stride)
				{
					if (uniforms != null)
					{
						uniforms.Renderer.Device.WaitIdle();
						uniforms.Dispose();
						uniforms = null;
					}
					uniforms = new EyeUniforms(program, renderer, layout, stride);
					Logger.message("Allocated per-eye particle uniform slots.");
				}

				var camera = RebaseCamera(GlobalShaderBindings.CameraData(viewport.ShaderSlot),
					current.Origin - viewport.GetCamera().PositionEcl);
				return uniforms.Write(current.FrameIndex, eye, current.ShaderSlot, camera);
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR particle uniforms could not be prepared. {error}");
				return default;
			}
		}

		private static UboCameraData RebaseCamera(UboCameraData camera, double3 originDelta)
		{
			// Particle transforms are relative to the desktop camera in ECL.
			// Translate into the eye origin before applying its row-vector matrices.
			var delta = float3.Pack(originDelta, Pack.Float.Truncate);
			var translation = float4x4.CreateTranslation(delta);
			camera.View = translation * camera.View;
			camera.ViewProjection = translation * camera.ViewProjection;
			camera.InverseView *= float4x4.CreateTranslation(-delta);
			return camera;
		}

		private static void Draw(IParticleRenderer renderer, CommandBuffer commandBuffer, int frameIndex, VkDescriptorSet globalSet)
		{
			if (ActiveRaster(renderer, frameIndex) is not { } raster) return;
			var commands = NativeFields.DrawCommands(raster)[frameIndex];
			var extraSets = NativeFields.ExtraSets(raster);
			Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[3 + extraSets.Length];
			sets[0] = globalSet;
			sets[1] = Program.Instance.TextureSystem.DescriptorSet;
			sets[2] = NativeFields.ParticleSets(raster)[frameIndex];
			extraSets.AsSpan().CopyTo(sets[3..]);

			commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, NativeFields.Pipeline(raster));
			commandBuffer.BindDescriptorSets(VkPipelineBindPoint.Graphics, NativeFields.PipelineLayout(raster), 0,
				(ReadOnlySpan<VkDescriptorSet>)sets, default(Span<ByteSize32>));
			NativeFields.Meshes(raster).BindBuffers(commandBuffer);
			commandBuffer.DrawIndexedIndirect(commands.VkBuffer, commands.Offset, commands.ElementCount, ByteSize.Of<VkDrawIndexedIndirectCommand>());
		}

		// The caller waits for the device before releasing a session's uniforms.
		internal void Clear()
		{
			uniforms?.Dispose();
			uniforms = null;
			simulation = null;
			Array.Clear(bindings);
			failed = false;
		}
	}

	internal static class ParticlePassPatches
	{
		private static bool installed;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.particles");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ParticlePass.NativeFields).TypeHandle);
				harmony.Patch(Target(typeof(Program), "RenderGame", [typeof(AcquiredFrame), typeof(double)]),
					transpiler: Hook(nameof(CaptureParticleUpdate)));
				var insert = Hook(nameof(InsertParticleDraws));
				insert.priority = Priority.Last; // Ocean and exhaust first match KSA's original atmosphere block.
				harmony.Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]), transpiler: insert);
				return installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR particle patches could not be installed. {error}");
				return false;
			}
		}

		internal static bool NeedsEyeView(Program program, int frameIndex) => installed &&
			ModInit.openxr is { } xr && program.ParticleSystem is { } system && GameSettings.Current.Graphics.Particles &&
			xr.Particles.NeedsEyeView(system, frameIndex);

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(ParticlePassPatches), name));

		private static void UpdateAndCapture(ParticleSystem system, CommandBuffer commandBuffer, float dt, int frameIndex)
		{
			system.UpdateParticles(commandBuffer, dt, frameIndex);
			if (ModInit.openxr is { } xr && xr.GetEyeViewport(0) is { } eye && xr.TryGetStereoEye(eye, out _, out _))
				xr.Particles.CaptureUpdate(system, commandBuffer, frameIndex, Program.MainViewport);
		}

		private static void RecordOpaque(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr)
				xr.Particles.Record(xr, program, commandBuffer, viewport, frameIndex, translucent: false);
		}

		private static void RecordTranslucent(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr)
				xr.Particles.Record(xr, program, commandBuffer, viewport, frameIndex, translucent: true);
		}

		private static IEnumerable<CodeInstruction> CaptureParticleUpdate(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var update = Target(typeof(ParticleSystem), nameof(ParticleSystem.UpdateParticles), [typeof(CommandBuffer), typeof(float), typeof(int)]);
			var matches = codes.Where(code => code.Calls(update)).ToArray();
			if (matches.Length != 1) throw new InvalidOperationException("Expected one native particle update in RenderGame.");
			matches[0].opcode = OpCodes.Call;
			matches[0].operand = AccessTools.DeclaredMethod(typeof(ParticlePassPatches), nameof(UpdateAndCapture));
			return codes;
		}

		private static IEnumerable<CodeInstruction> InsertParticleDraws(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var endOpaque = Target(typeof(RenderTarget), nameof(RenderTarget.EndRendering),
				[typeof(CommandBuffer), typeof(ImageBarrierInfo), typeof(ImageBarrierInfo)]);
			var opaque = Target(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.RenderMainPass), [typeof(IViewport), typeof(CommandBuffer)]);
			var translucency = Target(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.RenderTranslucencyPass),
				[typeof(IViewport), typeof(CommandBuffer), typeof(bool)]);
			var resolve = Target(typeof(RenderTarget), nameof(RenderTarget.ResolveAttachments), [typeof(CommandBuffer), typeof(bool)]);
			int opaqueEnd = codes.FindIndex(code => code.Calls(endOpaque));
			int translucentEnd = codes.FindIndex(code => code.Calls(translucency));
			int resolveIndex = codes.FindIndex(code => code.Calls(resolve));
			if (opaqueEnd < 0 || translucentEnd <= opaqueEnd || resolveIndex <= translucentEnd ||
				codes.Count(code => code.Calls(translucency)) != 1 ||
				!codes.Take(opaqueEnd).Any(code => code.Calls(opaque)))
				throw new InvalidOperationException("Expected the secondary opaque and translucency passes before the final resolve.");

			InsertAfter(translucentEnd, nameof(RecordTranslucent));
			InsertAfter(opaqueEnd, nameof(RecordOpaque));
			return codes;

			void InsertAfter(int index, string draw) => codes.InsertRange(index + 1,
				[new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
					CodeInstruction.Call(typeof(ParticlePassPatches), draw)]);
		}
	}
}
