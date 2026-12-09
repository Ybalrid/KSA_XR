# Offscreen stereo rendering

Both eyes render during one `Program.OnFrame` through KSA's secondary viewport path. They share one game update and XR display time. KSA draws three scene views and presents the desktop once with its normal camera and UI. A separate Vulkan submission copies the two eye images.

The implementation targets KSA build **2026.11.25.5949**. The render order and ownership rules were inspected in `KSA.dll` and `Planet.Render.Core.dll`. The verification table records the live tests so far. [Frame orchestration and copies](../Sources/KSA.XR/OpenXR/StereoFrames.cs) · [Viewport leases and Harmony hooks](../Sources/KSA.XR/OpenXR/XrViewports.cs)

## Viewport leases

KSA preallocates four `ViewportType.Secondary` game viewports at 500 × 500. The registry has eight slots in total, including the main view, a part thumbnail view, and two crew portrait views. `Program` seals allocation after creating them. **View → Add Camera** uses `ViewportRegistry.TryOpenSecondaryViewport` and docking cameras use `TryClaimSecondaryViewport`. Both draw from the same four-slot pool.

XR claims two secondary viewports with separate `IViewportOwner` instances. Each owner gets one lease. With XR holding two, at most two remain for Add Camera and docking cameras. A failed claim or setup rolls back both leases. Existing cameras keep their slots.

KSA owns the cameras, shader slots, render targets, and related renderer resources. The mod calls `RequestResize` when it claims a view. `Program.OnFrameViewports` checks for pending resize even when the view is hidden, and `RebuildViewport` waits for GPU work and rebuilds dependent resources.

The leases and allocations survive `STOPPING → IDLE → READY`, with both views hidden while paused. Explicit End, session loss, or failed setup returns both owners to the pool. `ReleaseSecondaryViewport` clears pending resize and restores the defaults. The mod then requests each view's previous size. That allocation change is deferred until KSA processes it, and a new owner can supersede the request. Shared cloud scratch can outlive the view resize.

## Eye resolution

Each leased viewport uses `eyeRenderTargetSizes[eye]`, the exact width and height passed to `xrCreateSwapchain` after applying the XR resolution scale. KSA's `GameViewport.ApplyResize` updates the camera size and rebuilds both owned targets at those dimensions. Desktop window size is independent of eye size. Changing the scale takes effect at the next session start. [Swapchain allocation](../Sources/KSA.XR/OpenXR/OpenXR.cs) · [OpenXR swapchain dimensions](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrSwapchainCreateInfo.html)

The mod waits for both selected color images to reach their requested extent before showing either eye. It checks their identity and generation again before copying. Startup logs report requested slot and swapchain sizes and the selected color source. The first submitted pair logs the game frame number and verified extents, and the debug UI shows each leased viewport's current size.

When the rendered and submitted FOV match, the full source maps to the swapchain without spatial scaling. Submitting the runtime FOV through the crop path can select a smaller rectangle, which the blit scales up to the swapchain extent.

KSA's `GizmoPass.Run` uses each viewport's offscreen extent as its render area and draws into the same shared gizmo color and depth images. The stock allocators use the window extent. The `GizmoPass.Rebuild(IViewport)` call in the per-viewport resize path is empty. The mod runs after `Program.RebuildViewport` and `Program.RebuildRenderer`, which both wait for GPU work, and resizes the existing images to the largest width and height needed by the window and all registered gizmo views. It updates the copy descriptor when the color view changes. `Copy.frag` reads absolute pixel coordinates, so a smaller viewport composites from its own region of the shared image. The stereo preparation hook verifies both attachment sizes before showing the eye viewports. [Gizmo resize patch](../Sources/KSA.XR/RenderPasses/GizmoPassPatches.cs)

## Frame sequence

1. **Prepare the eyes.** A prefix on `Program.OnPreRender(double)` runs after the desktop UI and camera updates and before per-view render preparation. It polls events and waits and begins one XR frame for a running session. If `shouldRender` and both target sizes are ready, it locates both eyes and the tracked grips for one predicted display time. Both eye cameras use the active desktop camera's pose and follow context and the desktop viewport's IVA flag. The mod sets the eye offsets in CCE and uses each camera's symmetric projection before KSA uploads shader data. Both views are visible for rendering and hidden during KSA's UI and input passes.
2. **Let KSA render.** `Program.UpdateShaderData` and `UpdateRenderingResources` populate the camera data and prepare vessels or editor parts for visible views. `Program.RenderGame` calls `RenderViewport` for each visible secondary using the game's acquired command buffer. Sun shadows, trail shadows, screen-space cloud shadows, local light shadows, raster particles, and IVA ray tracing can move the two eye draws after the desktop render in that same command buffer. In build mode, the mod appends the two eye draws to `Program.RenderEditor` with the editor geometry and per-eye clustered lighting. Each call uses that view's owned color and depth, resolves the attachments, and composites to the view's own `MainTarget`. The postfix records each eye's selected color handle and generation. The controller hook selects the eye by viewport identity in both modes. [Vehicle editor](render-path-differences.md#vehicle-editor) · [Sun shadows](render-path-differences.md#sun-shadows) · [Trail shadows](render-path-differences.md#engine-smoke-trails) · [Cloud shadows](render-path-differences.md#screen-space-cloud-shadows) · [Local light shadows](render-path-differences.md#clustered-local-lighting) · [Raster particles](render-path-differences.md#raster-particles) · [IVA ray tracing](render-path-differences.md#ray-traced-iva-lighting) · [Controller draw hook](../Sources/KSA.XR/Controllers/XrControllerScene.cs)
3. **Copy and submit the pair.** A postfix on the three-span `Core.Renderer.TrySubmitFrame` overload tracks success for that renderer and game frame. The StarMap callback after `Program.OnFrame` checks that the game frame advanced once and both outputs still have the recorded handles and generations, then copies and submits the pair. A skipped render, rebuild, incomplete pair, or invalid tracking ends the XR frame with zero layers. The callback hides both views before the next UI pass. A finalizer on `Program.OnFrame` ends an outstanding XR frame and hides the views if the game method throws. Event polling continues while paused or on frames that skip render preparation. [StarMap after-frame callback](../Sources/KSA.XR/ModInit.cs) · [OpenXR frame state](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrFrameState.html)

The mod selects the source at session setup. It takes the final `MainTarget.ColorImage` with a compatible sRGB swapchain and blits from the resolved `OffscreenTarget.ColorImage` otherwise. Both are single-sample images with transfer-source usage added by `RenderImage.EnsureUsageFlags`. The secondary pass leaves the images available for shader reads, and the mod reads and restores the source's tracked layout through `RenderImage.GetState`. Each eye's own extent drives the crop calculation. [Color transfer](render-path-differences.md#color-submitted-to-openxr) · [FOV crop mapping](../Sources/KSA.XR/OpenXR/XrFovMapping.cs)

KSA draw submission, the copy, and the OpenXR binding use the same `Graphics` queue. The mod waits with `XR_INFINITE_DURATION` on both acquired runtime images before writing. It records both transfers together, restores the KSA layouts and the runtime's color attachment layouts, and waits for the copy fence before release. The composite path reuses one mod-owned transfer image sequentially for both eyes. It survives session pause. During application shutdown, a Harmony hook releases XR resources after KSA's job wait and before `Program.Dispose` destroys the Vulkan device context; the later StarMap unload callback is idempotent. A failed transfer logs the error and continues with empty frames until session restart. [Vulkan setup](../Sources/KSA.XR/OpenXR/VulkanInitPatches.cs) · [OpenXR Vulkan swapchain image state](https://github.com/KhronosGroup/OpenXR-Docs/blob/main/specification/sources/chapters/extensions/khr/khr_vulkan_enable.adoc#swapchain-image-resource-state) · [OpenXR image wait](https://registry.khronos.org/OpenXR/specs/1.1/man/html/xrWaitSwapchainImage.html)

## Costs and side effects to measure

| Area | In-game checks |
| --- | --- |
| Shared camera slots | Existing secondary and docking cameras keep working. Two slots remain reserved while XR is paused and become available on End. Check slot contention and immediate reuse of a released view. |
| Image memory and resize | Two larger owned surfaces add resolved color, composite color, depth, optional MSAA, and cloud history. The shared cloud and gizmo images can grow to fit a larger viewport. Measure memory at startup, during resize, and after releasing and reopening the same slots. |
| Final composite transfer | The sRGB path adds an 8-bit RGBA transfer image sized to the largest eye width and height, about 27 MiB at 2644 × 2644 before allocation overhead. It adds one image copy per eye in the existing transfer submission. Compare GPU time, tone mapping and optional CMAA2 with the desktop view. |
| Cloud history | `CloudRenderer.GetResources` indexes resources by shader slot. Each slot has its own alternating history images, previous matrices, camera identity, and frame number. The eyes have separate history slots. Check for streaking on motion, during resize or recenter, after pause, and when another camera reuses a slot. |
| Scene parity | XR includes the ocean surface and underwater shading, nozzle plumes, smoke trails, volumetric explosions, rings, the close-up Sun mesh, scene-wide bloom, ambient occlusion, shadowed clustered local lights, and Sun, trail, and screen-space cloud shadows. Compare in flight near terrain and water and in IVA. [Render path comparison](render-path-differences.md) |
| Smoke trails and explosion volumes | The first active volume allocates one native trail renderer per eye. The two effects share its volume buffers, working images, and eye cloud history. Each eye raymarches its own volume. Both sample the desktop's trail-shadow arrays with eye-relative centers. Check smoke alignment, depth occlusion, and shadow coverage during head motion. [Engine smoke trails](render-path-differences.md#engine-smoke-trails) · [Explosion volumes](render-path-differences.md#explosion-volumes) |
| Raster particles | The eyes share KSA's particle buffers and use separate uniform slots. Check particle placement, depth occlusion, and desktop output with MSAA enabled and disabled. [Raster particles](render-path-differences.md#raster-particles) |
| Raster glass | KSA supplies per-viewport glass draw data, a shared pipeline, and the existing eye color and depth attachments. Check capsule panes and depth occlusion in exterior view and IVA with MSAA enabled and disabled. [Rasterized part and canopy glass](render-path-differences.md#rasterized-part-and-canopy-glass) |
| Scene-wide bloom | Each active mode adds one Kawase blur pyramid per eye. At 2644 × 2644, both modes together use about 36 MiB of scratch images across both eyes before allocation overhead. Compare an exhaust halo in each eye and check resize and headset pause. [Scene-wide bloom](render-path-differences.md#scene-wide-bloom) |
| Sun shadows | Both eyes borrow the native terrain and cascade textures and allocate per-eye sampling uniforms. Check shadow alignment, desktop map coverage during head turns, and shadow settings changes while stereo is active. |
| Screen-space cloud shadows | Each eye adds half-resolution depth and shadow images and uses its opaque prepass depth. Both eyes borrow the desktop's local shadow volume. Check placement in both eyes with AO on and off and with different window and eye sizes. [Screen-space cloud shadows](render-path-differences.md#screen-space-cloud-shadows) |
| Clustered local lighting | Each eye builds its own clusters and two full-resolution irradiance images from the shared light list and local shadow atlas. The desktop and both eyes sample one atlas. The four images use about 107 MiB at 2644 × 2644 per eye before cluster scratch buffers. Check overlapping lights and their shadows with AO and cloud shadows off and through a resize. [Clustered local lighting](render-path-differences.md#clustered-local-lighting) |
| IVA ray tracing | Both eyes share the desktop acceleration structure and lights. Each eye records full-resolution opaque and translucent prepasses, reduced-resolution ray outputs, and lighting filters before drawing its cockpit. Check both eyes during head movement with AO and Sun shadows off, through a resize, and when entering and leaving IVA. [IVA ray tracing](render-path-differences.md#ray-traced-iva-lighting) |
| Desktop and pacing | Native window acquire and present still drive the loop. Measure GPU time for the three views, XR frame pacing, and the cost of the copy fence. Check desktop camera, UI and input, and try window resize, minimize, and restore. |

### Frame timing captures

In `KSA_XR`, **Capture render timings** waits two seconds and captures 180 completed GPU frames. Run it with the XR session off, then with the session running and the headset active. Hold the same vessel, desktop camera, window size, and graphics settings. The capture saves a JSON file in the user's temporary directory and prints its path in the game log. Each XR GPU sample set must contain both eye draws. The file records the skipped and dropped frame counts, view extents, camera mode, and MSAA sample count. [Capture implementation](../Sources/KSA.XR/RenderProfileCapture.cs)

KSA's native GPU timestamps cover its graphics command buffer. The left and right eye regions enclose the native viewport work, including the deferred draws. Their children show stars, distant bodies, terrain, and the other native regions that KSA tags. The added prepass, AO, cloud-shadow, clustered-light, and IVA regions cover work the mod inserts. KSA build 5949 reserves 256 regions per frame, which can run out before the deferred eyes. The profiling patch reserves 768 regions and sizes the query and record arrays together at initialization. Use per-frame medians and 95th percentiles. GPU regions contain their children, so adding every region would count work twice.

The capture also measures the interval between game callbacks, the OpenXR frame wait, the work after KSA submits, and the copy fence wait. The fence wait measures CPU time spent waiting for the transfer and any graphics work KSA queued ahead of it. The runtime compositor runs outside KSA's GPU timer. The capture records the predicted display period returned by `xrWaitFrame`.

### Measured orbital flight

Release x64 mod on KSA 2026.11.25.5949, GeForce RTX 5060 Laptop GPU, NVIDIA driver 621.47, SteamVR/OpenXR. All four captures used the default `Rocket` in Earth orbit, Solar System and Testing mode, a 1920 × 1200 desktop, one sample, and VSync off. The startup configuration used vessel and terrain texture caps of 128, texture streaming, 512-pixel terrain shadows, six 512-pixel PCSS cascades, and 512-pixel local light shadows with Very Low caster count. The comparison keeps the desktop render running in every capture.

| Mode | Eye extent | KSA GPU median / p95 | Both eye regions median | Game frame interval median / p95 |
| --- | --- | --- | --- | --- |
| Desktop | — | 16.31 / 16.91 ms | — | 16.44 / 17.59 ms |
| XR at 1.00× | 3036 × 3036 | 46.59 / 47.88 ms | 35.37 ms | 58.39 / 60.51 ms |
| XR at 0.80× | 2428 × 2428 | 34.48 / 35.92 ms | 23.58 ms | 49.49 / 52.47 ms |
| XR at 0.50× | 1518 × 1518 | 24.66 / 25.89 ms | 13.77 ms | 34.34 / 43.42 ms |

Each run captured 180 GPU frames with zero dropped regions or frames. All three XR runs recorded 180 stereo submissions. The 1.00× run recorded 340 samples per frame and the right eye started at sample 258. That marker was beyond KSA's original 256-region limit.

Reducing the eye scale to 0.80× removed about 36% of the eye pixels and saved 12.11 ms of median KSA GPU time. At 0.50×, each eye used one quarter of the 1.00× pixel count and KSA saved another 9.82 ms over 0.80×. The headset image degraded severely at that scale. KSA GPU time outside the two eye regions stayed around 11 ms across the XR runs. The median game frame intervals correspond to about 17, 20, and 29 FPS, respectively. SteamVR returned a median predicted display period of 8.33 ms at 1.00× and 0.80× and 33.33 ms at 0.50×.

The roughly 11 ms includes both window rendering and shared scene work. The desktop cloud raymarch, cloud upscaling, Sun bloom, and overall bloom accounted for 2.15–2.26 ms across the three XR runs, using medians of their per-frame totals. Generation of the Sun shadow maps, local light shadow atlas, and cloud shadow volumes that supply the eyes accounted for 1.22–1.31 ms. Net savings from an eye mirror would require a capture that includes the mirror draw and all shared work needed by stereo.

| Region, both eyes per frame | XR 1.00× median | XR 0.80× median | XR 0.50× median |
| --- | --- | --- | --- |
| Planet transparencies | 10.23 ms | 6.70 ms | 3.66 ms |
| Cloud upscaling within planet transparencies | 5.19 ms | 3.25 ms | 1.29 ms |
| Ocean | 7.25 ms | 4.34 ms | 2.07 ms |
| Sun bloom | 3.46 ms | 2.13 ms | 0.85 ms |
| Ambient occlusion | 2.47 ms | 1.54 ms | 0.60 ms |
| Stars and distant celestial draws | 1.08 ms | 0.85 ms | 0.63 ms |

Sharing the stars and distant celestial draws between the eyes could avoid roughly 0.54 ms of duplicate work at 1.00× in this scene, before the cost of compositing the shared image. A larger distant-scene split would need to reach terrain, ocean, or atmosphere. Those effects use the view and scene depth. Cloud upscaling, ocean shading, and sun bloom are the first candidates for targeted resolution experiments. The median CPU copy-fence wait fell from 46.80 to 34.73 to 24.89 ms as the eye targets shrank, in step with the graphics work queued ahead of the transfer.

## Verification

In the headset, confirm that both eyes show the same moving vessel with correct tracking and continuous updates. Check the desktop UI and window while resizing, minimizing, and restoring. Cover slot contention, End and restart, and repeated don/doff. Review the game log for hook installation failures, render stalls, and Vulkan errors.

| KSA build | Status | Evidence |
| --- | --- | --- |
| 2026.11.25.5949 | Assembly inspection | Registry, resize, native secondary recording and submission, and cloud history paths checked. |
| 2026.11.25.5949 | Debug x64 build and headless checks passed | Harmony installed against the game assemblies. Simulated frames covered slot contention and rollback, unequal extents, eye poses in free and followed cameras, stale or incomplete frames, and repeated session pauses. FOV mapping was checked against KSA's native projection for 1,000 stereo configurations. |
| 2026.11.25.5949 | SteamVR startup fault at 2644 × 2644 per eye | KSA grew the shared cloud targets to 661 × 661 at 12:45:02.286. Windows recorded an NVIDIA driver fault at 12:45:02.343 and SteamVR logged `vkGetFenceStatus` returning `VK_ERROR_DEVICE_LOST` at 12:45:02.350, before its first projection-view log. KSA reported device loss from `Program.Dispose`. |
| 2026.11.25.5949 | Second SteamVR startup fault | KSA logged the same growth to 661 × 661 at 13:01:00.389. Windows recorded the GPU fault at 13:01:00.452. SteamVR logged no projection views for this run. |
| 2026.11.25.5949 | Full renderer rebuild still reproduced the fault | The rebuild applied the final cloud extents before the first eye draws. The render-only mode lost the device at the graphics queue wait in KSA frame 332. The experiment was removed once validation identified the gizmo attachments. |
| 2026.11.25.5949 | Validation reproduced the invalid attachment sizes | Vulkan validation flagged `vkCmdBeginRendering` in the first render-only frame. The shared 1920 × 1200 color and depth views could not cover the 2644 × 2644 render area. IL inspection traced the pair to `GizmoPass.Run` and the window-sized allocations in `BuildColorImage` and `BuildDepthImage`. |
| 2026.11.25.5949 | Allocation-only patch reproduced the fault | The patched allocators were installed, but the same two extent validation errors recurred at frame 438. The native per-viewport resize calls the empty `GizmoPass.Rebuild(IViewport)` overload, so it never reached those allocators. |
| 2026.11.25.5949 | Gizmo resize hooks built | Debug x64 and Harmony checks passed. The headless probe exercised both patched rebuild entry points, verified 2644 × 2644 color and depth sizes and descriptor updates, and checked that undersized attachments block eye recording. |
| 2026.11.25.5949 | SteamVR startup and headset output verified | In the 1920 × 1200 desktop window, both shared gizmo attachments rebuilt to 2644 × 2644 and the render-only frame completed. The same session submitted full 2644 × 2644 stereo from KSA frame 866 after switching off the diagnostic. The headset displayed the game and neither attachment-extent validation error recurred. |
| 2026.11.25.5949 | Final composite built and tested headlessly | Debug x64 compiled. The stereo probe checked both sources, rejected a wrong-sized composite target and a stale generation, and submitted simulated frames with unequal eye extents. Headset color and GPU transfer checks are pending. |

Record the build, runtime, eye extents, camera mode, and graphics settings alongside each result. Track changes in slot ownership, memory after release, and any additional patches with the concrete behavior that required them.

### Startup device-loss diagnostic

In Debug builds, enable **Render eye viewports only (diagnostic)** before starting XR at the failing resolution. KSA records the same eye views and desktop frame, and the runtime receives empty frames. The mod checks that the graphics queue completes the first eligible frame and logs `Completed both KSA eye renders`. A reproduced fault in this mode occurs before any XR image transfer.

If KSA keeps running, turn off the checkbox in the same session to resume the eye copies. The game log records when KSA has submitted both eye draws, when the copy fence signals, and when the mod enters `xrEndFrame` with the released images. The game-frame finalizer writes the original exception to the same log before `Program.Dispose` can replace it with a device-idle failure.
