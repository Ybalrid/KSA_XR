using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Internal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering;
using KSA.XR.Runtime;
using KSA.XR.Ui;
using Renderer = Core.Renderer;

namespace KSA.XR.RenderPasses
{
	internal sealed unsafe class EditorPartsPane : IDisposable
	{
		// Metres in the editor anchor's OpenXR coordinate system.
		private static readonly double3 Center = new(-0.56, 0.06, -1.25);
		private const float Height = 0.95f;
		private const float PointerRange = 3f;
		private const float BeamWidth = 0.003f;
		private const float ReticleSize = 0.01f;
		private static readonly float4x4 BeamPlane = float4x4.CreateRotationX(-MathF.PI / 2);
		private static readonly float4x4 BeamCrossPlane = BeamPlane * float4x4.CreateRotationZ(MathF.PI / 2);
		internal readonly record struct PaneHit(double Distance, double3 Position, float2 ImGuiPosition);
		private readonly record struct PointerRay(double3 Origin, doubleQuat Orientation, PaneHit? Hit);
		private readonly PointerRay?[] pointerRays = new PointerRay?[2];
		private ImGuiWindowPtr window;
		private int windowFrame;
		private ImGuiPane? surface;
		private TexturedPane? quad;
		private TexturedPane? pointerQuad;
		private RenderTarget? pipelineTarget;
		private (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) pipelineFormat;
		private float2 paneSize;
		private ulong? paintedFrame;
		private ImGuiID paintedWindowId;
		private ImGuiID paintedViewportId;
		private bool failed;

		internal void Capture(ImGuiWindowPtr current)
		{
			window = current;
			windowFrame = ImGui.GetFrameCount();
		}

		internal void Prepare(Renderer renderer, IGameViewport? left, IGameViewport? right)
		{
			if (failed || window.Ptr == null || windowFrame != ImGui.GetFrameCount() ||
				left?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } target ||
				right?.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } otherTarget) return;
			var format = Format(target);
			if (Format(otherTarget) != format || (ReferenceEquals(target, pipelineTarget) && format == pipelineFormat)) return;
			try
			{
				if (quad != null)
				{
					renderer.Device.WaitIdle();
					DisposeQuads();
				}
				surface ??= new ImGuiPane(renderer, new int2(768, 1536));
				quad = new TexturedPane(renderer, target, surface.Color);
				pipelineTarget = target;
				pipelineFormat = format;
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				failed = true;
				Logger.error($"XR parts pane setup failed. {error}");
				return;
			}

			try
			{
				var white = TextureReference.EmptyWhite;
				if (white == null || white.ImageView.VkHandle == 0)
					throw new InvalidOperationException("KSA's white texture is unavailable.");
				pointerQuad = new TexturedPane(renderer, target, white);
			}
			catch (Exception error) when (error is not VkResultError { Result: VkResult.ErrorDeviceLost })
			{
				Logger.error($"XR editor pointer setup failed. {error}");
			}
		}

		private static (VkFormat Color, VkFormat Depth, VkSampleCountFlags Samples) Format(RenderTarget target) =>
			(target.ColorImage!.Format, target.DepthImage!.Format, target.Samples);

		internal void Record(OpenXR xr, CommandBuffer commandBuffer, IViewport left, IViewport right)
		{
			paintedFrame = null;
			Array.Clear(pointerRays);
			var current = window;
			window = default;
			if (failed || surface == null || quad == null || current.Ptr == null || windowFrame != ImGui.GetFrameCount()) return;
			if (left.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } leftTarget ||
				right.OffscreenTarget is not { ColorImage: not null, DepthImage: not null } rightTarget ||
				!ReferenceEquals(leftTarget, pipelineTarget) || Format(leftTarget) != pipelineFormat || Format(rightTarget) != pipelineFormat) return;
			if (!surface.Record(commandBuffer, current, out var bounds)) return;

			paintedWindowId = current.ID;
			paintedViewportId = current.ViewportId;
			paneSize = new(Height * bounds.Size.X / bounds.Size.Y, Height);
			// Aim and the panel are both in XR LOCAL. Solve once for the stereo pair.
			for (int hand = 0; hand < pointerRays.Length; ++hand)
			{
				var pointer = xr.GetHandPointerState((OpenXR.HandIndex)hand);
				if (!pointer.AimTracked) continue;
				var p = pointer.AimPose.position;
				var q = pointer.AimPose.orientation;
				var origin = new double3(p.x, p.y, p.z);
				var orientation = new doubleQuat(q.x, q.y, q.z, q.w);
				var direction = orientation * new double3(0, 0, -1);
				pointerRays[hand] = new(origin, orientation, IntersectPane(origin, direction, paneSize, bounds));
			}
			paintedFrame = Program.FrameNumber;
		}

		internal static PaneHit? IntersectPane(double3 origin, double3 direction, float2 size, ImGuiPane.Bounds bounds)
		{
			// The catalog faces +Z. OpenXR aim points along the pose's -Z axis.
			if (!(direction.Z < -1e-6)) return null;
			double distance = (Center.Z - origin.Z) / direction.Z;
			if (!(distance > 0 && distance <= PointerRange)) return null;

			var position = origin + direction * distance;
			double u = 0.5 + (position.X - Center.X) / size.X;
			double v = 0.5 - (position.Y - Center.Y) / size.Y;
			// Include the edges when subtraction and division introduce roundoff.
			const double edgeTolerance = 1e-8;
			if (!(u >= -edgeTolerance && u <= 1 + edgeTolerance && v >= -edgeTolerance && v <= 1 + edgeTolerance)) return null;
			var uv = new float2((float)Math.Clamp(u, 0, 1), (float)Math.Clamp(v, 0, 1));
			return new PaneHit(distance, position, bounds.Origin + uv * bounds.Size);
		}

		internal float2? GetPointerHit(OpenXR.HandIndex hand)
		{
			// The desktop debug window draws before the next XR frame is prepared.
			if (paintedFrame is not ulong frame || unchecked(Program.FrameNumber - frame) > 1) return null;
			return pointerRays[(int)hand]?.Hit?.ImGuiPosition;
		}

		internal PaneMouseTarget? GetMouseTarget(OpenXR.HandIndex hand)
		{
			if (GetPointerHit(hand) is not { } position) return null;
			var viewport = ImGui.FindViewportByID(paintedViewportId);
			if (viewport.Ptr == null) return null;
			var context = ImGui.GetCurrentContext();
			var desktopViewport = context.MouseViewport;
			// Native hit testing uses MouseViewport, which may be a detached desktop window.
			context.MouseViewport = new ImGuiViewportPPtr((ImGuiViewportP*)viewport.Ptr);
			try
			{
				ImGui.Internal.FindHoveredWindowEx(position, true, out var hovered, out _);
				// A desktop window covering these pixels must not receive the XR click.
				if (hovered.Ptr == null || hovered.RootWindow.ID != paintedWindowId || hovered.ViewportId != paintedViewportId)
					return null;
				return new PaneMouseTarget(position, paintedViewportId);
			}
			finally { context.MouseViewport = desktopViewport; }
		}

		internal void Draw(OpenXR xr, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (paintedFrame != Program.FrameNumber || !xr.TryGetStereoEye(viewport, out int eye, out var anchor, includeEditor: true)) return;
			var p = xr.EyeViews[eye].pose.position;
			var eyeOrigin = new double3(p.x, p.y, p.z);
			var panelModel = float4x4.CreateScale(new float3(paneSize.X, paneSize.Y, 1)) *
				ToEye(Center, doubleQuat.Identity, eyeOrigin, anchor);
			quad!.Draw(commandBuffer, viewport, frameIndex, panelModel);
			if (pointerQuad == null) return;

			foreach (var pointer in pointerRays)
			{
				if (pointer is not { } ray) continue;
				float length = (float)(ray.Hit?.Distance ?? PointerRange);
				var beamScale = float4x4.CreateScale(new float3(BeamWidth, length, 1));
				var beamToEye = float4x4.CreateTranslation(0, 0, -length * 0.5f) * ToEye(ray.Origin, ray.Orientation, eyeOrigin, anchor);
				pointerQuad.Draw(commandBuffer, viewport, frameIndex, beamScale * BeamPlane * beamToEye);
				pointerQuad.Draw(commandBuffer, viewport, frameIndex, beamScale * BeamCrossPlane * beamToEye);
				if (ray.Hit is { } hit)
				{
					// Offset the marker toward the front of the panel to avoid depth fighting.
					var marker = float4x4.CreateScale(new float3(ReticleSize, ReticleSize, 1)) *
						ToEye(hit.Position + new double3(0, 0, 0.001), doubleQuat.Identity, eyeOrigin, anchor);
					pointerQuad.Draw(commandBuffer, viewport, frameIndex, marker);
				}
			}
		}

		private static float4x4 ToEye(double3 origin, doubleQuat orientation, double3 eye, doubleQuat anchor)
		{
			// Rebase from XR LOCAL into the same eye-relative ECL axes as the controller meshes.
			var position = anchor * (origin - eye);
			var rotation = anchor * orientation;
			return float4x4.CreateFromQuaternion(new floatQuat((float)rotation.X, (float)rotation.Y, (float)rotation.Z, (float)rotation.W)) *
				float4x4.CreateTranslation((float)position.X, (float)position.Y, (float)position.Z);
		}

		private void DisposeQuads()
		{
			pointerQuad?.Dispose();
			pointerQuad = null;
			quad?.Dispose();
			quad = null;
		}

		public void Dispose()
		{
			DisposeQuads();
			surface?.Dispose();
		}
	}

	internal static class EditorPartsPanePatches
	{
		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.editor-parts-pane");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(ImGuiPane.Native).TypeHandle);
				var partWindow = AccessTools.Inner(typeof(VehicleEditor), "PartWindow") ??
					throw new MissingMemberException(typeof(VehicleEditor).FullName, "PartWindow");
				Patch(Target(partWindow, "OnDrawUi", [typeof(IGameViewport)]), nameof(CapturePartWindow));
				Patch(Target(typeof(Program), "RenderViewport", [typeof(CommandBuffer), typeof(IViewport), typeof(int)]), nameof(DrawInEyeScene));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR parts pane patches could not be installed. {error}");
				return false;
			}

			void Patch(MethodInfo method, string transpiler) =>
				harmony.Patch(method, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(EditorPartsPanePatches), transpiler)));
		}

		private static MethodInfo Target(Type type, string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

		private static IEnumerable<CodeInstruction> CapturePartWindow(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var end = Target(typeof(ImGui), nameof(ImGui.End), []);
			int index = codes.FindIndex(code => code.Calls(end));
			if (index < 0 || codes.Count(code => code.Calls(end)) != 1)
				throw new InvalidOperationException("Expected the editor parts window's ImGui.End call.");
			EyeRenderOrderPatches.InsertBefore(codes, index, [CodeInstruction.Call(typeof(EditorPartsPanePatches), nameof(CaptureWindow))]);
			return codes;
		}

		private static void CaptureWindow()
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr && xr.Session.Handle != 0)
				(xr.EditorParts ??= new()).Capture(ImGui.Internal.GetCurrentWindowRead());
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
					CodeInstruction.Call(typeof(EditorPartsPanePatches), nameof(DrawPane))]);
			return codes;
		}

		private static void DrawPane(CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
		{
			if (Program.EditorFlag && ModInit.openxr is { } xr)
				xr.EditorParts?.Draw(xr, commandBuffer, viewport, frameIndex);
		}
	}
}
