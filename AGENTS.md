# KSA-XR Agent Guide

## Purpose and project status

KSA-XR is an experimental OpenXR mod for Kitten Space Agency (KSA), loaded through StarMap. KSA is a pre-alpha game built on the custom BRUTAL framework, a thin C# layer over low-level native APIs such as Vulkan, GLFW, and ImGui. There is no conventional high-level engine abstraction to rely on.

Treat this project as reverse-engineering work against a moving, undocumented game API. Rendering changes are especially fragile. Prefer small, well-targeted Harmony patches and explicit Vulkan operations over broad attempts to replace the game's renderer.

The offscreen stereo path uses two KSA secondary viewports to record the eyes during the same game frame as the desktop. Each eye has its own camera, shader slot, and swapchain-sized targets. The mod copies each eye's selected color image into an OpenXR-owned image after the game submits.

## Collaboration rules

- Always re-read the current source before diagnosing or suggesting a change. This project changes frequently, and prior conversational context may describe code that has since been reverted or rewritten.
- Distinguish requests for analysis from requests for implementation. If the user says "show me", "suggest", "outline", or "do not patch", do not edit code.
- Work on one rendering/synchronization change at a time. Do not bundle speculative optimizations with a behavior fix.
- Prefer the smallest patch surface that preserves correct stereo cameras and rendering, even when it costs more GPU or CPU time.
- Do not propose an eye `Viewport` or direct `RenderViewport` call without first proving all required framebuffer, render pass, command-buffer, and image-lifetime assumptions. Previous direct calls failed inside `BeginRenderPass` with invalid Vulkan state.
- Do not suppress a renderer acquire or submit operation independently. Acquire, command recording, queue submission, semaphore/fence transitions, and presentation form one lifecycle. Partial skips have previously caused `NotReady`, freezes, and `VK_ERROR_DEVICE_LOST`.
- Preserve the normal desktop view and UI. Expose leased eye viewports only during render preparation and recording.
- Keep comments that explain why unusual patches exist, including the use of symmetric projection in the eye cameras.
- Never discard user changes in a dirty worktree. Inspect diffs before modifying files that are already changed.

## Repository map

- `Sources/KSA.XR/ModInit.cs`: StarMap entry points, Harmony installation, UI pulse, and the call to `OpenXR.OnFrame` after the game's frame.
- `Sources/KSA.XR/OpenXR/` contains the XR runtime integration and stereo frame handling. The `OpenXR` partial declarations share the `KSA.XR` namespace. The viewport, FOV, and Vulkan helpers use `KSA.XR.Runtime`.
  - `OpenXR.cs` manages the instance, runtime events, session and swapchain allocation, and view location.
  - `SessionLifecycle.cs` handles READY and STOPPING, stereo-frame reset on pause and resume, and the session state exposed to the debug UI.
  - `HandActions.cs` registers shared grip and aim and the editor action set, and synchronizes the active sets.
  - `StereoFrames.cs` prepares and completes stereo frames, tracks eye outputs, and copies them into the OpenXR swapchain images.
  - `EyeRenderOrder.cs` schedules leased eye draws after the desktop when they need fresh shadow data, updated particle buffers, or the IVA ray scene.
  - `XrViewports.cs` manages secondary viewport leases, eye camera setup, and Harmony frame hooks.
  - `XrFovMapping.cs` computes symmetric render frusta and crop rectangles for fixed-FOV runtimes.
  - `VulkanInitPatches.cs` injects the required Vulkan extensions and captures the game's device and graphics queue bindings.
  - `Extensions/` holds the vector and quaternion formatting helpers in `KSA.XR.Runtime.Extensions`.
- `Sources/KSA.XR/Controllers/` contains the controller model backends, asset import, and scene rendering. The import and scene types use `KSA.XR.Controllers`.
  - `ControllerModels.cs` manages shared controller scene state and the RAM asset cache. `ExtControllerModels.cs` and `FbControllerModels.cs` implement the runtime backends as partials of `OpenXR`.
  - `FallbackControllerModels.cs` provides per-hand fallback models using the embedded GLBs from `Assets/GenericXRMotionController` and the existing grip poses.
  - `GltfLoaderPatches.cs` routes cached controller GLBs through the native loader and handles interleaved accessors.
  - `XrControllerScene.cs` imports meshes and materials and submits the controller scene. `ControllerTextures.cs` loads embedded Basis/KTX2 textures alongside the game's PNG/JPEG loader.
  - `ControllerSkinning.cs` imports rigid skin parts into joint bind space and retains joint associations for later animation.
- `Sources/KSA.XR/RenderPasses/` contains XR integrations for KSA's render passes in `KSA.XR.RenderPasses`.
  - `AmbientOcclusionPass.cs` runs KSA's CACAO with per-eye resources and routes the existing forward shaders to each eye's output. [Ambient occlusion](docs/render-path-differences.md#opaque-prepass-and-ambient-occlusion)
  - `BloomPass.cs` runs KSA's scene-wide Kawase bloom on each eye's resolved HDR color before tone mapping. [Scene-wide bloom](docs/render-path-differences.md#scene-wide-bloom)
  - `CloudShadowPass.cs` evaluates KSA's screen-space cloud shadows from each eye's depth and the rebased desktop cloud layer and local shadow volume data. [Screen-space cloud shadows](docs/render-path-differences.md#screen-space-cloud-shadows)
  - `ClusteredLightPass.cs` runs KSA's local light clusters against the eye prepass using the rebased native light list and desktop shadow atlas. [Clustered local lighting](docs/render-path-differences.md#clustered-local-lighting)
  - `ExhaustPass.cs` reuses KSA's prepared nozzle plumes and records the native exhaust effect with per-eye resources. [Engine exhaust](docs/render-path-differences.md#engine-exhaust)
  - `GizmoPassPatches.cs` sizes KSA's shared gizmo color and depth attachments for every registered gizmo view. [Gizmo attachments](docs/offscreen-stereo.md#eye-resolution)
  - `GlassPass.cs` records KSA's raster glass draw with the eye attachments and secondary lighting after transparency preparation. [Rasterized part and canopy glass](docs/render-path-differences.md#rasterized-part-and-canopy-glass)
  - `IvaRaytracing.cs`, `IvaRaytracingEye.cs`, and `IvaRaytracedParts.cs` reuse the desktop cockpit TLAS with separate eye prepasses, ray images, filters, and part draws. [Ray-traced IVA lighting](docs/render-path-differences.md#ray-traced-iva-lighting)
  - `OceanPass.cs` records the native ocean surface and underwater composite with per-eye color and depth and wave data shared between the eyes. [Ocean](docs/render-path-differences.md#ocean)
  - `OpaquePrepass.cs` records the native opaque scene into eye-sized depth, normal, and roughness attachments shared by AO, cloud shadows, and clustered local lights. [Opaque prepass](docs/render-path-differences.md#opaque-prepass-and-ambient-occlusion)
  - `ParticlePass.cs` draws native mesh and billboard particles using eye depth and camera matrices rebased to the desktop particle origin. [Raster particles](docs/render-path-differences.md#raster-particles)
  - `RingPass.cs` routes the native ring disk and dust draws to the eye targets within KSA's transparency pass. [Planetary rings](docs/render-path-differences.md#planetary-rings)
  - `SunMeshPass.cs` queues the native close-up Sun mesh in each eye's opaque pass using that camera's position and the native distance cutoff. [Close-up Sun mesh](docs/render-path-differences.md#close-up-sun-mesh)
  - `SunShadowPass.cs` reuses same-frame Sun shadow maps with per-eye sampling uniforms. [Sun shadows](docs/render-path-differences.md#sun-shadows)
  - `TrailShadowPass.cs` shares the desktop trail-shadow textures and rebases their centers for scene and volume shading in each eye. [Engine smoke trails](docs/render-path-differences.md#engine-smoke-trails)
  - `VolumetricTrailPass.cs` sends KSA's smoke trails and fireballs through the eye cloud passes with per-eye volume uploads and motion history. [Explosion volumes](docs/render-path-differences.md#explosion-volumes)
- [Offscreen stereo rendering](docs/offscreen-stereo.md) records the frame sequence, shared slot and GPU resource costs, and test results.
- `Sources/KSA.XR/DebugUI.cs`: starts/stops the XR session, controls render scale and symmetric FOV behavior, and displays diagnostic state.
- `Sources/KSA.XR/Ui/` contains the reusable `ImGuiPane` replay, `TexturedPane` scene quad, and ImGui pointer injection. `RenderPasses/EditorPanePatches.cs` captures the native editor windows.
- `Sources/KSA.XR/Editor/` handles pane placement and controller interaction with KSA's native editor. [Editor panes and input](docs/render-path-differences.md#editor-panes)
- `KSA_XR.csproj`: authoritative `KSADir`, target framework, platform, game assembly references, and NuGet dependencies.
- `.tmp_ilscan/`: ignored scratch tooling used to inspect current game assemblies. It may be stale and should be regenerated or adjusted after a KSA update.
- `runtime_extensions.md`: one captured runtime extension list; useful as evidence, not as a universal runtime contract.

## Build and runtime environment

- Windows x64 only at present.
- Target framework: `net10.0-windows` with unsafe code enabled.
- The default game installation is taken from `<KSADir>` in `KSA_XR.csproj`, currently `C:\Program Files\Kitten Space Agency\`.
- Game references are loaded directly from `$(KSADir)`: `KSA.dll`, `Planet*.dll`, `Brutal*.dll`, and `Tomlet.dll`.
- NuGet dependencies include Evergine OpenXR bindings, Lib.Harmony, the native OpenXR loader, and StarMap.API.
- Normal compile check:

  ```powershell
  dotnet build .\KSA_XR.csproj -c Debug -p:Platform=x64
  ```

- A build may require network access for NuGet restore. Do not report code as compile-verified if restore or the build did not complete.
- If the game or Visual Studio debugger locks build outputs, tell the user to close it and wait for the lock to be released. Do not work around this by redirecting the build to another output folder or terminating their processes.
- `make_mod_junction.bat` creates an elevated junction from the game's `Content\KSA_XR` folder to `bin\x64\Debug\net10.0-windows`. It removes any existing path at that exact destination, so do not run it casually or non-interactively without the user's request.
- The `Debug through StarMap` launch profile starts `StarMap.exe`. Full verification requires the game, an active OpenXR runtime, and usually a headset; a successful compile is not a rendering test.

## Reverse-engineering workflow

KSA updates can change private methods, fields, overloads, generic constraints, image ownership, and render ordering. Never rely only on remembered signatures.

1. Read `KSADir` from the current project file.
2. Inspect the binaries currently installed there, especially `KSA.dll`, `Planet.Render.Core.dll`, and the relevant BRUTAL assemblies.
3. Use or update `.tmp_ilscan/` to inspect metadata, IL call sites, field layouts, overloads, and generic constraints. A decompiler may also be used when method control flow is needed.
4. Confirm the exact current target before writing a Harmony attribute or transpiler matcher.
5. Make transpilers fail visibly or log when their expected call pattern is not found. A silently unmatched transpiler is difficult to distinguish from a rendering bug.
6. Re-run inspection after every reported game update before changing patches.

The frame chain inspected in build 2026.11.25.5949 is shown below. Recheck it after game updates.

```text
KSA.Program.OnFrame
  -> Program.OnPreRender
     -> Core.Renderer.TryAcquireNextFrame
  -> Program.Render
     -> Program.RenderGame
        -> Program.RenderViewport (visible secondary views at the normal call site)
        -> terrain Sun and cascaded shadow passes
        -> desktop scene, composite and UI
        -> Program.RenderViewport (late eye calls for Sun, trail, cloud, or local light shadows or raster particles)
  -> Program.PostRender
     -> Core.Renderer.TrySubmitFrame
        -> Graphics queue submission and window presentation
  -> increment Program.FrameNumber
StarMapAfterOnFrame
  -> OpenXR.OnFrame
```

### Viewport sizes in reused render passes

Plan for the desktop and each eye to have different extents. A native method can accept a viewport and still inherit window-sized state from a pipeline builder, a descriptor or a shader uniform. Trace these dependencies before adding the draw or dispatch.

- Check the render area, attachments, resolves, viewport and scissor together. Follow pipeline creation to see whether viewport and scissor are baked in or dynamic. Record dynamic state at the draw when intervening pipeline binds can invalidate it. The close-up Sun originally landed toward the upper-left because its pipeline baked in the desktop dimensions. [Close-up Sun mesh](docs/render-path-differences.md#close-up-sun-mesh) · [Vulkan dynamic state lifetime](https://docs.vulkan.org/guide/latest/dynamic_state.html#dynamic-state-lifetime)
- Trace screen-space uniforms, texel coordinates, compute dispatch sizes, and the extents of the images in their descriptor sets. Use the actual target or viewport extent at each stage. Follow the native resize and rebuild path through allocation, descriptor updates, and pipeline recreation.
- Test with intentionally different desktop and eye sizes. Cover an eye larger than the window and an eye smaller than the window, and check centering, clipping, and resize behavior in both eyes and on the desktop.

## Known game rendering shape

The game resolves scene color offscreen and composites the main view into the acquired window image. Secondary views resolve and composite to their own game-owned targets. XR prefers the secondary final composite when the runtime and device support the sRGB transfer, with resolved scene color as a fallback.

Current assembly inspection has shown `Program.RenderGame` coordinating simulation-dependent render preparation, shadow passes, planet mesh/clutter updates, atmosphere LUT transitions, the main viewport, post-processing, fullscreen composition, and UI. The main scene includes stars, the sun, distant/static celestial bodies, planetary terrain, vessels and other meshes, rings/transparencies, atmosphere/cloud work, and ocean work. Do not treat this list as one monolithic render pass or assume all atmosphere rendering is compute-based: the atmosphere system mixes compute-generated/intermediate data with graphics rendering, and the exact split must be checked in the current assemblies.

`Program.RenderViewport` and related pass classes are useful entry points when remapping the pipeline, but their render-pass/framebuffer assumptions are coupled to game-owned targets. Relevant names observed across versions include `AtmosphereRenderer`, `PlanetRenderer`, `PlanetTransparenciesRenderer`, `CloudRenderer`, `OceanRenderer`, `SunRenderer`, `SunbloomRenderer`, `OrbitLinePass`, `GizmoPass`, `SingleToMultisamplePass`, and `ScreenspaceRenderer`. Re-discover their current call order rather than hard-coding this historical list.

## Current XR frame timeline

1. Claim two secondary views through `ViewportRegistry` on session creation. Their resize requests use the actual per-eye swapchain extents. KSA applies the requests through its native viewport rebuild path, including when the views are hidden.
2. In the `Program.OnPreRender` prefix, wait and begin the XR frame after the normal desktop camera and UI update. Once both targets are ready, locate poses for one display time, set up both cameras, and show the leased views.
3. KSA prepares and records both secondary views and the normal desktop view. Sun shadows, trail shadows, screen-space cloud shadows, local light shadows, and raster particles can move only the two eye calls to the end of `RenderGame` in the same command buffer. The `RenderViewport` postfix records each eye's selected color image handle and generation. The `TrySubmitFrame` postfix tracks successful submission for that renderer and game frame.
4. In the StarMap after-frame callback, confirm both outputs still match the submitted frame, then acquire, wait, blit, release, and end the XR frame. Hide both views and clear the tracking for the next frame. A skipped render or failed validation ends with zero layers. The `Program.OnFrame` finalizer handles exceptional exits.

KSA owns the eye render targets and their resize lifecycle. Check ownership, actual extent, image identity, and generation before recording a copy. The leases consume two of four secondary camera slots. Releasing them makes those slots available again and requests their previous target sizes.

### Shared Sun shadows

- Verify the original secondary draw call, both native shadow passes and any filtering, and the end of the acquired graphics command buffer in `RenderGame`. Defer only the leased eyes from the native visible viewport loop. Ordinary secondary views retain their original ordering.
- Capture fresh native terrain and cascade uniforms for the same KSA resource frame and account for the original camera's ECL origin. For row-vector matrices, prepend a translation by `eye.PositionEcl - shadowOriginEcl`. Subtract in double precision before packing. Desktop shadow coverage and the native cascade splits govern the first implementation.
- Allocate independent uniform slots for both eyes in each fenced game resource frame. Reuse the native layouts and bindless texture handles. Restore the native CPU-side descriptor handles, offsets and rendered viewport after recording, including on an exception. Keep secondary forward lighting and use the native shadow image barriers. [Render path comparison](docs/render-path-differences.md#sun-shadows)

### Shared trail shadows

- Borrow plume segments only after the native finalize step. Route the volumetric gate and native segment packer together. The packer selects LOD per view and runs sequentially. Keep the eye shadow builders' private managers in line mode and generate the shared cascade arrays on the desktop.
- Capture after the native desktop cascade pass, including its fragment and compute read barrier. Match the body, game and resource frame, command buffer, and texture identity and generations. Publish adjusted centers to each eye's scene lighting slot and to its native volume parameters. The raymarch descriptors must point to the same desktop moments and transmittance arrays as the scene shaders. [Engine smoke trails](docs/render-path-differences.md#engine-smoke-trails)

### Shared IVA ray scene

- Match the desktop TLAS and instance buffer after KSA records its ray-read barrier. The TLAS rotates its own slots independently of the game resource frame. Rebase eye inverse views into the desktop ECL origin before dispatch.
- Keep each eye's descriptor contents valid through submission. Route eligible parts to the ray-lit draws only when both eyes can use the current scene. Preserve draw indices when masking the regular draws and keep the original raster batches for fallback. Validate eye attachment, ray and filter extents independently. [Ray-traced IVA lighting](docs/render-path-differences.md#ray-traced-iva-lighting)

### Session pause and resume

Removing a headset may legitimately cause `XR_SESSION_STATE_STOPPING`: OpenXR permits this for user-engagement sensors. Treat ordinary don/doff as a pause of the running session, preserving resources. `xrEndSession` ends the running interval; it does not destroy the `XrSession` or its child objects.

- Poll events on the game thread before render preparation, with the after-frame callback covering frames that skip preparation. Process state transitions in order and filter events by session handle. A separate poll thread can race frame submission or collapse STOPPING/READY transitions.
- Explicit Start creates the session and allocates/attaches its resources once. `READY` calls `xrBeginSession`; a later `READY` after a pause begins the **same handle** again. Keep resource ownership separate from the running flag in the UI.
- `STOPPING` drains any native FB model load before calling `xrEndSession`, then stops XR frame/input calls. Retain the viewport leases, swapchains, Vulkan copy pool/buffer/fence and composite transfer image, action spaces, controller records, completed pending GLB task, RAM GLBs, and GPU mesh/material/texture assets.
- Clear eye recording state and hide the views and stale controller poses. Resume starts with a fresh stereo pair. Refresh model associations and properties after focus returns and actions synchronize. Unchanged models reuse their records and assets.
- When `xrWaitFrame` reports `shouldRender == false`, still begin/end the XR frame with zero layers and keep the game rendering normal desktop frames. A tracking failure before eye-image acquisition must close the begun frame and reset its bookkeeping. `XR_FRAME_DISCARDED` is an accepted success result from `xrBeginFrame`.
- Explicit End, terminal `EXITING`/`LOSS_PENDING`, failed setup, and `Quit` use `DestroySession` for resource cleanup. The quit guard covers both KSA renderer disposal and StarMap unload. Direct destruction is allowed in any session state once callers and workers are drained. Call `xrEndSession` only in STOPPING.
- Test repeated STOPPING -> IDLE -> READY -> FOCUSED cycles, including an in-flight model load. Assert unchanged viewport leases, session/swapchain/action-space handles, controller records, GPU asset registrations and cached GLBs, with input and tracking returning on focus. Verify repeated don/doff and desktop behavior in the game.

## Camera and projection behavior

- Read the anchor from `Program.MainViewport.GetCamera()` each frame. KSA selects `MapCamera` in map mode and `BaseCamera` in the other modes. Apply the poses to the two leased base cameras, using the same anchor rotation for both translations and for controller alignment.
- Copy the anchor's parent and follow context before applying offsets in CCE coordinates. Set each eye camera's aspect from the tangent-space frustum, set its vertical FOV, and let `Camera.OnFrame` refresh the view and culling data. KSA uploads the real framebuffer dimensions separately from the projection aspect.
- The projection is reverse-Z and uses OpenXR signed angular FOV values: left/down are negative, right/up are positive.
- The current implementation computes a shared symmetric FOV from both eyes in tangent space, then converts it back to signed radians. This exists because multiple KSA shaders and/or culling paths break with asymmetric frusta.
- When the runtime reports mutable FOV, the same symmetric FOV is normally submitted in the OpenXR projection layer. For fixed-FOV runtimes, the existing eye blit crops the symmetric render to each eye's native FOV and submits that native FOV. Crop coordinates are computed in tangent space by `XrFovMapping`.
- `DisableSymetricFOV` is a debug option that forces the native-FOV crop path even on mutable-FOV runtimes. Rendering always remains symmetric; image copying and layer metadata use the same policy latched with `xrLocateViews` for both eyes.
- Changes to camera update order can produce stale matrices during render recording. Verify stereo alignment in the headset.

## Editor input and action sets

- Register new mode-specific sets before the session attaches actions. Include all modes' bindings in one suggestion per interaction profile. Use the same `xrSyncActions` call for tracking and the current mode. Require a released trigger before rearming after tracking or focus loss.
- Process editor controls once on the game thread using the last completed XR input sample. Transform the aim ray with the untracked editor camera before handing it to KSA. A native trigger release commits the current snap preview. For cancellation, restore KSA's free pose and clear its preview before ending the grab.
- Keep ImGui pointer events in the native `PrepareImGui` hook. The captured trigger stays with one hand and one target. Replay owned popup draw lists and keep the base window's physical pixel scale while the popup is open.

## Controller model loading

Prefer the `XR_EXT_render_model` / `XR_EXT_interaction_render_model` pair. Enable `XR_FB_render_model` only when that pair is unavailable, and use it only if the system reports FB model loading support. An individual EXT asset failure must not select the FB backend. Cache keys are namespaced by backend: EXT UUID, or FB model key plus version. Keep managed GLBs across session restarts.

EXT models retain their own model spaces and animated node states. FB controller models use the existing left/right grip action spaces and render in their default pose. Enumerate FB paths before querying properties; only returned controller paths are eligible. Poll properties once per second while focused and refresh on interaction-profile events, since FB has no model-change event.

Only FB GLB byte loading runs on a worker. Publish results, change scene instances, and upload GPU assets on the game thread at the existing pre-eye update point. Recheck model identity before publishing; drain native loads before ending/destroying their session. Basis textures must be transcoded before constructing BRUTAL's managed KTX texture wrapper. The controller import scope owns and destroys those decoded KTX textures.

Generic controller GLBs and their MIT notice are embedded in the mod DLL; the notice is also copied to build/publish output. Read the resources lazily into the common RAM cache under `fallback:generic:left/right`, then use the same glTF scene importer and mesh submission as runtime models. Do not register them through the game's part system or depend on the working directory to locate geometry.

- Keep native backend selection separate from fallback selection. Even with no model extensions, synchronized active grip actions can drive the generic models.
- Decide independently for each hand, after attempting native GPU uploads. A tracked, associated runtime model with an imported scene asset takes priority. Missing associations, pending/unavailable assets, failed imports, or missing model tracking can use the fallback only while that hand's grip is fully tracked. Do not draw both for the same hand.
- Use the authored real-world scale, grip-centered origin and complete node hierarchy. Keep movable component nodes in their neutral transforms; no extra axis rotation, profile mapping, button actions or animation is needed.
- The supplied generic left GLB reflects four mesh nodes via negative scales, while its thumbstick has a positive world determinant. Installed static PBR/prepass pipelines use fixed back-face culling. For hierarchies containing local reflections, import both index windings and select per primitive using its final mesh/joint transform determinant. Keep vertex positions, normals, UVs and node transforms intact; unregister both buckets on cleanup. Do not apply one blanket winding flip to the whole left controller.
- Hide fallback poses on focus/tracking loss and preserve their records and GPU assets over session pauses. Explicit teardown clears scene registrations/records; managed GLB bytes remain cached for restart.
- Verify both supplied embedded GLBs through the actual RAM importer, including lazy buffers, textures and node transforms. Test no-extension runtimes, per-hand native priority, delayed/failed native imports, tracking loss and session pause/resume. Compilation and CPU/mock checks still require in-headset alignment and visibility checks.

### Investigating controller asset transforms

Check the actual runtime GLB before introducing axis conversions. For the captured FB controllers, the investigation proceeded by temporarily dumping the cached bytes to `left.glb` / `right.glb`, inspecting the JSON scene, decoding the binary inverse bind matrices and weights, and comparing the resulting skin transforms with the rigid mesh-node transform. The dump instrumentation was then removed; keep diagnostic file writes temporary.

Both captured assets have two meshes, one seven-joint skin, and joint/weight vertex attributes. Their `model` node contains a 180-degree Y rotation and their `grip` node contains an additional rotation/translation. Applying the mesh-node hierarchy without skinning left the controllers rotated by 180 degrees around local Y. Computing the bind-pose skin transforms confirmed this exact difference; it was not evidence for a universal glTF-to-OpenXR half turn.

- BRUTAL uses row-vector matrices. The skin equation is `vertex * inverseBind * jointWorld`; a skinned mesh does **not** additionally use its mesh node's world transform. A glTF column-major flat matrix is read directly into BRUTAL's row-vector matrix layout, without another transpose.
- Every vertex of these captures belongs to one joint, and no triangle crosses joint groups. Split each primitive into rigid parts by joint; bake positions with the inverse bind matrix and normals with its inverse transpose. Draw each part using the corresponding glTF joint's evaluated world matrix. Preserve material, UV, index winding, and mesh/skin identity.
- Keep joint associations and hierarchy evaluation separate from uploaded geometry. FB currently uses the authored neutral node transforms, with no button/trigger actions or animation playback. Later animation can change joint-local poses without rebuilding the rigid meshes. EXT's existing node-state updates continue to use the same hierarchy evaluation.
- This import path supports rigid joint attachments, not general blended skinning. Reject multiple-joint influences or triangles crossing joints visibly instead of silently rendering a wrong pose. Validate accessor types, offsets/strides/bounds, normalized integer weights, and inverse bind matrices; omitted inverse bind matrices mean identity.
- Compare CPU output against an independent implementation of the skin equation using the actual dumped models. Include positions, inverse-transpose normals, topology/UV preservation, an independently moved joint, and unskinned EXT regressions. CPU agreement and compilation do not replace headset checks for alignment, continuous tracking, stereo views and desktop presentation.

## Vulkan rules

- `OpenXR` borrows the Vulkan instance/device/queue from KSA; it does not own those game objects.
- The XR session creates and owns a dedicated resettable command pool, one primary copy command buffer, and one fence on the game's graphics queue family.
- Current copies are intentionally synchronous: reset fence, record one-time commands, submit to the shared graphics queue, and wait for the fence. Optimize only after correctness is retained.
- OpenXR swapchain images may be touched only after successful `xrAcquireSwapchainImage` and `xrWaitSwapchainImage`, and all GPU use must complete before `xrReleaseSwapchainImage`.
- Every image operation must use the actual current layout, correct access masks and pipeline stages, correct queue family ownership, and image usage flags that permit transfer.
- The OpenXR eye swapchains have color-attachment and transfer-destination usage. Copy on KSA's graphics queue after its submission. The secondary `MainTarget.ColorImage` contains display-encoded SDR values in a float format. Blit via a shared UNORM image with matching channel order and copy the bytes into sRGB to avoid a second encoding. Use the resolved `OffscreenTarget.ColorImage` when the composite transfer is unavailable. Restore KSA's tracked layout and the XR image's color attachment layout before release.
- Never invoke a game render pass using an arbitrary command buffer. Render passes, framebuffers, command pools, and frame resources must belong to compatible device/queue/render-pass state.
- Check shared attachments when testing eyes larger than the desktop. Vulkan validation caught `GizmoPass.Run` using an eye-sized render area with window-sized gizmo color and depth attachments. Keep their allocation hooked into the native rebuild and preserve the descriptor update.
- Session teardown waits for device idle before destroying XR-owned Vulkan resources. KSA handles destruction or reallocation of its secondary viewport targets.
- Native failures such as access violations in `BeginRenderPass` and `VK_ERROR_DEVICE_LOST` usually indicate invalid Vulkan state or synchronization; they cannot be safely handled as ordinary C# exceptions.

## Harmony patching guidance

- Prefer typed targets when the target is public and stable. Use string/reflection targets for private game methods only after verifying their current signature.
- Harmony prefix returning `false` skips the whole original method. Use this only when all side effects of that method are understood.
- Use transpilers for granular call-site replacement where the surrounding method must continue running. Preserve labels and exception blocks when replacing instructions.
- Generic replacement methods must reproduce the original generic constraints. `ScreenspaceRenderer.Render<T>` currently requires `where T : unmanaged`.
- Be cautious patching BRUTAL generic Vulkan wrapper methods directly; Harmony/MonoMod has previously failed while importing their generic parameters. Patching a non-generic caller or replacing a specific call site is usually safer.
- Reflection `MethodInfo.Invoke` must receive the exact current argument count and compatible wrapper types. It is not a substitute for understanding command-buffer validity.
- Keep patch classes narrowly named and document both the mechanism and the behavioral reason.

## Verification checklist

For ordinary changes:

- Build the project and report whether restore and compilation actually succeeded.
- Inspect the diff for accidental changes to user code or generated files.
- If Harmony targets changed, verify each target against the installed assemblies.

For rendering or synchronization changes, ask the user to validate at least:

- XR session starts without Harmony patch exceptions.
- Both eyes have the correct, independently tracked pose and projection.
- Headset images update continuously.
- Desktop retains the latest normal game view and UI without black frames, XR-eye flashes, trails, or duplicated moving objects.
- Window resize, minimize, and restore preserve desktop presentation and resume fresh eye images.
- Repeated don/doff resumes stereo and controller tracking on the same session. Ending returns both secondary slots, and starting again claims them successfully.
- No `NotReady` loop, semaphore/fence stall, access violation, or `VK_ERROR_DEVICE_LOST` appears in logs.

Do not describe a Vulkan rendering change as verified based only on compilation. Runtime behavior in both the HMD and desktop window is the acceptance test.
