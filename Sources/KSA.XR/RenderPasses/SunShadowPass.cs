using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using RenderCore;
using RenderCore.Systems;
using CascadeData = KSA.Rendering.Lighting.CascadedShadowMap.CascadeUboData;
using SunMap = KSA.Rendering.Lighting.SunShadowTechnique.SunShadowMap;
using TerrainData = KSA.Rendering.Lighting.SunShadowTechnique.RenderShadowData;

namespace KSA_XR.RenderPasses
{
	using KSA.XR;

	internal sealed class SunShadowPass
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<IViewport?> RenderedViewport =
				AccessTools.StaticFieldRefAccess<IViewport?>(AccessTools.DeclaredField(typeof(Program), "_renderedViewport"));
			internal static readonly AccessTools.FieldRef<CascadedShadowSystem, CascadedShadowMap> CascadeMap =
				AccessTools.FieldRefAccess<CascadedShadowSystem, CascadedShadowMap>("_cascadedShadowMap");
			internal static readonly AccessTools.FieldRef<CascadedShadowMap, PtrOwner<CascadeData>> CascadeUniforms =
				AccessTools.FieldRefAccess<CascadedShadowMap, PtrOwner<CascadeData>>("_cascadeData");
			internal static readonly AccessTools.FieldRef<SunMap, VkDescriptorSet> TerrainSet =
				AccessTools.FieldRefAccess<SunMap, VkDescriptorSet>("<MainSet>k__BackingField");
			internal static readonly AccessTools.FieldRef<SunMap, VkDescriptorSet> UnshadowedTerrainSet =
				AccessTools.FieldRefAccess<SunMap, VkDescriptorSet>("<UnshadowedMainSet>k__BackingField");
			internal static readonly AccessTools.FieldRef<CascadedShadowMap, VkDescriptorSet> CascadeSet =
				AccessTools.FieldRefAccess<CascadedShadowMap, VkDescriptorSet>("<DescriptorSet>k__BackingField");
			internal static readonly AccessTools.FieldRef<CascadedShadowMap, VkDescriptorSet> UnshadowedCascadeSet =
				AccessTools.FieldRefAccess<CascadedShadowMap, VkDescriptorSet>("<UnshadowedDescriptorSet>k__BackingField");
		}

		private readonly record struct Sample<TMap, T>(TMap Map, ulong Frame, int FrameIndex, double3 Origin, T Data)
			where TMap : class
		{
			internal bool Matches(ulong frame, int frameIndex) => Map != null && Frame == frame && FrameIndex == frameIndex;
		}

		private readonly record struct Binding(VkDescriptorSet Set, ByteSize Offset);
		private readonly record struct Bindings(Binding Main, Binding Unshadowed);

		private sealed class EyeUniforms<T> : IDisposable where T : unmanaged
		{
			private readonly TransientVkBuffer buffer;
			private readonly DescriptorPoolEx pool;
			private readonly ByteSize stride;
			private readonly VkDescriptorSet set;
			internal readonly DescriptorSetLayoutEx Layout;
			internal readonly int FramesInFlight;

			internal unsafe EyeUniforms(Program program, DescriptorSetLayoutEx layout, int framesInFlight)
			{
				Layout = layout;
				FramesInFlight = framesInFlight;
				var renderer = Program.GetRenderer();
				var device = renderer.Device;
				var alignment = Utils.MinUniformBufferOffsetAlignment;
				stride = ByteSize.Of<T>().AlignTo(alignment);
				buffer = new TransientVkBuffer(renderer, stride * (2 * framesInFlight), alignment,
					program.RenderGlobals.Allocator, VkBufferUsageFlags.UniformBufferBit);
				try
				{
					pool = device.CreateDescriptorPool(new DescriptorPoolEx.CreateInfo
					{
						MaxSets = 1,
						PoolSizes = [new VkDescriptorPoolSize { Type = VkDescriptorType.UniformBufferDynamic, DescriptorCount = 1 }]
					}, null);
					set = device.AllocateDescriptorSet(pool, layout);
					var info = new VkDescriptorBufferInfo { Buffer = buffer.Buffer, Range = ByteSize.Of<T>() };
					var write = new VkWriteDescriptorSet
					{
						DstSet = set, DescriptorCount = 1, DescriptorType = VkDescriptorType.UniformBufferDynamic, BufferInfo = &info
					};
					device.UpdateDescriptorSets(new ReadOnlySpan<VkWriteDescriptorSet>(in write), default);
				}
				catch
				{
					pool?.Dispose();
					buffer.Dispose();
					throw;
				}
			}

			internal Binding Write(int frameIndex, int eye, in T data)
			{
				// Follow the same fenced resource frame as KSA's shadow UBOs.
				var offset = stride * (2 * frameIndex + eye);
				var memory = buffer.MappedMemory.Offset(offset);
				memory.As<T>() = data;
				return new Binding(set, offset);
			}

			public void Dispose()
			{
				pool.Dispose();
				buffer.Dispose();
			}
		}

		private Sample<SunMap, TerrainData>? terrain;
		private Sample<CascadedShadowMap, CascadeData>? cascades;
		private EyeUniforms<TerrainData>? terrainUniforms;
		private EyeUniforms<CascadeData>? cascadeUniforms;
		private bool failed;

		internal bool HasResources => terrainUniforms != null || cascadeUniforms != null;

		internal void CaptureTerrain(SunMap map, Camera camera, in TerrainData data) =>
			terrain = new(map, Program.FrameNumber, Program.Instance.ResourceFrameIndex, camera.PositionEcl, data);

		internal void CaptureCascades(CascadedShadowMap map, Camera camera, int frameIndex) =>
			cascades = new(map, Program.FrameNumber, frameIndex, camera.PositionEcl, NativeFields.CascadeUniforms(map).Value);

		internal bool HasSamples(ulong frame, int frameIndex) => !failed &&
			(terrain?.Matches(frame, frameIndex) == true || cascades?.Matches(frame, frameIndex) == true);

		internal void RecordDeferredViews(OpenXR xr, Program program, CommandBuffer commandBuffer, int frameIndex, int eyes,
			Action<Program, CommandBuffer, IViewport, int> renderViewport)
		{
			var terrainSample = terrain.GetValueOrDefault();
			var cascadeSample = cascades.GetValueOrDefault();
			terrain = null;
			cascades = null;

			var frame = Program.FrameNumber;
			var terrainMap = terrainSample.Matches(frame, frameIndex) && ReferenceEquals(terrainSample.Map, Program.SunShadowSystem.TerrainShadowMap)
				? terrainSample.Map : null;
			var cascadeMap = cascadeSample.Matches(frame, frameIndex) && ReferenceEquals(cascadeSample.Map, NativeFields.CascadeMap(program.CascadedShadowSystem))
				? cascadeSample.Map : null;

			var renderer = Program.GetRenderer();
			int framesInFlight = renderer.MaxFramesInFlight;
			try
			{
				if ((uint)frameIndex >= (uint)framesInFlight)
					throw new InvalidOperationException("XR Sun shadows received an invalid KSA resource frame index.");

				if (terrainMap != null)
					EnsureUniforms(program, terrainMap.MainSetLayout, framesInFlight, ref terrainUniforms);
				if (cascadeMap != null)
					EnsureUniforms(program, cascadeMap.DescriptorSetLayout, framesInFlight, ref cascadeUniforms);
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				terrainMap = null;
				cascadeMap = null;
				Logger.error($"XR Sun shadow uniforms could not be prepared. {error}");
			}

			var desktopViewport = NativeFields.RenderedViewport();
			try
			{
				for (int eye = 0; eye < 2; ++eye)
				{
					if ((eyes & (1 << eye)) == 0 || xr.GetEyeViewport(eye) is not { } viewport ||
						!xr.TryGetStereoEye(viewport, out _, out _)) continue;

					var origin = viewport.GetCamera().PositionEcl;
					var terrainBinding = terrainMap == null ? default :
						terrainUniforms!.Write(frameIndex, eye, RebaseTerrain(terrainSample.Data, origin - terrainSample.Origin));
					var cascadeBinding = cascadeMap == null ? default :
						cascadeUniforms!.Write(frameIndex, eye, RebaseCascades(cascadeSample.Data, origin - cascadeSample.Origin));
					RecordEye(program, commandBuffer, viewport, frameIndex, renderViewport,
						terrainMap, terrainBinding, cascadeMap, cascadeBinding);
				}
			}
			finally
			{
				NativeFields.RenderedViewport() = desktopViewport;
			}
		}

		private static void EnsureUniforms<T>(Program program, DescriptorSetLayoutEx layout, int framesInFlight,
			ref EyeUniforms<T>? uniforms) where T : unmanaged
		{
			if (uniforms != null)
			{
				if (ReferenceEquals(uniforms.Layout, layout) && uniforms.FramesInFlight == framesInFlight) return;
				Program.GetRenderer().Device.WaitIdle();
				uniforms.Dispose();
				uniforms = null;
			}
			uniforms = new EyeUniforms<T>(program, layout, framesInFlight);
		}

		private static TerrainData RebaseTerrain(TerrainData data, double3 delta)
		{
			// Shader positions are relative to the eye in ECL. Move them into the
			// shadow camera's origin before the original light-space transform.
			var translation = float4x4.CreateTranslation(float3.Pack(delta, Pack.Float.Truncate));
			data.View = translation * data.View;
			data.ViewProj = translation * data.ViewProj;
			return data;
		}

		private static CascadeData RebaseCascades(CascadeData data, double3 delta)
		{
			var translation = float4x4.CreateTranslation(float3.Pack(delta, Pack.Float.Truncate));
			for (int i = 0; i < data.CascadeCount; ++i)
				data.Cascades[i].ViewProj = translation * data.Cascades[i].ViewProj;
			return data;
		}

		private static void RecordEye(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex,
			Action<Program, CommandBuffer, IViewport, int> renderViewport,
			SunMap? terrain, Binding terrainBinding, CascadedShadowMap? cascades, Binding cascadeBinding)
		{
			var savedTerrain = terrain == null ? default : new Bindings(
				new(terrain.MainSet, terrain.MainSetDynamicOffset), new(terrain.UnshadowedMainSet, terrain.UnshadowedMainSetDynamicOffset));
			var savedCascades = cascades == null ? default : new Bindings(
				new(cascades.DescriptorSet, cascades.DynamicOffset), new(cascades.UnshadowedDescriptorSet, cascades.UnshadowedDynamicOffset));
			try
			{
				// Keep the secondary forward pipelines. Replace the handles and offsets
				// read by native draws, including their usual unshadowed bindings.
				if (terrain != null) SetTerrainBindings(terrain, new(terrainBinding, terrainBinding));
				if (cascades != null) SetCascadeBindings(cascades, new(cascadeBinding, cascadeBinding));
				renderViewport(program, commandBuffer, viewport, frameIndex);
			}
			finally
			{
				if (cascades != null) SetCascadeBindings(cascades, savedCascades);
				if (terrain != null) SetTerrainBindings(terrain, savedTerrain);
			}
		}

		private static void SetTerrainBindings(SunMap map, Bindings bindings)
		{
			NativeFields.TerrainSet(map) = bindings.Main.Set;
			map.MainSetDynamicOffset = bindings.Main.Offset;
			NativeFields.UnshadowedTerrainSet(map) = bindings.Unshadowed.Set;
			map.UnshadowedMainSetDynamicOffset = bindings.Unshadowed.Offset;
		}

		private static void SetCascadeBindings(CascadedShadowMap map, Bindings bindings)
		{
			NativeFields.CascadeSet(map) = bindings.Main.Set;
			map.DynamicOffset = bindings.Main.Offset;
			NativeFields.UnshadowedCascadeSet(map) = bindings.Unshadowed.Set;
			map.UnshadowedDynamicOffset = bindings.Unshadowed.Offset;
		}

		internal void Clear()
		{
			cascadeUniforms?.Dispose();
			terrainUniforms?.Dispose();
			cascadeUniforms = null;
			terrainUniforms = null;
			terrain = null;
			cascades = null;
			failed = false;
		}
	}

	internal static class SunShadowPassPatches
	{
		private static Action<Program, CommandBuffer, IViewport, int> renderViewport = null!;

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.sun-shadows");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(SunShadowPass.NativeFields).TypeHandle);
				renderViewport = Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)])
					.CreateDelegate<Action<Program, CommandBuffer, IViewport, int>>();
				harmony.Patch(Target(typeof(SunShadowTechnique), "CalculateTerrainData", [typeof(Camera), typeof(float3),
					typeof(SunShadowTechnique.RenderVpMatrix).MakeByRefType(), typeof(TerrainData).MakeByRefType(),
					typeof(float3).MakeByRefType(), typeof(float).MakeByRefType()]), postfix: Hook(nameof(CaptureTerrain)));
				harmony.Patch(Target(typeof(CascadedShadowMap), nameof(CascadedShadowMap.UploadCascades),
					[typeof(Span<CascadedShadowMap.CascadeData>), typeof(CascadedShadowSystem.Settings), typeof(int)]),
					postfix: Hook(nameof(CaptureCascades)));
				harmony.Patch(Target(typeof(Program), "RenderGame", [typeof(AcquiredFrame), typeof(double)]),
					transpiler: Hook(nameof(DeferEyeViews)));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR Sun shadow patches could not be installed. {error}");
				return false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(SunShadowPassPatches), name));

		private static bool HaveStereoViews(OpenXR xr) =>
			xr.GetEyeViewport(0) is { } left && xr.TryGetStereoEye(left, out _, out _);

		private static void CaptureTerrain(SunShadowTechnique __instance, Camera __0, ref TerrainData __3, bool __result)
		{
			if (__result && ModInit.openxr is { } xr && HaveStereoViews(xr) &&
				ReferenceEquals(__instance, Program.SunShadowSystem) && GameSettings.ShowTerrainShadows() && __3.TextureHandle >= 0)
				xr.SunShadows.CaptureTerrain(__instance.TerrainShadowMap, __0, __3);
		}

		private static void CaptureCascades(CascadedShadowMap __instance, int __2)
		{
			if (ModInit.openxr is { } xr && HaveStereoViews(xr) &&
				(GameSettings.ShowTerrainShadows() || GameSettings.ShowVesselInCascadeShadows()) &&
				ReferenceEquals(__instance, SunShadowPass.NativeFields.CascadeMap(Program.GetCSMSystem())))
				xr.SunShadows.CaptureCascades(__instance, Program.RenderedViewport.GetCamera(), __2);
		}

		private static void RecordOrDefer(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex, ref int eyes)
		{
			if (ModInit.openxr is { } xr && xr.TryGetStereoEye(viewport, out int eye, out _) &&
				xr.SunShadows.HasSamples(Program.FrameNumber, frameIndex))
			{
				eyes |= 1 << eye;
				return;
			}
			renderViewport(program, commandBuffer, viewport, frameIndex);
		}

		private static void RecordDeferredViews(Program program, CommandBuffer commandBuffer, int frameIndex, int eyes)
		{
			if (eyes != 0 && ModInit.openxr is { } xr)
				xr.SunShadows.RecordDeferredViews(xr, program, commandBuffer, frameIndex, eyes, renderViewport);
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
				CodeInstruction.Call(typeof(SunShadowPassPatches), nameof(RecordDeferredViews))]);
			codes[viewIndex].opcode = OpCodes.Call;
			codes[viewIndex].operand = AccessTools.DeclaredMethod(typeof(SunShadowPassPatches), nameof(RecordOrDefer));
			InsertBefore(codes, viewIndex, [new(OpCodes.Ldloca, eyes)]);
			return codes;
		}

		private static void InsertBefore(List<CodeInstruction> codes, int index, CodeInstruction[] inserted)
		{
			inserted[0].labels.AddRange(codes[index].labels);
			inserted[0].blocks.AddRange(codes[index].blocks);
			codes[index].labels.Clear();
			codes[index].blocks.Clear();
			codes.InsertRange(index, inserted);
		}
	}
}
