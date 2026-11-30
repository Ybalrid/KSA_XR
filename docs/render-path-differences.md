# Rendering differences in offscreen stereo

This comparison is based on the installed `KSA.dll` and shaders from KSA **2026.11.25.5949**. In flight, `Program.RenderGame` calls `RenderViewport` for each visible secondary viewport, then switches back to `MainViewport` for the desktop scene. XR uses two of those secondary viewports, the same type used by **View → Add Camera**. [Offscreen stereo rendering](offscreen-stereo.md)

## Flight passes

| Feature | Desktop main view | XR secondary views |
| --- | --- | --- |
| Vessels, terrain, sky, atmosphere, and clouds | Drawn by the flight renderer. | Drawn by `RenderViewport`. Cloud history is tracked per viewport. |
| Engine flame and heat shimmer | Drawn by `VolumetricExhaustRenderer.Render` at `RenderGame` IL offset `0B4E`. | The exhaust draw is absent. |
| Lingering plume trails and explosion volumes | Drawn through the volumetric trail raymarcher. | The trail branches in `CloudRenderer` require `ViewportResources.IsMain`. The regular cloud draw still runs. |
| Particle geometry | The main path calls `ParticleSystem.WriteCommandsColorOpaque` and `WriteCommandsColorTranslucent`. | These particle draws are absent. |
| Ocean | `OceanRenderer.Render` and `RenderUnderwater` draw water and underwater effects. | Both draws are absent. The missing surface was observed in the headset. |
| Lighting and bloom | The main path uses clustered lighting and runs ambient occlusion, cascaded shadows, screen-space cloud shadows, and scene-wide bloom when enabled. | The secondary preset uses forward lighting. Both paths call `SunbloomRenderer.Render`. |

## Engine exhaust

Shock cells and Mach diamonds belong to the nozzle plume. The volumetric trail lingers behind the moving vehicle. [KSA's plume rendering notes](https://ahwoo.com/news/3677275/kitten-space-agency/one-year-of-kitten-space-agency)

`Program.OnPreRender` builds nozzle plume instances using `Program.GetCamera()`. The plume renderer downsamples scene depth, draws and upsamples the exhaust, and runs a screen-copy and blur pass when heat refraction is active. Its scratch sizes derive from `Core.Renderer.Extent`, and its descriptors bind main-view depth, color, and transparency targets. Adding the draw for each eye requires that eye's camera-relative plume data, scene depth, and correctly sized intermediate and composite targets.

Exhaust light is submitted separately by `Vehicle.UpdateExhaustLights`. `Program.UpdateRenderingResources` writes forward lights for each visible viewport, so nearby surfaces can still pick up exhaust or explosion light in XR.

## Ocean

The surface and underwater calls are in the main-view section of `RenderGame` at IL offsets `09CA` and `0C68`. `OceanRenderer.Render` takes a viewport and uses its camera for terrain LOD and culling. The draw binds the main view's offscreen target, and wave generation runs inside the surface pass. Refraction samples scene color and depth copies. `Program.RebuildRenderer` supplies the same refraction color copy target to the ocean and exhaust renderers. A stereo draw needs eye-specific culling, target bindings, and refraction inputs at the correct extent.

## Vehicle editor

The headset goes blank in vehicle build mode. With `Program.EditorFlag` set, `Program.Render` dispatches to `RenderEditor`, which draws the main viewport and skips the secondary viewport loop in `RenderGame`. The mod also checks `EditorFlag` during stereo preparation and ends the XR frame with zero layers in this mode. Editor stereo would need eye draws through the editor path and access to its prepared part geometry. [XR frame preparation and submission](../Sources/KSA.XR/StereoFrames.cs#L62)

## Map mode

The original stereo path anchored the headset to `BaseCamera` even when the desktop entered map mode. `XrViewports.PrepareCameras` now uses `GameViewport.GetCamera()` on the main viewport each frame. It selects `MapCamera` in `CameraMode.Map` and `BaseCamera` in the other modes. The flight viewport loop draws both eyes using their tracked transforms and XR projections around the active anchor. KSA's `SetCameraMode` also switches controllers and can clear held vehicle input, so the anchor is selected through the getter. [XR camera preparation](../Sources/KSA.XR/XrViewports.cs#L91)

The headless probe verified both eye poses and the controller anchor rotation on entry to map mode and return to orbit mode. Headset verification is pending.

## Color submitted to OpenXR

`RenderViewport` resolves scene color into `OffscreenTarget.ColorImage`, then runs the viewport's final composite into `MainTarget`. XR copies the resolved scene color. The final tone-map or CMAA2 output, depending on settings, is written to the later target. The desktop records ocean, exhaust, and particle draws before its final composite. [Eye image selection](../Sources/KSA.XR/XrViewports.cs#L73)
