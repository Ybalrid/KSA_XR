using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Brutal.Logging;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Evergine.Bindings.OpenXR;
using HarmonyLib;

namespace KSA.XR
{
	internal static class RenderProfileCapture
	{
		private const int FrameCount = 180;
		private const double WarmupSeconds = 2;
		private static Capture? active;
		private static FrameTiming timing;

		internal static readonly ProfilerTag LeftEye = Profiler.GetOrRegisterTag("XR left eye");
		internal static readonly ProfilerTag RightEye = Profiler.GetOrRegisterTag("XR right eye");
		internal static readonly ProfilerTag OpaquePrepass = Profiler.GetOrRegisterTag("XR opaque prepass");
		internal static readonly ProfilerTag CloudShadows = Profiler.GetOrRegisterTag("XR screen cloud shadows");
		internal static readonly ProfilerTag AmbientOcclusion = Profiler.GetOrRegisterTag("XR ambient occlusion");
		internal static readonly ProfilerTag ClusteredLights = Profiler.GetOrRegisterTag("XR clustered lighting");
		internal static readonly ProfilerTag IvaRaytracing = Profiler.GetOrRegisterTag("XR IVA ray tracing");

		private readonly record struct ViewConfiguration(XrSession Session, CameraMode Mode, int2 Desktop, int2? Left, int2? Right)
		{
			internal static ViewConfiguration Current(OpenXR? xr) => new(xr?.Session ?? default,
				Program.MainViewport.Mode, Program.MainViewport.Size, xr?.GetEyeViewport(0)?.Size, xr?.GetEyeViewport(1)?.Size);
		}

		private readonly record struct FrameTiming(double IntervalMs, double XrWaitMs, double XrAfterFrameMs,
			double CopyFenceWaitMs, double PredictedDisplayPeriodMs, bool SubmittedEyes);

		private sealed class Capture(GpuProfiler gpu, ViewConfiguration view, string? runtime)
		{
			internal readonly List<Sample[]> GpuFrames = new(FrameCount);
			internal readonly List<FrameTiming> CpuFrames = new(FrameCount);
			internal readonly GpuProfiler Gpu = gpu;
			internal readonly ViewConfiguration View = view;
			internal readonly string? Runtime = runtime;
			internal readonly string Samples = GameSettings.GetSampleCount().ToString();
			internal readonly bool WasActive = gpu.IsActive;
			internal readonly bool WasPaused = gpu.Paused;
			internal readonly int InitialDroppedZones = gpu.DroppedZones;
			internal readonly int InitialDroppedFrames = gpu.DroppedFrames;
			internal readonly long Start = Stopwatch.GetTimestamp();
			internal long PreviousCallback;
			internal int LastGpuFrame = gpu.LastCompleteFrameIndex;
			internal int MissingEyes;
			internal bool Stereo => View.Session.Handle != 0;
		}

		internal static bool IsCapturing => active != null;
		internal static string? Status { get; private set; }

		internal static void Start(OpenXR? xr)
		{
			if (active != null) return;
			var gpu = Profiler.Gpu;
			if (!RenderProfilePatches.Installed || !gpu.IsSupported)
			{
				Status = "KSA's GPU timestamp profiler is unavailable.";
				return;
			}
			if (xr is { IsSessionRunning: false } && xr.Session.Handle != 0)
			{
				Status = "Wait for the XR session to start, or end it for a desktop capture.";
				return;
			}

			active = new(gpu, ViewConfiguration.Current(xr), xr?.RuntimeName);
			timing = default;
			gpu.Paused = false;
			gpu.IsActive = true;
			Status = "Warming up render capture…";
		}

		internal static void Cancel(string message = "Render capture canceled.")
		{
			if (active is not { } capture) return;
			active = null;
			capture.Gpu.IsActive = capture.WasActive;
			capture.Gpu.Paused = capture.WasPaused;
			Status = message;
		}

		internal static GpuRegion? Tag(CommandBuffer commandBuffer, ProfilerTag tag) =>
			Profiler.Gpu.IsActive && !Profiler.Gpu.Paused ? commandBuffer.TagRegion(tag) : null;

		internal static long Timestamp() => active != null ? Stopwatch.GetTimestamp() : 0;
		private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

		internal static void RecordXrWait(long start, long displayPeriod)
		{
			if (start != 0)
				timing = timing with { XrWaitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, PredictedDisplayPeriodMs = displayPeriod / 1e6 };
		}

		internal static void RecordCopyFenceWait(long start)
		{
			if (start != 0) timing = timing with { CopyFenceWaitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds };
		}

		internal static void RecordProjection()
		{
			if (active != null) timing = timing with { SubmittedEyes = true };
		}

		internal static void EndCallback(OpenXR? xr, long callbackStart)
		{
			if (active is not { } capture || callbackStart == 0) return;
			double xrAfterFrameMs = capture.Stereo ? Stopwatch.GetElapsedTime(callbackStart).TotalMilliseconds : 0;
			var wall = Stopwatch.GetElapsedTime(capture.Start, callbackStart).TotalSeconds;
			if (capture.View != ViewConfiguration.Current(xr) || !capture.Gpu.IsActive || capture.Gpu.Paused ||
				(capture.Stereo && xr?.IsSessionRunning != true))
			{
				Cancel("Render capture canceled because the view, session or profiler changed.");
				return;
			}
			if (wall > 60)
			{
				Cancel($"Render capture timed out. Missing eye regions in {capture.MissingEyes} frames, " +
					$"KSA dropped {capture.Gpu.DroppedZones - capture.InitialDroppedZones} regions.");
				DefaultCategory.Log.Info($"[KSA_XR] {Status}");
				return;
			}

			int latest = capture.Gpu.LastCompleteFrameIndex;
			long previous = capture.PreviousCallback;
			capture.PreviousCallback = callbackStart;
			if (wall < WarmupSeconds)
			{
				capture.LastGpuFrame = latest;
				timing = default;
				return;
			}

			if (previous != 0)
				capture.CpuFrames.Add(timing with
				{
					IntervalMs = Milliseconds(callbackStart - previous),
					XrAfterFrameMs = xrAfterFrameMs
				});
			timing = default;
			var frames = capture.Gpu.Frames;
			while (latest >= 0 && capture.LastGpuFrame != latest && capture.GpuFrames.Count < FrameCount)
			{
				capture.LastGpuFrame = (capture.LastGpuFrame + 1) % frames.Length;
				var samples = frames[capture.LastGpuFrame].AsSpan();
				if (samples.IsEmpty || samples[0].Ticks == 0) continue;
				if (capture.Stereo && !ContainsBothEyes(samples))
				{
					++capture.MissingEyes;
					continue;
				}
				capture.GpuFrames.Add(samples.ToArray());
			}
			Status = $"Captured {capture.GpuFrames.Count}/{FrameCount} GPU frames.";
			if (capture.GpuFrames.Count == FrameCount) Save(capture);
		}

		private static bool ContainsBothEyes(ReadOnlySpan<Sample> samples)
		{
			bool left = false, right = false;
			foreach (var sample in samples)
			{
				left |= sample.IdIndex == LeftEye.Index && sample.Ticks != 0;
				right |= sample.IdIndex == RightEye.Index && sample.Ticks != 0;
			}
			return left && right;
		}

		private static void Save(Capture capture)
		{
			Cancel("Saving render capture…");
			try
			{
				string kind = capture.Stereo ? "xr" : "desktop";
				string file = Path.Combine(Path.GetTempPath(), $"KSA-XR-profile-{kind}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
				var report = new
				{
					Kind = kind, KsaBuild = typeof(Program).Assembly.GetName().Version!.ToString(), capture.Runtime,
					Camera = capture.View.Mode.ToString(), Desktop = capture.View.Desktop.ToString(),
					Left = capture.View.Left?.ToString(), Right = capture.View.Right?.ToString(),
					capture.Samples, capture.MissingEyes,
					DroppedZones = capture.Gpu.DroppedZones - capture.InitialDroppedZones,
					DroppedFrames = capture.Gpu.DroppedFrames - capture.InitialDroppedFrames,
					capture.CpuFrames,
					GpuFrames = capture.GpuFrames.Select(frame => frame.Select(sample => new
					{
						sample.Index, sample.ParentIndex, Name = (string)sample.Id,
						Ms = Milliseconds(sample.Ticks)
					}))
				};
				File.WriteAllText(file, JsonSerializer.Serialize(report));
				Status = $"Saved render capture to {file}";
				DefaultCategory.Log.Info($"[KSA_XR] {Status}");
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				Status = $"Could not save render capture. {error.Message}";
				DefaultCategory.Log.Error($"[KSA_XR] {Status}");
			}
		}
	}

	internal static class RenderProfilePatches
	{
		private const int NativeZones = 256;
		private const int CaptureZones = 768;
		private static FieldInfo slotRecords = null!;
		internal static bool Installed { get; private set; }

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.render-profile");
			try
			{
				var gpu = typeof(GpuProfiler);
				var slot = AccessTools.Inner(gpu, "Slot") ?? throw new MissingMemberException(gpu.FullName, "Slot");
				slotRecords = AccessTools.DeclaredField(slot, "Records") ?? throw new MissingFieldException(slot.FullName, "Records");
				if (slotRecords.FieldType.GetElementType() == null) throw new InvalidOperationException("GPU profiler slot records are no longer an array.");
				var expand = new HarmonyMethod(AccessTools.DeclaredMethod(typeof(RenderProfilePatches), nameof(ExpandCapacity)));
				harmony.Patch(AccessTools.DeclaredMethod(gpu, nameof(GpuProfiler.Init), [typeof(Device), typeof(PhysicalDevice), typeof(int)]),
					transpiler: expand);
				harmony.Patch(AccessTools.DeclaredMethod(gpu, "BeginActive", [typeof(ProfilerTag), typeof(CommandBuffer)]), transpiler: expand);
				harmony.Patch(AccessTools.DeclaredMethod(typeof(ProfilerUi), nameof(ProfilerUi.OnFrame), []),
					postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(RenderProfilePatches), nameof(KeepActive))));
				return Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR render profile patches could not be installed. {error}");
				return Installed = false;
			}
		}

		private static IEnumerable<CodeInstruction> ExpandCapacity(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
		{
			var codes = instructions.ToList();
			// Each zone has two queries. The frame root also needs a start and end query.
			bool queries = __originalMethod.Name == nameof(GpuProfiler.Init);
			int oldCount = queries ? 2 * NativeZones + 2 : NativeZones;
			int newCount = queries ? 2 * CaptureZones + 2 : CaptureZones;
			var matches = codes.Where(code => code.LoadsConstant(oldCount)).ToArray();
			if (matches.Length != (queries ? 2 : 1))
				throw new InvalidOperationException($"Unexpected GPU profiler capacity in {__originalMethod.Name}.");
			foreach (var code in matches)
			{
				code.opcode = OpCodes.Ldc_I4;
				code.operand = newCount;
			}
			if (queries)
			{
				var constructor = AccessTools.DeclaredConstructor(slotRecords.DeclaringType, []);
				int slot = codes.FindIndex(code => code.opcode == OpCodes.Newobj && Equals(code.operand, constructor));
				if (slot < 0 || codes.Count(code => code.opcode == OpCodes.Newobj && Equals(code.operand, constructor)) != 1)
					throw new InvalidOperationException("Expected one native GPU profiler slot allocation.");
				codes.InsertRange(slot + 1, [new(OpCodes.Dup), CodeInstruction.Call(typeof(RenderProfilePatches), nameof(ExpandSlotRecords))]);
			}
			return codes;
		}

		private static void ExpandSlotRecords(object slot) =>
			slotRecords.SetValue(slot, Array.CreateInstance(slotRecords.FieldType.GetElementType()!, CaptureZones));

		// KSA follows profiler-window visibility each frame. Keep timestamp
		// collection active during a capture with the window closed.
		private static void KeepActive()
		{
			if (RenderProfileCapture.IsCapturing) Profiler.Gpu.IsActive = true;
		}
	}
}
