using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Brutal.GlfwApi;
using Brutal.Numerics;
using HarmonyLib;
using KSA.XR.Runtime;

namespace KSA.XR.Editor
{
	internal static class EditorPartPatches
	{
		internal static bool Installed { get; private set; }
		private static EditorRay? spawningRay;
		private static EditorPartInteraction? PartInput => ModInit.openxr?.EditorInput.Parts;

		private static class Native
		{
			internal static readonly Action<VehicleEditor> Drop = Target("DropGrabbedPart", []).CreateDelegate<Action<VehicleEditor>>();
			internal static readonly Action<VehicleEditor> ClearPreview = Target("ClearGrabPreview", []).CreateDelegate<Action<VehicleEditor>>();
			internal static readonly Action<VehicleEditor, Part> RestoreGrabPose =
				Target("ApplyGrabbedUserRotationToLivePose", [typeof(Part)]).CreateDelegate<Action<VehicleEditor, Part>>();
			internal static readonly Action<Part> ClearPartHighlight = Target("ClearPartHighlight", [typeof(Part)]).CreateDelegate<Action<Part>>();
		}

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.editor-parts-input");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(Native).TypeHandle);
				harmony.Patch(Target(nameof(VehicleEditor.OnFrame), [typeof(IGameViewport), typeof(double)]),
					prefix: PatchMethod(nameof(BeforeEditorFrame)), postfix: PatchMethod(nameof(AfterEditorFrame)),
					transpiler: PatchMethod(nameof(UseHoverRay)));
				harmony.Patch(Target(nameof(VehicleEditor.OnMouseButton),
					[typeof(GlfwWindow), typeof(GlfwMouseButton), typeof(GlfwButtonAction), typeof(GlfwModifier)]),
					prefix: PatchMethod(nameof(BeforeDesktopButton)));
				Patch(Target("UpdateGrabbedPose", [typeof(double4x4).MakeByRefType(), typeof(IViewport)]), nameof(UseGrabPoint));
				var snapKind = AccessTools.Inner(typeof(VehicleEditor), "SnapKind") ??
					throw new MissingMemberException(typeof(VehicleEditor).FullName, "SnapKind");
				Patch(Target("ResolveFaceSnap", [typeof(double4x4).MakeByRefType(), typeof(Camera), typeof(Part), snapKind, typeof(int)]), nameof(UseSnapRay));
				Patch(Target("FindStackConnectorMatch",
					[typeof(double4x4).MakeByRefType(), typeof(float2), typeof(Camera), typeof(Part.Connector), typeof(float2), typeof(int).MakeByRefType()]),
					nameof(UseStackDistance));

				var catalog = AccessTools.Inner(typeof(VehicleEditor), "PartWindow") ??
					throw new MissingMemberException(typeof(VehicleEditor).FullName, "PartWindow");
				Patch(AccessTools.DeclaredMethod(catalog, "OnDrawUi", [typeof(IGameViewport)]) ??
					throw new MissingMethodException(catalog.FullName, "OnDrawUi"), nameof(GrabCatalogPart));
				Patch(Target(nameof(VehicleEditor.SpawnPart), [typeof(PartTemplate), typeof(double4x4).MakeByRefType(), typeof(IViewport)]),
					nameof(UseSpawnRay));
				Installed = true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Installed = false;
				Logger.error($"XR editor part interaction patches could not be installed. {error}");
			}
			return Installed;

			void Patch(MethodInfo method, string transpiler) => harmony.Patch(method, transpiler: PatchMethod(transpiler));
		}

		private static MethodInfo Target(string name, Type[] arguments) =>
			AccessTools.DeclaredMethod(typeof(VehicleEditor), name, arguments) ?? throw new MissingMethodException(typeof(VehicleEditor).FullName, name);

		private static HarmonyMethod PatchMethod(string name) => new(AccessTools.DeclaredMethod(typeof(EditorPartPatches), name));
		private static CodeInstruction Call(string name) => CodeInstruction.Call(typeof(EditorPartPatches), name);

		private static void BeforeEditorFrame(VehicleEditor __instance) => PartInput?.BeforeEditorFrame(__instance);
		private static void AfterEditorFrame(VehicleEditor __instance, IGameViewport __0) => PartInput?.AfterEditorFrame(__instance, __0);

		private static void BeforeDesktopButton(GlfwButtonAction __2)
		{
			if (__2 == GlfwButtonAction.Press) PartInput?.Cancel();
		}

		internal static bool CanGrabPart(VehicleEditor editor) => !editor.GizmoGrabbed && editor.HighlightedGizmo == null;

		internal static void ClearHover(VehicleEditor editor, Part part)
		{
			Native.ClearPartHighlight(part);
			editor.Highlighted = null;
		}

		internal static void Drop(VehicleEditor editor, Part part, bool commit)
		{
			if (!commit)
			{
				// KSA seats the live part during preview. Restore its free pose before
				// clearing the preview so tracking loss cannot attach it to the rocket.
				Native.RestoreGrabPose(editor, part);
				Native.ClearPreview(editor);
			}
			Native.Drop(editor);
		}

		private static IEnumerable<CodeInstruction> UseHoverRay(IEnumerable<CodeInstruction> instructions)
		{
			var codes = ReplaceRay(instructions, nameof(HoverRay));
			var distance = typeof(double).MakeByRefType();
			var vector = typeof(double3).MakeByRefType();
			var subpart = typeof(Part).MakeByRefType();
			var raycast = AccessTools.DeclaredMethod(typeof(Part), nameof(Part.RayCastEgo),
				[typeof(double4x4).MakeByRefType(), typeof(Ray), distance, distance, vector, vector, vector, vector, subpart, subpart]) ??
				throw new MissingMethodException(typeof(Part).FullName, nameof(Part.RayCastEgo));
			int matches = 0;
			for (int index = codes.Count - 1; index >= 0; --index)
			{
				if (!codes[index].Calls(raycast)) continue;
				codes[index].opcode = OpCodes.Call;
				codes[index].operand = Call(nameof(RaycastHoverPart)).operand;
				EyeRenderOrderPatches.InsertBefore(codes, index, [new(OpCodes.Ldarg_0)]);
				++matches;
			}
			if (matches != 3)
				throw new InvalidOperationException($"Expected three editor hover raycasts for attached parts, loose parts, and subparts. Found {matches}.");
			return codes;
		}

		private static bool RaycastHoverPart(Part part, in double4x4 assembly, Ray ray, out double nearDistance, out double farDistance,
			out double3 nearPoint, out double3 nearNormal, out double3 farPoint, out double3 farNormal,
			out Part? closestSubpart, out Part? farthestSubpart, VehicleEditor editor)
		{
			// Keep the hit from the original mesh query. The resulting highlight
			// can be a leaf subpart. RayCastEgo on a leaf searches its children.
			bool hit = part.RayCastEgo(in assembly, ray, out nearDistance, out farDistance, out nearPoint, out nearNormal,
				out farPoint, out farNormal, out closestSubpart, out farthestSubpart);
			if (hit) PartInput?.RecordHoverDistance(editor, nearDistance);
			return hit;
		}

		private static IEnumerable<CodeInstruction> UseSnapRay(IEnumerable<CodeInstruction> instructions) =>
			ReplaceRay(instructions, nameof(SnapRay));
		private static IEnumerable<CodeInstruction> UseSpawnRay(IEnumerable<CodeInstruction> instructions) =>
			ReplaceRay(instructions, nameof(SpawnRay));

		private static List<CodeInstruction> ReplaceRay(IEnumerable<CodeInstruction> instructions, string replacement)
		{
			var codes = instructions.ToList();
			var original = AccessTools.DeclaredMethod(typeof(Camera), nameof(Camera.ScreenToEgoRay), [typeof(double2)]);
			int index = FindSingle(codes, code => code.Calls(original), "editor screen ray");
			codes[index].opcode = OpCodes.Call;
			codes[index].operand = Call(replacement).operand;
			EyeRenderOrderPatches.InsertBefore(codes, index, [new(OpCodes.Ldarg_0)]);
			return codes;
		}

		private static Ray HoverRay(Camera camera, double2 cursor, VehicleEditor editor) =>
			PartInput?.HoverRay(editor, camera) ?? camera.ScreenToEgoRay(cursor);
		private static Ray SnapRay(Camera camera, double2 cursor, VehicleEditor editor) =>
			PartInput?.SnapRay(editor, camera) ?? camera.ScreenToEgoRay(cursor);
		private static Ray SpawnRay(Camera camera, double2 cursor, VehicleEditor editor) =>
			spawningRay?.ToEgo(camera) ?? camera.ScreenToEgoRay(cursor);

		private static IEnumerable<CodeInstruction> UseGrabPoint(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var transform = AccessTools.DeclaredMethod(typeof(Double3Ex), nameof(Double3Ex.Transform), [typeof(double3), typeof(double4x4)]);
			int index = FindSingle(codes, code => code.Calls(transform), "grab point transform into parent space");
			if (index < 1 || !codes[index - 1].IsLdloc())
				throw new InvalidOperationException("Expected the inverse parent matrix above the editor grab point.");
			EyeRenderOrderPatches.InsertBefore(codes, index - 1,
				[new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_2), Call(nameof(GrabPoint))]);
			return codes;
		}

		private static double3 GrabPoint(double3 position, VehicleEditor editor, IViewport viewport) =>
			PartInput?.GrabPoint(editor, viewport.GetCamera(), position) ?? position;

		private static IEnumerable<CodeInstruction> UseStackDistance(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var compatible = AccessTools.DeclaredMethod(typeof(Part.Connector), nameof(Part.Connector.CanConnect), [typeof(Part.Connector)]);
			int candidateIndex = FindSingle(codes, code => code.Calls(compatible), "stack connector compatibility test") - 1;
			int limitIndex = FindSingle(codes, code => code.opcode == OpCodes.Ldc_R8 && Equals(code.operand, 2500d), "stack snap pixel threshold");
			if (candidateIndex < 1 || !codes[candidateIndex].IsLdloc() || limitIndex <= candidateIndex ||
				limitIndex + 1 >= codes.Count || codes[limitIndex + 1].opcode != OpCodes.Bgt_S)
				throw new InvalidOperationException("Expected a candidate connector and the native stack distance branch.");
			var candidate = codes[candidateIndex];
			codes[limitIndex + 1].opcode = OpCodes.Brtrue;
			EyeRenderOrderPatches.InsertBefore(codes, limitIndex + 1,
				[new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_S, (byte)4), new(candidate.opcode, candidate.operand), Call(nameof(StackTooFar))]);
			return codes;
		}

		private static bool StackTooFar(double pixelDistanceSquared, double pixelLimit, VehicleEditor editor,
			Part.Connector held, Part.Connector candidate)
		{
			// Both connector positions are in the same editor assembly coordinates.
			// A 25 cm snap range works independently of the desktop zoom and depth.
			const double snapRange = 0.25;
			return PartInput?.OwnsGrab(editor) == true
				? (held.PositionVehicleAsmb - candidate.PositionVehicleAsmb).LengthSquared() > snapRange * snapRange
				: pixelDistanceSquared > pixelLimit;
		}

		private static IEnumerable<CodeInstruction> GrabCatalogPart(IEnumerable<CodeInstruction> instructions)
		{
			var codes = instructions.ToList();
			var spawn = Target(nameof(VehicleEditor.SpawnPart), [typeof(PartTemplate), typeof(double4x4).MakeByRefType(), typeof(IViewport)]);
			int index = FindSingle(codes, code => code.Calls(spawn), "part catalog spawn");
			codes[index].opcode = OpCodes.Call;
			codes[index].operand = Call(nameof(SpawnFromCatalog)).operand;
			return codes;
		}

		private static void SpawnFromCatalog(VehicleEditor editor, PartTemplate template, in double4x4 assembly, IViewport viewport)
		{
			var interaction = ModInit.openxr?.EditorInput;
			if (interaction?.GetCatalogPress() is not { } press || !ReferenceEquals(Program.Editor, editor))
			{
				editor.SpawnPart(template, in assembly, viewport);
				return;
			}

			var previous = editor.Highlighted;
			spawningRay = press.Ray;
			try { editor.SpawnPart(template, in assembly, viewport); }
			finally { spawningRay = null; }
			if (editor.Highlighted is { Grabbed: true } part && !ReferenceEquals(part, previous))
				interaction.TransferCatalogGrab(editor, part, viewport, in assembly, press);
		}

		private static int FindSingle(List<CodeInstruction> codes, Predicate<CodeInstruction> predicate, string description)
		{
			int index = codes.FindIndex(predicate);
			if (index < 0 || codes.FindIndex(index + 1, predicate) >= 0)
				throw new InvalidOperationException($"Expected one {description}.");
			return index;
		}
	}
}
