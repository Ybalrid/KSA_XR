using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed class BloomPass
	{
		internal static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Program, OverallBloomRenderer> Desktop =
				AccessTools.FieldRefAccess<Program, OverallBloomRenderer>("_overallBloomRenderer");
			internal static readonly AccessTools.FieldRef<OverallBloomRenderer, VkSampler> Sampler =
				AccessTools.FieldRefAccess<OverallBloomRenderer, VkSampler>("_linearClampSampler");
			internal static readonly AccessTools.FieldRef<OverallBloomRenderer, KawaseBloomRenderer> Threshold =
				AccessTools.FieldRefAccess<OverallBloomRenderer, KawaseBloomRenderer>("_thresholdKawaseBloomRenderer");
			internal static readonly AccessTools.FieldRef<OverallBloomRenderer, KawaseBloomRenderer> Global =
				AccessTools.FieldRefAccess<OverallBloomRenderer, KawaseBloomRenderer>("_globalKawaseBloomRenderer");
			internal static readonly AccessTools.FieldRef<KawaseBloomRenderer, int> PassCount = KawaseField<int>("_numberOfPasses");
			internal static readonly AccessTools.FieldRef<KawaseBloomRenderer, int> HeightLimit = KawaseField<int>("_heightLimit");
			private static readonly AccessTools.FieldRef<KawaseBloomRenderer, float> blurSize = KawaseField<float>("_blurSize");
			private static readonly AccessTools.FieldRef<KawaseBloomRenderer, float> blurScalar = KawaseField<float>("_blurScalar");
			private static readonly AccessTools.FieldRef<KawaseBloomRenderer, float> originalScalar = KawaseField<float>("_blurOriginalScalar");
			private static readonly AccessTools.FieldRef<KawaseBloomRenderer, float> blurThreshold = KawaseField<float>("_blurThreshold");
			private static readonly AccessTools.FieldRef<KawaseBloomRenderer, float> blurMix = KawaseField<float>("_blurMixLerp");

			private static AccessTools.FieldRef<KawaseBloomRenderer, T> KawaseField<T>(string name) =>
				AccessTools.FieldRefAccess<KawaseBloomRenderer, T>(name);

			internal static void UpdateUniforms(KawaseBloomRenderer source, KawaseBloomRenderer eye, int frameIndex)
			{
				// SetBlurSettings always writes frame slot zero. Upload to the acquired slot.
				blurSize(eye) = blurSize(source);
				blurScalar(eye) = blurScalar(source);
				originalScalar(eye) = originalScalar(source);
				blurThreshold(eye) = blurThreshold(source);
				blurMix(eye) = blurMix(source);
				eye.UpdateShaderPass(frameIndex);
			}
		}

		internal sealed class EyeRenderer(Renderer renderer, RenderTarget target, VkExtent2D extent, VkSampler sampler,
			string name, int passCount, int heightLimit, bool global)
			: KawaseBloomRenderer(renderer, target, sampler, renderer.MaxFramesInFlight, name, passCount, global)
		{
			// Build runs inside the base constructor, after these field initializers.
			internal readonly VkExtent2D Extent = extent;
			internal readonly int HeightLimit = heightLimit;
		}

		private readonly record struct EyeTarget(RenderTarget Target, RenderImage Color, VkImage Image, int Generation)
		{
			internal static EyeTarget? From(IViewport viewport, VkFormat sceneFormat)
			{
				var target = viewport.OffscreenTarget;
				return target.ColorImage is { } color && color.Format == sceneFormat && color.Samples == VkSampleCountFlags._1Bit &&
					color.Width > 0 && color.Height > 0 && color.Width == viewport.Width && color.Height == viewport.Height &&
					color.Image.VkHandle != 0 ? new(target, color, color.Image, color.Generation) : null;
			}

			internal bool Matches(IViewport viewport) => ReferenceEquals(Target, viewport.OffscreenTarget) &&
				ReferenceEquals(Color, Target.ColorImage) && Image.VkHandle == Color.Image.VkHandle && Generation == Color.Generation;
		}

		private sealed class StereoBloom : IDisposable
		{
			private readonly EyeRenderer[] eyes;
			private readonly int passCount;
			private readonly int heightLimit;

			internal StereoBloom(Renderer renderer, EyeTarget left, EyeTarget right, VkSampler sampler, KawaseBloomRenderer desktop, bool global)
			{
				passCount = NativeFields.PassCount(desktop);
				heightLimit = NativeFields.HeightLimit(desktop);
				var first = Create(left, "Left");
				try
				{
					eyes = [first, Create(right, "Right")];
				}
				catch
				{
					first.Dispose();
					throw;
				}

				EyeRenderer Create(EyeTarget target, string eye)
				{
					// Stop halving before an unusually narrow target would reach zero width.
					int limit = Math.Max(heightLimit, target.Color.Height / target.Color.Width);
					return new(renderer, target.Target, new VkExtent2D(target.Color.Width, target.Color.Height), sampler,
						$"XR {eye} {(global ? "global" : "threshold")} bloom", passCount, limit, global);
				}
			}

			internal bool Matches(KawaseBloomRenderer desktop) =>
				passCount == NativeFields.PassCount(desktop) && heightLimit == NativeFields.HeightLimit(desktop);

			internal void UpdateUniforms(KawaseBloomRenderer desktop, int frameIndex)
			{
				foreach (var eye in eyes)
					NativeFields.UpdateUniforms(desktop, eye, frameIndex);
			}

			internal void Render(CommandBuffer commandBuffer, IViewport viewport, int frameIndex, int eye) =>
				eyes[eye].Render(commandBuffer, viewport, frameIndex);

			public void Dispose()
			{
				foreach (var eye in eyes)
					eye.Dispose();
			}
		}

		private readonly EyeTarget[] targets = new EyeTarget[2];
		private Renderer? renderer;
		private OverallBloomRenderer? source;
		private StereoBloom? threshold;
		private StereoBloom? global;
		private ulong? preparedFrame;
		private bool failed;

		internal bool HasResources => threshold != null || global != null;

		internal void Record(OpenXR xr, Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (failed || !xr.TryGetStereoEye(viewport, out int eye, out _)) return;
			var graphics = GameSettings.Current.Graphics;
			if (!graphics.ThresholdBloom && !graphics.GlobalBloom) return;
			if (preparedFrame != Program.FrameNumber && !Prepare(xr, program, frameIndex, graphics.ThresholdBloom, graphics.GlobalBloom)) return;
			if (!targets[eye].Matches(viewport)) return;

			// Each native draw transitions resolved color for compute. The following
			// viewport passes transition it again for overlays and the final composite.
			if (graphics.ThresholdBloom) threshold!.Render(commandBuffer, viewport, frameIndex, eye);
			if (graphics.GlobalBloom) global!.Render(commandBuffer, viewport, frameIndex, eye);
		}

		private bool Prepare(OpenXR xr, Program program, int frameIndex, bool useThreshold, bool useGlobal)
		{
			var currentRenderer = Program.GetRenderer();
			if ((uint)frameIndex >= (uint)currentRenderer.MaxFramesInFlight || NativeFields.Desktop(program) is not { } desktop ||
				xr.GetEyeViewport(0) is not { } left || xr.GetEyeViewport(1) is not { } right ||
				EyeTarget.From(left, program.ColorFormat) is not { } leftTarget || EyeTarget.From(right, program.ColorFormat) is not { } rightTarget)
				return false;

			var desktopThreshold = NativeFields.Threshold(desktop);
			var desktopGlobal = NativeFields.Global(desktop);
			try
			{
				if (!ReferenceEquals(renderer, currentRenderer) || !ReferenceEquals(source, desktop) ||
					!targets[0].Matches(left) || !targets[1].Matches(right) ||
					(useThreshold && threshold?.Matches(desktopThreshold) == false) || (useGlobal && global?.Matches(desktopGlobal) == false))
				{
					if (HasResources) renderer!.Device.WaitIdle();
					Clear();
					renderer = currentRenderer;
					source = desktop;
					targets[0] = leftTarget;
					targets[1] = rightTarget;
				}

				var sampler = NativeFields.Sampler(desktop);
				if (useThreshold)
				{
					threshold ??= new(currentRenderer, leftTarget, rightTarget, sampler, desktopThreshold, global: false);
					threshold.UpdateUniforms(desktopThreshold, frameIndex);
				}
				if (useGlobal)
				{
					global ??= new(currentRenderer, leftTarget, rightTarget, sampler, desktopGlobal, global: true);
					global.UpdateUniforms(desktopGlobal, frameIndex);
				}
				preparedFrame = Program.FrameNumber;
				return true;
			}
			catch (Exception error) when (error is not VkResultError)
			{
				failed = true;
				Logger.error($"XR bloom resources could not be prepared. {error}");
				return false;
			}
		}

		// KSA waits for the device before rebuilding or disposing its bloom renderer.
		internal void Release(OverallBloomRenderer desktop)
		{
			if (ReferenceEquals(desktop, source)) Clear();
		}

		// Dispose the native eye pyramids before KSA destroys the borrowed sampler.
		internal void Clear()
		{
			threshold?.Dispose();
			global?.Dispose();
			threshold = null;
			global = null;
			renderer = null;
			source = null;
			Array.Clear(targets);
			preparedFrame = null;
			failed = false;
		}
	}

	internal static class BloomPassPatches
	{
		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.bloom");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(BloomPass.NativeFields).TypeHandle);
				harmony.Patch(Target(typeof(KawaseBloomRenderer), nameof(KawaseBloomRenderer.Build), []),
					prefix: Hook(nameof(SetEyeHeightLimit)), transpiler: Hook(nameof(UseEyeExtent)));
				harmony.Patch(Target(typeof(KawaseBloomRenderer), nameof(KawaseBloomRenderer.UpdateShaderPass), [typeof(int)]),
					transpiler: Hook(nameof(UseEyeExtent)));
				harmony.Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]),
					transpiler: Hook(nameof(InsertBloom)));
				harmony.Patch(Target(typeof(OverallBloomRenderer), nameof(OverallBloomRenderer.RebuildFrameResources), [typeof(RenderTarget)]),
					prefix: Hook(nameof(Release)));
				harmony.Patch(Target(typeof(OverallBloomRenderer), nameof(OverallBloomRenderer.Dispose), []), prefix: Hook(nameof(Release)));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR bloom patches could not be installed. {error}");
				return false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(BloomPassPatches), name));

		private static void Release(OverallBloomRenderer __instance) => ModInit.openxr?.SceneBloom.Release(__instance);

		private static void SetEyeHeightLimit(KawaseBloomRenderer __instance)
		{
			if (__instance is BloomPass.EyeRenderer eye) eye.SetHeightLimit(eye.HeightLimit);
		}

		private static VkExtent2D GetExtent(Renderer renderer, KawaseBloomRenderer bloom) =>
			bloom is BloomPass.EyeRenderer eye ? eye.Extent : renderer.Extent;

		private static void RecordBloom(Program program, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (ModInit.openxr is { } xr) xr.SceneBloom.Record(xr, program, commandBuffer, viewport, frameIndex);
		}

		private static IEnumerable<CodeInstruction> UseEyeExtent(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			var extent = AccessTools.PropertyGetter(typeof(Renderer), nameof(Renderer.Extent));
			var width = AccessTools.DeclaredField(typeof(VkExtent2D), nameof(VkExtent2D.Width));
			var height = AccessTools.DeclaredField(typeof(VkExtent2D), nameof(VkExtent2D.Height));
			var lookups = codes.Select((code, index) => (code, index)).Where(entry => entry.code.Calls(extent)).ToArray();
			if (lookups.Length != 2 || lookups[0].index + 1 >= codes.Count || lookups[1].index + 1 >= codes.Count ||
				!codes[lookups[0].index + 1].LoadsField(width) || !codes[lookups[1].index + 1].LoadsField(height))
				throw new InvalidOperationException($"Expected renderer width and height in {__originalMethod.Name}.");

			foreach (var (code, index) in lookups.Reverse())
			{
				var owner = new CodeInstruction(OpCodes.Ldarg_0);
				owner.labels.AddRange(code.labels);
				owner.blocks.AddRange(code.blocks);
				code.labels.Clear();
				code.blocks.Clear();
				codes.Insert(index, owner);
				code.opcode = OpCodes.Call;
				code.operand = AccessTools.DeclaredMethod(typeof(BloomPassPatches), nameof(GetExtent));
			}
			return codes;
		}

		private static IEnumerable<CodeInstruction> InsertBloom(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var resolve = Target(typeof(RenderTarget), nameof(RenderTarget.ResolveAttachments), [typeof(CommandBuffer), typeof(bool)]);
			var composite = Target(typeof(Program), "RenderFinalComposite", [typeof(CommandBuffer), typeof(int), typeof(int), typeof(bool)]);
			int index = codes.FindIndex(code => code.Calls(resolve));
			int compositeIndex = codes.FindIndex(code => code.Calls(composite));
			if (index < 4 || compositeIndex <= index || codes.Count(code => code.Calls(resolve)) != 1 ||
				!codes[index - 4].IsLdarg(2) || !codes[index - 3].Calls(AccessTools.PropertyGetter(typeof(IViewport), nameof(IViewport.OffscreenTarget))) ||
				!codes[index - 2].IsLdarg(1) || !codes[index - 1].LoadsConstant(1))
				throw new InvalidOperationException("Expected the eye viewport's final attachment resolve before the composite.");

			codes.InsertRange(index + 1, [new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_3),
				CodeInstruction.Call(typeof(BloomPassPatches), nameof(RecordBloom))]);
			return codes;
		}
	}
}
