using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA.Rendering.Sun;
using RenderCore;

namespace KSA.XR.RenderPasses
{
	internal static class SunMeshPassPatches
	{
		private static class NativeFields
		{
			internal static readonly AccessTools.FieldRef<Program, SunRenderer> Renderer =
				AccessTools.FieldRefAccess<Program, SunRenderer>("_sunRenderer");
			internal static readonly AccessTools.FieldRef<SunRenderer, SunMeshRenderable> Mesh =
				AccessTools.FieldRefAccess<SunRenderer, SunMeshRenderable>("_sphereMesh");
		}

		internal static bool Install()
		{
			var harmony = new Harmony("KSA_XR.sun-mesh");
			try
			{
				RuntimeHelpers.RunClassConstructor(typeof(NativeFields).TypeHandle);
				harmony.Patch(Target(typeof(SunRenderer), "CreateMeshRenderer", [typeof(IGlobalRenderSystem), typeof(SuperMeshRenderSystem)]),
					postfix: Hook(nameof(EnableDynamicViewport)));
				harmony.Patch(Target(typeof(MeshRenderTechnique), nameof(MeshRenderTechnique.Draw),
					[typeof(CommandBuffer), typeof(MeshDrawContext).MakeByRefType()]), prefix: Hook(nameof(SetSunViewport)));
				harmony.Patch(Target(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.RenderMainPass),
					[typeof(IViewport), typeof(CommandBuffer)]), prefix: Hook(nameof(QueueEyeSun)));
				return true;
			}
			catch (Exception error)
			{
				harmony.UnpatchAll(harmony.Id);
				Logger.error($"XR Sun mesh patches could not be installed. {error}");
				return false;
			}
		}

		private static MethodInfo Target(Type type, string name, Type[] parameters) =>
			AccessTools.DeclaredMethod(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

		private static HarmonyMethod Hook(string name) => new(AccessTools.DeclaredMethod(typeof(SunMeshPassPatches), name));

		private static void EnableDynamicViewport(MeshRenderTechnique __result)
		{
			// SunRenderer builds the pipeline after CreateMeshRenderer returns. Its
			// default viewport and scissor come from the desktop swapchain extent.
			var settings = __result.PipelineWrapper.CreationSettings;
			settings.DynamicStates = (settings.DynamicStates ?? []).Union([VkDynamicState.Viewport, VkDynamicState.Scissor]).ToArray();
		}

		private static void SetSunViewport(MeshRenderTechnique __instance, CommandBuffer __0)
		{
			// Another mesh pipeline can invalidate the dynamic state set at the start
			// of RenderMainPass. Set it again just before binding the Sun pipeline.
			if (Program.Instance is { } program && NativeFields.Renderer(program) is { } renderer &&
				ReferenceEquals(NativeFields.Mesh(renderer).MeshRenderer, __instance))
				Program.SetViewport(__0);
		}

		private static void QueueEyeSun(SuperMeshRenderSystem __instance, IViewport __0)
		{
			var viewport = __0;
			if (ModInit.openxr is not { } xr || !xr.TryGetStereoEye(viewport, out _, out _) ||
				!viewport.HasAny(ViewportOptionFlags.RenderStars) || Program.Instance is not { } program ||
				!ReferenceEquals(program.SuperMeshRenderSystem, __instance) || NativeFields.Renderer(program) is not { } renderer ||
				Universe.WorldSun is not { } star) return;

			var position = viewport.GetCamera().GetPositionEgo(star);
			if (!(position.Length() < SunRenderer.StartShowingDistOf(star))) return;

			var mesh = NativeFields.Mesh(renderer);
			var transform = mesh.Transform;
			try
			{
				// Keep the scale KSA prepared for the mesh. Draw copies this transform
				// into the current view's instance bucket before the opaque pass reads it.
				mesh.Transform.Translation = float3.Pack(position, Pack.Float.Truncate);
				mesh.Draw(__instance.ViewForViewport(viewport));
			}
			finally
			{
				mesh.Transform = transform;
			}
		}
	}
}
