# Rendering differences in offscreen stereo

This comparison is based on the installed `KSA.dll` and shaders from KSA **2026.11.25.5949**. In flight, `Program.RenderGame` calls `RenderViewport` for visible secondary viewports, then switches back to `MainViewport` for the desktop scene. XR leases two of the secondary viewports used by **View → Add Camera**. Sun shadows, trail shadows, screen-space cloud shadows, local light shadows, raster particles, and IVA ray tracing can move those two viewport draws to the end of the same command buffer. [Offscreen stereo rendering](offscreen-stereo.md)

Exterior flight, map view, and IVA have enough scene coverage to start work on XR controls. The vehicle editor has a first stereo path for its 3D assembly scene. The desktop serves as a visual reference for normal play. Orbital flight captures compare the cost of the desktop and three XR eye resolutions. [Vehicle editor](#vehicle-editor) · [Measured orbital flight](offscreen-stereo.md#measured-orbital-flight)

## Flight passes

Both paths draw planetary terrain and ground clutter, vessels, the star field, atmosphere, regular clouds, and sun bloom. The atmosphere path also reaches the native aurora and terrain godray stages where those effects are enabled. Both paths queue parachute canopies through `Vehicle.UpdateParachuteRenderData`. Orbit lines, the map grid, the radiation belt overlay, and the composited `GizmoPass` also have secondary paths. Clouds track history by viewport. The stock secondary preset uses forward lighting and leaves `UseShadows` and `UseRaytracing` clear.

| Scene effect or view | Headset result |
| --- | --- |
| [Map view](#map-mode) | The headset followed the map camera and returned to the flight camera on exit. |
| [Nozzle plume and heat shimmer](#engine-exhaust) | Nozzle plumes stayed aligned during a burn. Each eye supplies its own depth and refraction inputs. |
| [Volumetric fireballs and explosion smoke](#explosion-volumes) · [Raster particles](#raster-particles) | A gameplay explosion rendered, including visible flying debris. |
| [Engine smoke trails and trail shadows](#engine-smoke-trails) | A booster launch showed the smoke trail and its shadow on the ground. |
| [Ocean](#ocean) | Open water, shoreline, and underwater shading rendered correctly. |
| [Planetary rings](#planetary-rings) | Saturn's ring disk and dust looked the same as the desktop in the tested view. |
| [Sun shadows](#sun-shadows) | Terrain and vessel shadows were visible. Coverage followed the desktop camera. |
| [Rasterized part and canopy glass](#rasterized-part-and-canopy-glass) · [Ray-traced IVA lighting](#ray-traced-iva-lighting) | Glass was visible. Cabin and seated crew lighting matched the desktop. |
| [Ambient occlusion](#opaque-prepass-and-ambient-occlusion) · [Screen-space cloud shadows](#screen-space-cloud-shadows) | AO was visible. The shared volume fix restored terrain brightness with cloud shadows set to Low. |
| [Clustered local lights](#clustered-local-lighting) | A probe fitted with lights looked consistent with the desktop on the launch pad at night. |
| [Scene-wide bloom](#scene-wide-bloom) · [Close-up Sun mesh](#close-up-sun-mesh) | Bloom was visible and the close-up Sun rendered in the correct place. |

## Remaining rendering differences

| Difference | When it matters |
| --- | --- |
| [Vehicle editor](#vehicle-editor) | The 3D assembly scene works in the headset. Editing uses the desktop panels and mouse. |
| [Screen-space volumetric particles](#raster-particles) | Water splashes, volumetric ice shedding, and fallback explosion emitters still use a desktop-only particle draw. Sharing the simulation would leave each eye to gather, bin, and raymarch against its own depth. |
| [Cloud shadows on the ocean](#ocean) | Water in XR uses a clear cloud-shadow volume. Sun glints and foam can differ beneath clouds even when the nearby terrain matches. The ocean draw needs the current volume and its transform in eye-relative coordinates. |
| [Close-range ring rocks](#planetary-rings) | XR keeps the ring disk and dust at close range. Individual rocks and impostors need bounded culling outputs and draw counts at the eye extents. |
| [Shared shadow coverage](#sun-shadows) | Turning away from the desktop view can expose the edge of its Sun shadow maps. Trail and local-light shadows also inherit the desktop's map coverage and caster selection. |
| [Local lights on terrain and ground clutter](#clustered-local-lighting) | These shaders use forward lights. At 2644 × 2644 the native secondary budget is one, while the desktop normally allows up to eight. Several overlapping lights can illuminate the ground differently even when vessel meshes agree. |
| Atmosphere and exhaust composition | With MSAA enabled, the desktop accumulates separate multisampled color and transmittance before resolving into the scene. The eyes composite into resolved color and use the exhaust shader's no-cloud blending path. Fine edges and plumes intersecting clouds can differ. [Engine exhaust](#engine-exhaust) · [Planetary rings](#planetary-rings) |
| [IVA reflections](#ray-traced-iva-lighting) | Ray outputs use up to half of each eye's width and height. Canopy reflections and depth at thin edges still need comparison across MSAA settings. |
| Part selection and debug draws | `PartSelectedRenderer` uses a desktop-sized selection mask. In-world part targeting will need feedback in the eyes. `GizmosRenderer.Render` and the exhaust debug wireframe are optional desktop draws. The regular `GizmoPass` is already in stereo. |

The desktop HDR scene composite and `HdrPresentPass` target the window's display color space. The eyes normally use KSA's secondary SDR composite with tone mapping and optional CMAA2. UI coverage masking, gauge canvases, ground-track maps, terrain export, and capture work have their own desktop consumers. Gauge or map textures could feed a future VR display. [Color submitted to OpenXR](#color-submitted-to-openxr)

## XR interaction

The mod tracks both grips and draws the controller models. Its OpenXR action set currently supplies grip poses. Flight commands and part selection still use KSA's existing desktop inputs. A first gameplay milestone is to bind a controller button to an existing action such as KSA's map toggle. Tracked pointing and one part action would then exercise selection and feedback in the stereo scene. [OpenXR action setup](../Sources/KSA.XR/OpenXR/OpenXR.cs#L582)

## Engine exhaust

Shock cells and Mach diamonds belong to the nozzle plume. The volumetric trail lingers behind the moving vehicle. [KSA's plume rendering notes](https://ahwoo.com/news/3677275/kitten-space-agency/one-year-of-kitten-space-agency)

`Program.OnPreRender` builds nozzle plume instances using `Program.GetCamera()`. The plume draw follows atmospheric and trail processing at `RenderGame` IL offset `0B4E`. Its scratch sizes derive from `Core.Renderer.Extent`, and its descriptors bind main-view depth, color, and transparency targets. A port can reuse the gameplay nozzle state. The rendering inputs derived from the camera need to be prepared for each eye.

The XR integration copies the prepared plume instances, merged templates, shape and transient LUT inputs, and animation time after the native pre-render step. Each eye rebases the emitter positions by the difference between the desktop and eye origins in CCE. KSA advances each nozzle and groups plumes once. Both eyes see the same plume shape and noise seed.

The pass allocates a native exhaust renderer for each eye on the first frame with active plumes. The renderers bind the leased viewport's resolved color and depth. Each owns its scratch GPU images, instance uploads, and mipmapped refraction copy. The scene uses KSA's packed HDR format. The refraction shaders use RGBA16F and the copy starts in the native general layout before dispatch. The eye pass composites into resolved color with valid placeholder bindings for the desktop MSAA transparency inputs.

The draw runs in `RenderViewport` after the opaque rendering scope and atmosphere, before sun bloom and the copy back into multisample attachments. It uses the secondary viewport's cascade binding and the exhaust shader's no-cloud blending path. This gives the nozzle plume depth occlusion and heat refraction against the rendered eye scene. [Exhaust pass and hooks](../Sources/KSA.XR/RenderPasses/ExhaustPass.cs) · [Vulkan compute dispatch scope](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdDispatch.html)

The effect keeps resources across headset pauses. It replaces stale bindings when KSA changes an eye image generation and releases GPU resources after an idle wait on a native renderer rebuild, system swap, or XR teardown. The Harmony patches install as an optional group with expected call counts and an insertion-point check.

Exhaust light is submitted separately by `Vehicle.UpdateExhaustLights`. `Program.UpdateRenderingResources` writes forward lights for each visible viewport, so nearby surfaces can still pick up exhaust or explosion light in XR.

## Explosion volumes

KSA simulates the fireballs and their lingering smoke in `ExplosionVolumeManager`. Once `Program.OnPreRender` has advanced the desktop volumes, XR copies the live volumes for each eye camera's nearby body. The copies share the simulated shape and keep independent motion history because KSA's GPU upload advances that history on each volume. KSA still advances the simulation once per frame and handles scene lighting for each view.

A pair of native `VolumetricTrailRenderer` instances is allocated when an eye first needs engine smoke or an explosion. Each eye binds its resolved depth and owns the renderer's native volume uploads, voxel grid buffers, noise and cache images, and pipelines. The native instances also reserve their own cascade resources. The existing per-viewport cloud history and shared low-resolution cloud images handle raymarch output and composition, with KSA's barriers between draws.

The hooks route the cloud pass to the matching eye renderer after that eye's opaque depth transition. KSA blends the explosion with clouds when available and uses its standalone volumetric path for airless bodies or when atmosphere is disabled. GPU sparks and debris use the separate particle pass. [Volume pass and hooks](../Sources/KSA.XR/RenderPasses/VolumetricTrailPass.cs)

The renderers survive headset pauses. The mod checks the eye depth, cloud mask, and borrowed shadow image generations before reuse. It replaces stale bindings after GPU idle and releases the eye renderers on a native renderer rebuild, disposal, or XR teardown. The optional Harmony group checks the call sites, including the resolved depth transition before the viewport draw.

The headless check on KSA 2026.11.25.5949 verified Harmony installation alongside the existing renderer hooks, separate motion history for both eyes, and removal of expired volumes from the eye stores. A gameplay explosion rendered in the headset during the initial test and again after the engine smoke trail and trail-shadow changes. Targeted checks for depth occlusion, smoke during head motion, and desktop output through a resize are still pending.

## Engine smoke trails

`Program.OnPreRender` runs KSA's emitter update and finalizes plume segments and LOD once per game frame. When **Plume trails** is enabled, the eye renderers use the same `PlumeTrailSegmentsManager` for their segment uploads. Its native packer selects and transforms the finalized segments for each eye's camera, frustum, and nearby body. The two eyes pack sequentially and use their own GPU uploads, voxel grids, raymarches, and cloud upscaling histories. The same volume draw includes explosion volumes when they are active. [Volume pass and hooks](../Sources/KSA.XR/RenderPasses/VolumetricTrailPass.cs)

With **Plume trail shadows** enabled and active segments near the eyes, `EyeRenderOrder` records the leased views after the desktop. `RenderGame` generates and filters the desktop trail cascades once. The capture takes the prepared parameters and bindless handles after KSA records its fragment and compute read barrier. Reuse requires the same game and resource frame, command buffer, celestial body, and image handles and generations. [Eye render order](../Sources/KSA.XR/OpenXR/EyeRenderOrder.cs) · [Trail shadow hooks](../Sources/KSA.XR/RenderPasses/TrailShadowPass.cs) · [Vulkan image barriers](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdPipelineBarrier2.html)

The mod adds `eye.GetPositionEgo(parent) - desktop.GetPositionEgo(parent)` to the cascade centers in double precision before packing them. It keeps KSA's light axes, depth ranges, texture resolution, and cascade widths. Terrain and other native receivers read the adjusted values and texture handles from the eye's `GlobalShaderBindings` lighting slot. The smoke raymarch binds the same desktop moment and transmittance arrays through its own eye renderer descriptors and gets the same adjusted centers in its volume parameters. KSA still fits coverage to the desktop camera, so looking beyond that area can expose the edge of the trail shadow.

The headless check verifies native segment routing, queue recording order, matching eye-relative cascade math for the scene and volume shaders, and stale map rejection. In the headset test, a capsule mounted on a solid rocket booster left a visible smoke trail that cast a shadow on the ground. Depth occlusion, smoke self-shadowing, shadow coverage during head turns, and desktop output through a resize still need targeted checks.

## Raster particles

KSA prepares the indirect draw commands and advances its particle simulation once per frame. The GPU update runs after desktop opaque rendering and uses desktop scene depth for collisions. When a raster particle draw has work, the mod records the leased eye views after that update, using the same recording order as the Sun shadow integration. This also applies with Sun shadows disabled. The eye viewports use KSA's forward pipelines. [Eye render order](../Sources/KSA.XR/OpenXR/EyeRenderOrder.cs)

The native raster helper binds the desktop attachments and window extent. XR opens a scope on each eye's offscreen target and reuses KSA's pipelines, mesh buffers, particle buffers, and indirect commands. Opaque particles draw before the ocean and atmosphere. Billboards draw after mesh translucency and before the final scene resolve. KSA's render target handles attachment loads, depth tests, and any MSAA resolves. [Particle pass](../Sources/KSA.XR/RenderPasses/ParticlePass.cs) · [Vulkan indirect draw requirements](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdDrawIndexedIndirect.html)

KSA's emitter transforms use the desktop camera as their ECL origin. Before uploading the particle camera matrices, the mod subtracts the eye origin from the desktop origin in double precision and applies that translation before the eye view transform. The particle lighting data uses the desktop origin alongside the shared instances. Each eye gets its own global uniform block and descriptor set per fenced KSA resource frame. No particle buffers or eye attachments are added. The uniform slots survive headset pauses and are released after GPU idle on teardown. [Vulkan descriptor updates](https://docs.vulkan.org/refpages/latest/refpages/source/vkUpdateDescriptorSets.html)

The separate screen-space volumetric particle renderer gathers and bins particles and raymarches into desktop-sized scratch images using the desktop depth binding. `Celestial.TrySpawnWaterSplash` and `Vehicle.TrySpawnAndUpdateLaunchParticles` use this path for `WaterSplash` and `IceDebrisVolumetric`. Stock explosions can also use its fireball and smoke emitters when the explosion volume renderer is unavailable. Stereo would need eye-specific gather and binning data, depth, and raymarch output.

KSA's `Content/Core/ExplosionAssets.xml` lists metal debris and sparks alongside the fireball volumes. In `ParticleEmitterAssets.xml`, `DebrisMetalA` draws a shrapnel mesh through `PbrNoCull` and `ExplosionSparks` draws through `Pbr`. Both use the raster particle path.

The headless probe verified the single update, draw order, per-eye projection, and particle-driven eye scheduling with no Sun shadow samples. Flying debris was visible during explosions in the initial headset test. Targeted checks for placement, depth occlusion, and desktop output with MSAA are pending.

## Ocean

The desktop calls `OceanRenderer.Render` before atmospheric blending in `RenderGame` at IL offset `09CA`. XR records that same surface pass after opaque terrain and before atmosphere and exhaust in `RenderViewport`. The hook makes the resolved eye color and depth readable for refraction. The native water draw loads the viewport attachments, including preserved MSAA attachments when enabled, and resolves its color and depth for the passes that follow. [Ocean pass and hooks](../Sources/KSA.XR/RenderPasses/OceanPass.cs) · [Vulkan attachment loads and resolves](https://docs.vulkan.org/refpages/latest/refpages/source/VkRenderingAttachmentInfo.html)

Each eye gets a native `OceanRenderer` with its own culling, per-body bindings, and full-size refraction copies in packed HDR color and R32F depth. Those two images cost eight bytes per eye pixel before Vulkan allocation overhead. The water renderers share one native `OceanFFT` and use the desktop camera as the tangent frame for both eyes. Each eye still uses its own camera for geometry, culling, and refraction. The desktop keeps its own wave generation and simulation readback.

The eye surface draw uses its own atmosphere bindings and KSA's clear cloud-shadow volume. It still uses that clear binding when the terrain receives the current desktop cloud volume. The ocean shader uses cloud shadows for sunlight on the water, including specular highlights and foam. Bringing that shading over would require passing a matching body volume and transform to the native ocean descriptor at draw time. [Ocean cloud bindings](../Sources/KSA.XR/RenderPasses/OceanPass.cs#L298)

The desktop calls `OceanRenderer.RenderUnderwater` after scene resolve at `RenderGame` IL offset `0C68`. Each eye records the same compute pass after its final color and depth resolve and before bloom and overlays. KSA binds the eye's resolved HDR color for storage reads and writes and samples its depth, including the ocean surface. The dispatch uses 8 × 8 workgroups sized from the actual eye target. The shader uses the eye camera and the surface pass's wave data to place the waterline and apply underwater absorption and scattering. The native altitude cutoff limits the dispatch to cameras near or below the surface, and the eyes use the desktop's extinction and scattering settings. [Ocean pass and hooks](../Sources/KSA.XR/RenderPasses/OceanPass.cs)

Water resources are allocated when an XR frame first needs an ocean around the active camera. They survive a headset pause. On an eye target change, native renderer rebuild, body-system change, or XR teardown, the right eye releases its bindings before the left eye destroys the shared wave resources. The optional Harmony group checks its call sites against the installed assemblies.

The headless probe on KSA 2026.11.25.5949 checked the ocean and exhaust hook order, unequal eye extents, and one wave update per stereo pair. It verified that the underwater dispatch covers 2644 × 2644 and 1281 × 1001 eye targets against a 1920 × 1200 desktop and runs between the resolve and bloom. In headset tests, the ocean surface looked correct over open water and along the shoreline, and the underwater composite rendered correctly.

## Planetary rings

`PlanetTransparenciesRenderer.RenderTransparencies` already sorts bodies for each secondary camera. The mod supplies a ring renderer for each XR eye in that method. KSA keeps its native order of far-side rings, atmosphere and clouds, then near-side rings and dust. The ring shaders read the eye's resolved depth and write its resolved color and Sun transmittance tile. The compute specialization composites to that color image even when the desktop uses MSAA. Two initialized 4×4 images per eye fill the unused desktop transparency bindings. [Ring pass and hooks](../Sources/KSA.XR/RenderPasses/RingPass.cs) · [Vulkan descriptor update rules](https://docs.vulkan.org/refpages/latest/refpages/source/vkUpdateDescriptorSets.html)

Each eye renderer owns per-body uniforms and two half-resolution images for dust rendering. The R32F downscaled depth and RGBA16F color and transmittance cost 12 bytes per half-resolution pixel before allocation overhead. Existing eye leases supply full-size color and depth. The mod allocates these resources when a ringed body passes KSA's apparent-size cutoff in either eye, with the Planetary Rings and Atmosphere settings enabled. The native Volumetric Dust setting controls the close-in volume. Resources survive headset pauses. They are released after a device idle wait on a native renderer rebuild, an eye target change, a system swap, or XR teardown.

The desktop estimates ring rock and impostor capacity from its configured screen height and aspect ratio. The mesh compute shader writes instance transforms without checking that capacity. Supporting those draws at XR resolution needs bounded output and indirect draw counts for the eye frusta. The XR dust keeps its density close to the camera so the ring volume remains visible where the desktop fades to individual rocks.

The headless probe on KSA 2026.11.25.5949 verified Harmony installation, the atmosphere ordering, the per-eye image bindings, and the dust fade flag in every in-flight frame slot. Saturn's rings looked identical on the monitor and in the headset during the visual check.

## Close-up Sun mesh

KSA queues the detailed Sun mesh through `SunRenderer.Draw` using the main camera's position and `StartShowingDistOf`. XR queues the same mesh at the start of `SuperMeshRenderSystem.RenderMainPass` for each leased eye that renders stars. The hook gets the Sun's position relative to that eye with `Camera.GetPositionEgo`, applies the native distance cutoff in double precision, and packs the position only for drawing. [Sun mesh hook](../Sources/KSA.XR/RenderPasses/SunMeshPass.cs)

The hook preserves the scale KSA prepared for the shared mesh. It replaces the translation while `SunMeshRenderable.Draw` copies the transform into the eye's instance bucket, then restores the original matrix. KSA renders the instance with the native mesh, material and eye attachments. The added draw work occurs when the eye passes the distance check.

The initial headset test showed the Sun toward the upper-left. KSA's stock Sun pipeline uses the desktop swapchain viewport and scissor at pipeline creation. A centered draw in a 1920 × 1200 viewport lands at roughly 36% across and 23% down a 2644 × 2644 eye image. XR enables dynamic viewport and scissor when KSA creates the Sun pipeline. It calls `Program.SetViewport` immediately before the Sun draw so the active view's state is set after any earlier static pipeline bind. [Vulkan dynamic state lifetime](https://docs.vulkan.org/guide/latest/dynamic_state.html#dynamic-state-lifetime)

On KSA build 2026.11.25.5949, the headless probe read back both native opaque mesh buckets and verified the eye-specific positions, native scale and distance cutoff. It also checked the Vulkan pipeline flags and captured viewport and scissor commands for a 1920 × 1200 desktop and eyes at 2644 × 2644 and 1280 × 1000. The follow-up headset test confirmed the Sun mesh rendered correctly with dynamic viewport and scissor.

## Sun shadows

The stock secondary draws run before the terrain Sun depth pass and the cascaded shadow passes. Their forward shaders already sample both kinds of Sun shadow, using a missing texture or zero cascades in the default secondary bindings. The mod captures the native shadow uniforms and defers the leased eye draws to the end of `RenderGame`, after KSA has finished the depth writes, optional cascade filter and desktop composite. It calls the native `RenderViewport` on the same command buffer before the GPU profiler and command buffer end. KSA's native image barriers make the maps available to the draws. [Sun shadow hooks](../Sources/KSA.XR/RenderPasses/SunShadowPass.cs) · [Vulkan pipeline barriers](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdPipelineBarrier2.html)

The terrain and cascade textures, samplers and bias values come from the normal desktop shadow render. KSA's shader positions are relative to the camera in ECL. The mod subtracts the desktop shadow origin from each eye's origin in double precision and applies that translation before the native light-space matrices. Each active map type uses one small uniform buffer and one dynamic descriptor set, with separate uniform slots for each eye and in-flight KSA resource frame. The native renderers read the eye binding during `RenderViewport`, and the mod restores the original handles and offsets afterward. The buffer allocations survive headset pauses and are released on XR teardown or replaced after GPU idle if the native layout or frame count changes. [Vulkan dynamic descriptor offsets](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBindDescriptorSets.html)

Each frame still draws the stock Sun maps once. Coverage follows the desktop shadow frusta. A wide headset field of view or a large head turn can expose edges of those maps. The cascade shader also chooses its split from the eye's view depth, so head rotation can change which desktop cascade it tries to sample. [Trail shadows](#engine-smoke-trails) · [Screen-space cloud shadows](#screen-space-cloud-shadows)

The headless probe on KSA 2026.11.25.5949 checked hook order, matching light-space coordinates for both eyes, separate uniform slots, and restoration of the native bindings after a simulated draw failure. The headset test confirmed that Sun shadows are visible and their coverage follows the desktop view. That coverage was acceptable for the first pass.

## Scene-wide bloom

In `RenderGame`, the exhaust is already in the resolved HDR scene when `OverallBloomRenderer.Render` runs. Threshold Bloom spreads bright features such as hot nozzle plumes into surrounding pixels. Global Bloom applies the scene-wide blur. Both settings use KSA's Kawase compute shaders, with threshold bloom first when both are enabled.

The XR hook runs just after `ResolveAttachments` in `RenderViewport`. The input includes exhaust, raster glass, mesh translucency, particles, and any orbit lines or gizmos drawn before that resolve. The desktop applies bloom before orbit lines and gizmos. Both paths draw the map grid and radiation belts afterward. The native bloom shaders composite into `OffscreenTarget.ColorImage`, which then feeds the eye's anti-aliasing and tone mapping. Both XR color sources pick up the bloom. Each dispatch runs outside a rendering scope and uses KSA's tracked storage-image barriers. [Bloom hooks](../Sources/KSA.XR/RenderPasses/BloomPass.cs) · [Vulkan compute dispatch scope](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdDispatch.html)

Each enabled mode allocates a native blur pyramid for each eye. KSA's allocation, dispatch sizes, and blur uniforms use that eye's extent in place of the desktop extent. The eye renderers borrow the desktop bloom sampler and copy its current Kawase settings. Each eye uploads only to the acquired KSA resource frame. With the native six-pass setup and 100-pixel height limit, a 2644 × 2644 eye uses about 9 MiB of packed HDR scratch images per mode, before allocation overhead. The scene image comes from the existing viewport lease.

Bloom resources survive headset pauses and follow the color image generation. KSA's renderer rebuild and disposal hooks release the eye renderers after GPU idle. Explicit XR teardown also releases them. The headless probe checked hook order, unequal eye sizes, the graphics switches and the acquired uniform slot. The headset test confirmed visible bloom. Window resize and headset pause and resume still need targeted checks.

## Resource lifetime

Keep the game update and shared simulation inputs once per frame. Add view-dependent work in the secondary viewport at the corresponding depth, opaque, transparency, or post-processing stage. When recording several views into one command buffer, descriptors for each recorded draw must stay valid and GPU work must see the camera data intended for that draw. GPU-only scratch can potentially be shared in sequence if its extent covers each view and barriers separate its uses. [Vulkan descriptor update rules](https://docs.vulkan.org/refpages/latest/refpages/source/vkUpdateDescriptorSets.html)

## Maintenance across KSA updates

A Harmony hook can still match after KSA changes a pass's inputs or its place in the frame. The gizmo startup fault came from an existing draw using window-sized attachments at eye resolution. Method signatures alone would miss that change in assumptions. [Gizmo investigation](offscreen-stereo.md#verification)

Taking the secondary composite image depends on KSA's viewport output contract. Raster glass relies on the native per-view instance preparation, the transparency attachment setup, and compatible lighting layouts. Ocean, exhaust, trails, and lighting depend on more private state, including descriptor bindings, scratch allocation, and frame order. Each of those dependencies adds work when the renderer changes.

The native secondary path provides a usable baseline. Adding effects independently would let the mod retain that baseline if a compatibility check fails before an optional pass records Vulkan commands. A KSA-owned full-quality offscreen viewport would let the game manage those pass dependencies directly.

## Vehicle editor

With `Program.EditorFlag` set, `Program.Render` dispatches to `RenderEditor`. It still calls `UpdateShaderData` and `UpdateRenderingResources` first. The resource update builds the primary rocket, detached part trees, enclosure, and editor spotlights for each visible viewport. It normally computes `GetMatrixAsmb2Ego` using the desktop camera for every viewport. The mod uses the corresponding eye camera for that call when building each leased eye's batches, so the part matrices and eye view uniforms share the same origin. [Editor origin hook](../Sources/KSA.XR/RenderPasses/VehicleEditorPass.cs)

After the desktop editor composite and UI have closed their rendering scopes, the mod calls `RenderViewport` once per eye before `GpuProfiler.EndFrame` and the end of the acquired graphics command buffer. It checks the eye-owned color, depth, and composite extents, enables the secondary vehicle and part draws for those calls, and restores the viewport options and active desktop viewport afterward. The native mesh draws set the viewport and scissor from the active eye's size. The secondary renderer resolves and composites to the usual XR sources. The desktop handles the editor panels, selection gizmos, and input. [Editor draw hook](../Sources/KSA.XR/RenderPasses/VehicleEditorPass.cs) · [Frame sequence](offscreen-stereo.md#frame-sequence)

The first headset test showed black. A capture from the editor with one part recorded 180 complete stereo submissions at 3036 × 3036 per eye. Both eye regions contained the enclosure's generic mesh draw, vehicle instancing, and the final composite. KSA's `GenericMesh.frag` gets local spotlight illumination from clustered irradiance, and the initial editor path used forward lighting alone. Build mode now runs the same eye-sized opaque prepass and light clustering used in flight. KSA's existing editor spotlights and current desktop atlas feed both eyes, with light positions rebased to each camera. [Opaque prepass](../Sources/KSA.XR/RenderPasses/OpaquePrepass.cs) · [Clustered light pass](../Sources/KSA.XR/RenderPasses/ClusteredLightPass.cs)

Harmony installation and the headless checks passed on build 5949. The probes checked per-eye camera selection, unequal extents, same-frame output tracking, editor light dispatch, and restoration of the native lighting bindings. The headset retest confirmed that the editor scene was visible after the clustered lighting change.

Tracked controller meshes enter the same eye buckets in the editor as in flight. They use the eye pose and camera anchor from the current stereo frame, and the editor prepass includes them in its depth and lighting. The headset test showed the editor's 3D scene working after switching from flight with XR already running. [Controller draw hook](../Sources/KSA.XR/Controllers/XrControllerScene.cs)

### Parts browser as a 3D pane

In build 5949, `VehicleEditor.PartWindow.OnDrawUi` builds the parts browser with BRUTAL's Dear ImGui bindings. It uses a parent window, child windows for the category and content areas, and image buttons backed by KSA's cached part thumbnails. The editor draws its styling through the same ImGui draw lists.

`ImGuiPane` replays the parts window and its visible children from KSA's finalized `ImDrawData`, in their original draw order. After the desktop UI draw has processed the frame's textures, it uses the native Vulkan backend to paint the selected lists once into a 768×1536 sampled image. Its own pipeline matches that image's format. Separate upload buffers keep the replay from overwriting the desktop UI's recorded geometry. The window bounds and texture extent set the vertex and clip-rectangle mapping. [ImGui replay](../Sources/KSA.XR/Ui/ImGuiPane.cs)

Both editor eyes sample that image on an unlit, depth-tested quad to the left of the editor camera's untracked center. The quad preserves the native window's aspect ratio and uses each eye's view, projection, viewport and scissor. The desktop mouse still drives the live catalog. Pane resources survive a session pause and are released after GPU idle on session teardown. [Editor pane](../Sources/KSA.XR/RenderPasses/EditorPartsPane.cs) · [Quad draw](../Sources/KSA.XR/Ui/TexturedPane.cs)

Other windows can reuse the replay and quad draw. The window bounds also give a future controller ray hit a mapping from texture UVs to logical ImGui coordinates. Flight gauges that use custom draw callbacks need their render targets and callback state checked before replay. The generic replay skips windows with these callbacks.

The build 5949 checks covered Harmony installation, editor stereo scheduling, and draw-list filtering and remapping with KSA's native ImGui library. The first headset run showed the pane briefly before `vkWaitForFences` reported device loss. KSA's unlit technique borrows the mesh buffers from `MeshReference`. The initial pane dropped that owning reference after setup, allowing its finalizer to destroy buffers still used by the GPU. `TexturedPane` now retains the owner and disposes it after GPU idle. A forced-GC probe reproduced the premature release and verified the corrected ownership and single disposal. The follow-up headset run could use the editor without losing the device. [Quad ownership](../Sources/KSA.XR/Ui/TexturedPane.cs)

Quitting from that run exposed a separate cleanup fault. KSA registers `DestroyWindow` as a Cdecl `UnmanagedCallersOnly` callback. The pane now invokes it through an unmanaged function pointer while KSA's ImGui context and Vulkan device are still live. The native ImGui teardown probe passed. The headset retest quit from the editor without the previous exception, and the game log shows the pipeline cache was saved during shutdown. [ImGui cleanup](../Sources/KSA.XR/Ui/ImGuiPane.cs)

## Map mode

The original stereo path anchored the headset to `BaseCamera` even when the desktop entered map mode. `XrViewports.PrepareCameras` now uses `GameViewport.GetCamera()` on the main viewport each frame. It selects `MapCamera` in `CameraMode.Map` and `BaseCamera` in the other modes. The flight viewport loop draws both eyes using their tracked transforms and XR projections around the active anchor. KSA's `SetCameraMode` also switches controllers and can clear held vehicle input, so the anchor is selected through the getter. [XR camera preparation](../Sources/KSA.XR/OpenXR/XrViewports.cs#L95)

The headless probe verified both eye poses and the controller anchor rotation on entry to map mode and return to orbit mode. The map switch also worked in the headset.

## Rasterized part and canopy glass

KSA prepares the glass instance and indirect draw buffers for each visible viewport during `UpdateRenderingResources`. The desktop calls `PartModelGlass.Shared.WriteCommandsColor` after preparing the transparency attachments. XR inserts that same draw in `RenderViewport`, at the join between KSA's MSAA color restore and single-sample color transition. It draws before mesh translucency and the final resolve. The hook skips eyes with empty glass batches. [Glass hook](../Sources/KSA.XR/RenderPasses/GlassPass.cs)

The native pipeline is built from the desktop offscreen target. The hook checks attachment formats, sample counts, and the eye render extent. It transitions the eye's active depth attachment, including multisampled depth when enabled. The native glass scope loads and stores the existing eye color and depth. The following mesh translucency pass synchronizes both attachments before loading them. The added GPU work is one glass draw scope per eye with a nonempty glass batch. [Vulkan dynamic rendering requirements](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBeginRendering.html) · [Vulkan draw compatibility](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdDrawIndexedIndirect.html)

The glass draw uses each eye's native forward lights and secondary cascade binding. The shared Sun shadow pass supplies the rebased cascade data when current desktop maps are available. In IVA, the eye's ray-traced glass output shades eligible parts when the current stereo ray scene is ready. The raster batches remain available for fallback.

Harmony installation passed on build 2026.11.25.5949. Headless checks covered single-sample and 4× MSAA draw routing, unequal eye extents, and desktop lighting bindings. The initial headset test confirmed that the glass was visible.

## Opaque prepass and ambient occlusion

The eye opaque prepass runs when ambient occlusion, screen-space cloud shadows, clustered lights, or IVA ray tracing need it. It records terrain, static and dynamic parts, static objects, generic meshes, splines, opaque mesh buckets, and ground clutter just before the secondary terrain depth gate. It uses the current eye's camera, shader slot, and game resource frame. KSA's terrain prepass sets `RenderedInPrePass` to select depth-equal color rendering. XR restores that flag after drawing into the prepass so that the eye's color pass writes terrain depth to its own scene attachment. [Opaque prepass](../Sources/KSA.XR/RenderPasses/OpaquePrepass.cs)

Each eye owns a `MultiRenderTarget` at its actual viewport size with the native normal, roughness, and depth formats and sample count. KSA derives the render area from those images and sets up the resolves and image barriers. The native draws use dynamic viewport and scissor. All three effects use resolved depth. AO also uses normals, and clustered lights use normals and roughness. [Vulkan render area](https://docs.vulkan.org/refpages/latest/refpages/source/VkRenderingInfo.html) · [Vulkan dynamic state lifetime](https://docs.vulkan.org/guide/latest/dynamic_state.html#dynamic-state-lifetime)

KSA allocates its CACAO working images, sampling texture, pipelines, and descriptor sets in static renderer state. XR gives each eye a separate set of these resources and supplies the dimensions of that eye’s depth input to the native rebuild. Initialization, dispatch, and disposal temporarily install the eye state on the render thread and restore the desktop state when the native call returns. Each dispatch uses the eye view and projection and the native barriers that make AO readable by the forward shaders. Both eyes’ descriptors stay valid through submission. [Ambient occlusion pass](../Sources/KSA.XR/RenderPasses/AmbientOcclusionPass.cs) · [Vulkan descriptor update rules](https://docs.vulkan.org/refpages/latest/refpages/source/vkUpdateDescriptorSets.html)

The terrain, ground clutter, part, static object, and opaque mesh draws sample the current-frame AO texture for their eye. An eye without a current result uses KSA's white AO texture. Turning off AO releases its CACAO resources after GPU idle. Cloud shadows and clustered lights can continue to use the prepass. Eye resources survive an ordinary headset pause. XR teardown and native prepass disposal release the consumers before the eye prepass. A change to eye extent or the native prepass target rebuilds the prepass and its consumers. A change to AO quality rebuilds the CACAO resources.

The part-only prepass previously kept the desktop and headset updating in exterior view and IVA through a window resize. The combined headless check used 2644 × 2644 and 1281 × 1001 eyes against a 1920 × 1200 desktop at one and four samples. It checked the native render areas, resolves, viewport and scissor, terrain state restoration, AO rebuild dimensions, and each eye’s descriptor and matrices. The initial headset test showed AO working. Further live checks cover contact shading with MSAA, window resize, and headset pause and resume with AO enabled.

## Screen-space cloud shadows

The **Clouds** dropdown under **Graphics → Shadows** controls the shadow quality. When enabled for a body with clouds, the eyes draw after the desktop in the same game command buffer. The cloud hook captures the native layer uniforms after the desktop cloud renderer updates them. Each eye copies that frame's wind and detail offsets into its own uniform slot and rebases the cloud transforms from the desktop camera origin in double precision. The pass reuses the native cloud textures and noise. Without matching body and frame data, KSA's unshadowed fallback applies. [Cloud shadow pass](../Sources/KSA.XR/RenderPasses/CloudShadowPass.cs) · [Eye render order](../Sources/KSA.XR/OpenXR/EyeRenderOrder.cs)

After the eye opaque prepass, KSA downsamples its resolved depth and draws the screen-space shadow image at half that eye's width and height, rounded up. The native pass publishes both texture handles to the eye's lighting slot. Forward shaders upscale the shadow using scene depth. The eye images and uniforms follow the prepass size, native cloud resources, and shadow quality.

The initial analytic-only integration made nearby terrain look too dark in the headset at Low. At that quality, analytic shadows use the global cloud coverage map. KSA uses its local shadow volume for the first 2 km from the camera and fades to the analytic result over the next 2 km. The eyes now sample the volume handle KSA publishes for the desktop, with its center and transform rebased to each eye. The capture runs after the native volume barriers and matches the body, game frame, resource frame, and command buffer. Without a current volume, the native analytic path covers the full range.

Headless checks covered independent 2644 × 2644 and 1281 × 1001 depths, native half-resolution targets, and continued cloud draws with AO disabled. They verified that both eyes address the same place in the shared volume, reject a volume from a different body or resource frame, and rebuild the cloud bindings on quality changes. The headset retest confirmed correct terrain brightness at Low.

## Clustered local lighting

KSA's secondary viewports use `ViewportLightMode.Forward`. In build 2026.11.25.5949, `ClusteredLightSystem.WriteForwardLights` divides its 2,000,000-evaluation budget by the viewport's pixel count and clamps the result to 1–16 lights. At 2644 × 2644 that leaves one diffuse local light per eye, selected by estimated influence near the camera. The clustered pass adds diffuse and specular irradiance for mesh receivers. Multiple nearby lamps, vessel lights, and engine or explosion lighting can make the difference visible, especially at night. Terrain and ground clutter sample the forward list on both paths. The desktop preset supplies up to eight forward lights for these receivers, and XR keeps the secondary view's forward budget.

`RenderGame` records the desktop light atlas and compute passes after the opaque prepass. XR uses a native clustered renderer per eye with the resolved eye depth, normals and roughness. It rebases KSA's prepared light list into the eye's camera-relative coordinates before native packing. The compute passes use the eye's extent for depth downsampling, cluster assignment and full-resolution irradiance. Mesh draws use the eye's irradiance through KSA's secondary lighting binding until that viewport draw returns. `HasLightPrePass` switches those shaders to the new input. A frame without local lights can skip the cluster work and retains the native forward path. [Clustered light pass](../Sources/KSA.XR/RenderPasses/ClusteredLightPass.cs) · [Eye opaque prepass](../Sources/KSA.XR/RenderPasses/OpaquePrepass.cs)

With **Graphics → Shadows → Lights** enabled and tiles assigned to casters, the eyes draw after KSA's desktop light shadow pass. Both sample the same atlas after the native depth-to-sampled barrier. The capture must match the game frame, resource frame, command buffer and current atlas object. Each eye keeps KSA's light-to-tile indices and uploads copies of the scissor and light view-projection matrices. The matrices translate positions by `eye.PositionEcl - shadowOriginEcl` before the native light transform. This follows the desktop's caster selection, tile resolution, and shadow quality for both spotlights and point lights. When **Lights** is off or no current atlas is available, clustering uses the native unshadowed path. [Clustered light pass](../Sources/KSA.XR/RenderPasses/ClusteredLightPass.cs) · [Eye render order](../Sources/KSA.XR/OpenXR/EyeRenderOrder.cs)

The four packed HDR irradiance images cost about 107 MiB across two 2644 × 2644 eyes before cluster scratch buffers and allocation overhead. Eye resources follow the opaque prepass lifecycle. The IVA ray shader has a separate light table for its direct and indirect passes.

Headless checks covered unequal eye sizes, native light packing, and restoration of the desktop and ordinary secondary bindings with AO and cloud shadows disabled. The checks verified that point and spot shadows project to the same atlas positions in both eyes and that an atlas from another command buffer, resource frame, or allocation is rejected.

The headset test used a probe core fitted with lights and batteries on the launch pad at night. With the vessel lights switched on, the desktop and headset views looked consistent by eye.

## IVA interiors

The reported missing opaque cockpit meshes trace back to instance preparation in build 2026.11.25.5949. KSA's `ViewportEx.RendersInterior` returns true for either `CameraMode.IVA` or `ViewportStateFlags.InsideVehicle`. The desktop enters IVA by setting its camera mode. The old XR setup copied only the state bit, so the two eyes retained their secondary camera modes with the bit clear. KSA then skipped `Internal` meshes while composing the eye instances.

`PartTreeRenderData.Compose` checks this predicate before adding interior models to the per-view instance batches. Both `RenderViewport` and `RenderGame` call `PartModelRenderer.ColorData.WriteCommands` to draw those batches. The stock medium capsule shell, interior hatches, and cockpit props are marked `Internal` and `RayTracing=Enabled` in `CoreIVASpaceAAssets.xml` and `CoreIVAPropAAssets.xml`. These models have the native raster path when the viewport has no `UseRaytracing` flag. The capsule also has a `ShadowProxy` model, which the raster path skips.

XR sets each eye's `InsideVehicle` bit from `anchorViewport.RendersInterior()` during camera preparation. The headless probe confirmed both eyes request interiors on entry to IVA and clear the bit on exit. The cockpit meshes were visible in the headset. [Eye camera preparation](../Sources/KSA.XR/OpenXR/XrViewports.cs#L105)

### Ray-traced IVA lighting

Stereo IVA lighting follows KSA's native startup ray-tracing support and activates in desktop IVA. [Issue #32](https://github.com/Ybalrid/KSA_XR/issues/32)

KSA builds the cockpit ray-tracing scene for desktop IVA, then uses a raster prepass with depth, normals and roughness to start rays at visible surfaces. `RaytracingRenderer.RunRaytracePass` dispatches opaque direct light, indirect light, opaque reflections and glass reflections into separate images. The opaque and glass raster shaders sample these images by screen coordinates, so the two eyes need their own prepass inputs and ray-traced output. The current filters work on the same frame's images and prepass. [KSA's ray-traced interiors description](https://ahwoo.com/news/2455795/kitten-space-agency/raytraced-interiors)

The desktop IVA TLAS in build 2026.11.25.5949 includes eligible cockpit meshes outside the desktop camera's frustum. `Vehicle.UpdateRenderData` checks each vehicle's projected diameter against a one-pixel cutoff. `PartTreeRenderData.Compose` then submits every instance of each ray-tracing-enabled part model in a qualifying vehicle. `RunRaytracePass` adds those transforms to the TLAS and assigns a separate ray mask to shadow proxies.

Both eye draws wait for `RunRaytracePass` to record the desktop TLAS build and ray-read barrier. The capture includes the TLAS handle, instance buffer, packed lights and desktop ECL origin. Recording checks the game frame, resource frame and command buffer. It checks the TLAS's own rotating slot separately from the game resource frame. Both eyes use the same scene and material data, with their own inverse projection and a translation by `eye.PositionEcl - desktop.PositionEcl` applied to the inverse view. This uses the same desktop ECL origin for rays, geometry and lights. [IVA frame capture](../Sources/KSA.XR/RenderPasses/IvaRaytracing.cs)

Ray tracing can request the opaque eye prepass with AO off. Each eye also has its own translucent prepass and four ray output images. The trace extents use the native quality scales capped at half of each eye's width and height. Direct-light blur and indirect denoising reuse KSA's compute pipelines with eye images, scratch targets, descriptor sets and dispatch counts. The prepass and final raster draws retain full eye resolution. These stages run in the existing game command buffer with image barriers between writes and reads. [Eye ray resources](../Sources/KSA.XR/RenderPasses/IvaRaytracingEye.cs)

KSA's native preparation builds ray-traced raster batches for the desktop. XR packs eligible opaque and glass instances from the normal eye batches into separate native draw data. Alternate indirect buffers disable only the draws that get a ray-lit replacement, preserving the draw indices used by the regular material table. The native ray-lit opaque pipeline tests and writes the eye scene depth in the secondary render's existing opaque scope. The native glass pass loads the eye attachments at the usual transparency join. Skinned models and fur can receive the eye's ray outputs through KSA's crew shader variants. The normal scene and glass draws handle frames where the shared scene or either eye's resources are unavailable. [IVA part draws](../Sources/KSA.XR/RenderPasses/IvaRaytracedParts.cs) · [Vulkan descriptor update rules](https://docs.vulkan.org/refpages/latest/refpages/source/vkUpdateDescriptorSets.html)

The first headset test showed matching cabin shading and brighter seated kittens. The stock medium capsule defines two face-fill lights for exterior and portrait cameras. KSA's `LightModule.UpdateRenderData` skips lights tagged `DisableInIva` only when the receiving viewport reports `CameraMode.IVA`. The leased eye viewports use secondary camera mode even inside the cabin. XR now skips those lights during IVA light collection for both eyes. The headset retest confirmed that the seated kittens' lighting matched the desktop. [IVA light visibility patch](../Sources/KSA.XR/RenderPasses/IvaCrewLights.cs)

Harmony installation and the headless probe passed on build 5949. The probe checked fallback with a missing eye, changed TLAS buffer or mismatched samples. It verified dispatch modes, coordinates and output extents for unequal eyes with AO off, and checked that masking replaced draws preserves the native draw indices. It also checked that KSA skips tagged fill lights in both IVA eyes and submits ordinary lights, with fill lights returning in exterior view.

## Color submitted to OpenXR

`RenderViewport` resolves scene color into `OffscreenTarget.ColorImage`, then writes the eye viewport's native tone mapping and optional CMAA2 to `MainTarget.ColorImage`. The two targets have the same extent and use `B10G11R11UfloatPack32` in build 2026.11.25.5949. The mod takes the final composite when it can transfer it into a compatible sRGB swapchain. It falls back to the resolved color for other format combinations. Startup logs identify the selected source. [Eye image selection and transfers](../Sources/KSA.XR/OpenXR/StereoFrames.cs)

The secondary composite shader writes SDR display values into the float target. Blitting directly into sRGB would apply a second encoding. The mod blits and applies the existing FOV crop into a shared 8-bit UNORM image with the same channel order as the swapchain, then copies the bytes to the sRGB image. OpenXR interprets the submitted values as sRGB. This uses the game's secondary-view SDR tone curve, including when the desktop has HDR enabled. [Vulkan blit conversion](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBlitImage.html) · [Vulkan image copy](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdCopyImage.html) · [OpenXR swapchain color spaces](https://github.com/KhronosGroup/OpenXR-Docs/blob/main/specification/sources/chapters/rendering.adoc#swapchain-image-management)

The headset image looked good after switching to the secondary composite. CMAA2 edge quality with the setting enabled and disabled still needs a direct comparison. The projection views send color, pose, and FOV to the runtime. Depth stays in KSA's rendering path. [Eye projection layer](../Sources/KSA.XR/OpenXR/StereoFrames.cs#L375)
