# KSA_XR [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT) [![Main preview](https://github.com/Ybalrid/KSA_XR/actions/workflows/main-preview.yml/badge.svg)](https://github.com/Ybalrid/KSA_XR/actions/workflows/main-preview.yml)

[OpenXR 1.0](https://www.khronos.org/openxr/) support for [Kittens Space Agency](https://ahwoo.com/app/100000/kitten-space-agency)

This mod is intended to support any OpenXR compatible system implementing the HMD Form Factor, with a primary stereo view.

This mod is written against the [StarMap loader](https://github.com/StarMapLoader/StarMap)

The current source targets KSA 2026.12.7.6067 (build 6067) and StarMap 0.5.4.

Note: the above may not apply to the released build, as it may be required to build the current version of the code against the assemblies of the current KSA version.

## Features

- 6 DoF stereo from the game's desktop camera, with both eyes drawn offscreen in one game frame
- You can see your controllers
- ... Currently nothing else. 😹

## Installation

The easiest way to install the *lattest release*  of the game is to do it via the Borea mod manager. [Listing on Borea!](https://ksamodding.github.io/Borea/mod/KSA_XR/)

### Manual installation

- Download and install [StarMap](https://github.com/StarMapLoader/StarMap) first.
- Download the mod ZIP from the Releases tab on GitHub. Main previews are labeled with the KSA build they target.
- Extract the ZIP so `mod.toml` ends up at `Kitten Space Agency\Content\KSA_XR\mod.toml`.
- Add the following to `Documents\My Games\Kitten Space Agency\manifest.toml`

```toml
[[mods]]
id = "KSA_XR"
enabled = true
```

##  Usage

- Start your OpenXR runtime **First** (SteamVR, Oculus Link, Virtual Desktop, etc..)
- Start StarMap.exe 

A new HUD window called **`KSA_XR`** will appear that allows you to set a rendering buffer size multiplier between 0.5x and 2.0x, and allow you to start the OpenXR session.

Before doing so, in the game's own graphical option, I recommend that you:

- Disable vsync
- Disable the frame limiter
- Lower every graphical setting you can!!

The resolution scale sets each eye's offscreen and swapchain size. XR reserves two of the game's four secondary camera slots until you end the session. Some effects use a different rendering path in secondary cameras. [Offscreen stereo rendering](docs/offscreen-stereo.md). Things like motor exhaust are not working on the XR vew for now.

Controller models supplied by the OpenXR runtime take priority. For each tracked grip without a usable runtime model, the mod loads an embedded generic controller through the same controller scene importer. These models remain in their neutral pose.

The generic controller assets come from [WebXR Input Profiles](https://github.com/immersive-web/webxr-input-profiles) and are distributed under their [MIT license](Assets/GenericXRMotionController/LICENSE.md). Their geometry and license are embedded in the mod DLL; a copy of the license is also included in the build output.

## Build Requirements
- Visual Studio 2026
- .net10
- OpenXR 1.0 compliant runtime and hardware

## Dependencies
Managed by NuGet

- Lib.Harmony
- OpenXR.Loader (vendored in `nuget/`)
- OpenXR.NET
- StarMap.API

## XR Runtime feature check

| Feature           | SteamVR | Oculus (Meta Quest Link)  | VDXR                           |
|-------------------|---------|----------------------------------|----------------------------------|
| Controller Models | ✅(Using XR_EXT_(interaction)_render_model)| ✅ (Using XR_FB_render_model) | ❌ (Fallback to generic models) |


## Development
For ease of development, this repository has a few convenience things:

- The `.csproj` file references KSA's installation folder at the default multi-user configuration (`C:\Program Files\Kitten Space Agency\`)
- `make_mod_junction.bat` is a script that will go (re)create a directory junction inside the Contents directory with the **64bit debug ouptut folder**
- The `.csproj` file implements a build step that copies all the necessary DLLs into this folder from the dependencies. This effectively allows to run the mod directly from Visual Studio
- A debug launch option will start StarMap.exe in the debugger.

The Main preview workflow builds Windows x64 Release archives for specific KSA builds. [CI and deploy key setup](docs/ci.md)

## Legal

This mode is licensed under the [MIT license](LICENSE.md). The mod uses the OpenXR API, which is a Khronos Group standard.

*OpenXR™ is a trademark owned by The Khronos Group Inc. and is registered as a trademark in China, the European Union, Japan and the United Kingdom.*
