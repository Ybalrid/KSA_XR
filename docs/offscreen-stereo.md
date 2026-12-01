# Offscreen stereo rendering

Both eyes render during one `Program.OnFrame` through KSA's secondary viewport path. They share one game update and XR display time. KSA draws three scene views and presents the desktop once with its normal camera and UI. A separate Vulkan submission copies the two eye images.

The implementation targets KSA build **2026.11.25.5949**. The render order and ownership rules were inspected in `KSA.dll` and `Planet.Render.Core.dll`. The verification table records the live tests so far. [Frame orchestration and copies](../Sources/KSA.XR/StereoFrames.cs) · [Viewport leases and Harmony hooks](../Sources/KSA.XR/XrViewports.cs)

## Viewport leases

KSA preallocates four `ViewportType.Secondary` game viewports at 500 × 500. The registry has eight slots in total, including the main view, a part thumbnail view, and two crew portrait views. `Program` seals allocation after creating them. **View → Add Camera** uses `ViewportRegistry.TryOpenSecondaryViewport` and docking cameras use `TryClaimSecondaryViewport`. Both draw from the same four-slot pool.

XR claims two secondary viewports with separate `IViewportOwner` instances. Each owner gets one lease. With XR holding two, at most two remain for Add Camera and docking cameras. A failed claim or setup rolls back both leases. Existing cameras keep their slots.

KSA owns the cameras, shader slots, render targets, and related renderer resources. The mod calls `RequestResize` when it claims a view. `Program.OnFrameViewports` checks for pending resize even when the view is hidden, and `RebuildViewport` waits for GPU work and rebuilds dependent resources.

The leases and allocations survive `STOPPING → IDLE → READY`, with both views hidden while paused. Explicit End, session loss, or failed setup returns both owners to the pool. `ReleaseSecondaryViewport` clears pending resize and restores the defaults. The mod then requests each view's previous size. That allocation change is deferred until KSA processes it, and a new owner can supersede the request. Shared cloud scratch can outlive the view resize.

## Eye resolution

Each leased viewport uses `eyeRenderTargetSizes[eye]`, the exact width and height passed to `xrCreateSwapchain` after applying the XR resolution scale. KSA's `GameViewport.ApplyResize` updates the camera size and rebuilds both owned targets at those dimensions. Desktop window size is independent of eye size. Changing the scale takes effect at the next session start. [Swapchain allocation](../Sources/KSA.XR/OpenXR.cs) · [OpenXR swapchain dimensions](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrSwapchainCreateInfo.html)

The mod waits for both resolved color images to reach their requested extent before showing either eye. It checks their identity and generation again before copying. Startup logs report requested slot and swapchain sizes. The first submitted pair logs the game frame number and verified extents, and the debug UI shows each leased viewport's current size.

When the rendered and submitted FOV match, the full source maps to the swapchain without spatial scaling. Submitting the runtime FOV through the crop path can select a smaller rectangle, which the blit scales up to the swapchain extent.

KSA's `GizmoPass.Run` uses each viewport's offscreen extent as its render area and draws into the same shared gizmo color and depth images. The stock allocators use the window extent. The `GizmoPass.Rebuild(IViewport)` call in the per-viewport resize path is empty. The mod runs after `Program.RebuildViewport` and `Program.RebuildRenderer`, which both wait for GPU work, and resizes the existing images to the largest width and height needed by the window and all registered gizmo views. It updates the copy descriptor when the color view changes. `Copy.frag` reads absolute pixel coordinates, so a smaller viewport composites from its own region of the shared image. The stereo preparation hook verifies both attachment sizes before showing the eye viewports. [Gizmo resize patch](../Sources/KSA.XR/GizmoPassPatches.cs)

## Frame sequence

1. **Prepare the eyes.** A prefix on `Program.OnPreRender(double)` runs after the desktop UI and camera updates and before per-view render preparation. It polls events and waits and begins one XR frame for a running session. If `shouldRender` and both target sizes are ready, it locates both eyes and the tracked grips for one predicted display time. Both eye cameras use the active desktop camera's pose and follow context and the desktop viewport's IVA flag. The mod sets the eye offsets in CCE and uses each camera's symmetric projection before KSA uploads shader data. Both views are visible for rendering and hidden during KSA's UI and input passes. The editor path pumps empty XR frames.
2. **Let KSA render.** `Program.UpdateShaderData` and `UpdateRenderingResources` populate the camera data and prepare vessels for visible views. `Program.RenderGame` calls `RenderViewport` for each visible secondary using the game's acquired command buffer. When fresh Sun shadow uniforms are available, the mod defers the two eye calls until after the desktop render and records them into the same command buffer. Each call uses that view's owned color and depth, resolves the attachments, and composites to the view's own `MainTarget`. The postfix records each eye's resolved color handle and generation. The existing controller hook selects the eye by viewport identity. [Sun shadows](render-path-differences.md#sun-shadows) · [Controller draw hook](../Sources/KSA.XR/XrControllerScene.cs)
3. **Copy and submit the pair.** A postfix on the three-span `Core.Renderer.TrySubmitFrame` overload tracks success for that renderer and game frame. The StarMap callback after `Program.OnFrame` checks that the game frame advanced once and both outputs still have the recorded handles and generations, then copies and submits the pair. A skipped render, rebuild, incomplete pair, or invalid tracking ends the XR frame with zero layers. The callback hides both views before the next UI pass. A finalizer on `Program.OnFrame` ends an outstanding XR frame and hides the views if the game method throws. Event polling continues while paused or on frames that skip render preparation. [StarMap after-frame callback](../Sources/KSA.XR/ModInit.cs) · [OpenXR frame state](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrFrameState.html)

The source is the resolved `OffscreenTarget.ColorImage`. The secondary pass leaves it available for shader reads, and `RenderImage.EnsureUsageFlags` adds transfer source usage to the single-sample color image. The mod reads and restores its tracked layout through `RenderImage.GetState` and selects formats with blit support at setup. Each eye's own extent drives the crop calculation. OpenXR receives color projection views. [FOV crop mapping](../Sources/KSA.XR/XrFovMapping.cs)

KSA draw submission, the copy, and the OpenXR binding use the same `Graphics` queue. The mod waits with `XR_INFINITE_DURATION` on both acquired runtime images before writing. It records both blits together, restores the KSA layouts and the runtime's color attachment layouts, and waits for the copy fence before release. A failed transfer logs the error and continues with empty frames until session restart. [Vulkan setup](../Sources/KSA.XR/VulkanInitPatches.cs) · [Vulkan blit requirements](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBlitImage.html) · [OpenXR Vulkan swapchain image state](https://github.com/KhronosGroup/OpenXR-Docs/blob/main/specification/sources/chapters/extensions/khr/khr_vulkan_enable.adoc#swapchain-image-resource-state) · [OpenXR image wait](https://registry.khronos.org/OpenXR/specs/1.1/man/html/xrWaitSwapchainImage.html)

## Costs and side effects to measure

| Area | In-game checks |
| --- | --- |
| Shared camera slots | Existing secondary and docking cameras keep working. Two slots remain reserved while XR is paused and become available on End. Check slot contention and immediate reuse of a released view. |
| Image memory and resize | Two larger owned surfaces add resolved color, composite color, depth, optional MSAA, and cloud history. The shared cloud and gizmo images can grow to fit a larger viewport. Measure memory at startup, during resize, and after releasing and reopening the same slots. |
| Cloud history | `CloudRenderer.GetResources` indexes resources by shader slot. Each slot has its own alternating history images, previous matrices, camera identity, and frame number. The eyes have separate history slots. Check for streaking on motion, during resize or recenter, after pause, and when another camera reuses a slot. |
| Scene parity | The secondary path uses forward lighting. XR includes the ocean surface, nozzle plumes, rings and a shared Sun shadow path. Compare in flight near terrain and water and in IVA. [Render path comparison](render-path-differences.md) |
| Sun shadows | Both eyes borrow the native terrain and cascade textures and allocate per-eye sampling uniforms. Check shadow alignment, desktop map coverage during head turns, and shadow settings changes while stereo is active. |
| Desktop and pacing | Native window acquire and present still drive the loop. Measure GPU time for the three views, XR frame pacing, and the cost of the copy fence. Check desktop camera, UI and input, and try window resize, minimize, and restore. |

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

Record the build, runtime, eye extents, camera mode, and graphics settings alongside each result. Track changes in slot ownership, memory after release, and any additional patches with the concrete behavior that required them.

### Startup device-loss diagnostic

In Debug builds, enable **Render eye viewports only (diagnostic)** before starting XR at the failing resolution. KSA records the same eye views and desktop frame, and the runtime receives empty frames. The mod checks that the graphics queue completes the first eligible frame and logs `Completed both KSA eye renders`. A reproduced fault in this mode occurs before any XR image transfer.

If KSA keeps running, turn off the checkbox in the same session to resume the eye copies. The game log records when KSA has submitted both eye draws, when the copy fence signals, and when the mod enters `xrEndFrame` with the released images. The game-frame finalizer writes the original exception to the same log before `Program.Dispose` can replace it with a device-idle failure.
