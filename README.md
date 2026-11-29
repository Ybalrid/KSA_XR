# KSA_XR [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

[OpenXR 1.0](https://www.khronos.org/openxr/) support for [Kittens Space Agency](https://ahwoo.com/app/100000/kitten-space-agency)

This mod is intended to support any OpenXR compatible system implementing the HMD Form Factor, with a primary stereo view.

This mod is written against the [StarMap loader](https://github.com/StarMapLoader/StarMap)

Current main branch tested against KSA build 5949, and StarMap 0.5.4

Note: the above may not apply to the released build, as it may be required to build the current version of the code against the assemblies of the current KSA version.

## Installation

- Download and install [StarMap](https://github.com/StarMapLoader/StarMap) first.
- Download the latest archive from the Releases tab on GitHub.
- Extract the zip content into `Kitten Space Agency\Content\KSA_XR`
- Add the following to `Documents\My Games\Kitten Space Agency\manifest.toml`

```toml
[[mods]]
id = "KSA_XR"
enabled = true
```

##  Usage
- Start your OpenXR runtime (SteamVR, Oculus Link, Virtual Desktop, etc..)
- Start StarMap.exe 

Controller models supplied by the OpenXR runtime take priority. For each tracked grip without a usable runtime model, the mod loads an embedded generic controller through the same controller scene importer. These models remain in their neutral pose.

The generic controller assets come from [WebXR Input Profiles](https://github.com/immersive-web/webxr-input-profiles) and are distributed under their [MIT license](Assets/GenericXRMotionController/LICENSE.md). Their geometry and license are embedded in the mod DLL; a copy of the license is also included in the build output.

## Build Requirements
- Visual Studio 2026
- .net10
- OpenXR 1.0 compliant runtime and hardware

## Dependencies
Managed by NuGet

- Lib.Harmony
- OpenXR.Loader
- OpenXR.NET
- StarMap.API (From their GitHub NuGet repo)

## Development
For ease of development, this repository has a few convenience things:

- The `.csproj` file references KSA's installation folder at the default multi-user configuration (`C:\Program Files\Kitten Space Agency\`)
- `make_mod_junction.bat` is a script that will go (re)create a directory junction inside the Contents directory with the **64bit debug ouptut folder**
- The `.csproj` file implements a build step that copies all the necessary DLLs into this folder from the dependencies. This effectively allows to run the mod directly from Visual Studio
- A debug launch option will start StarMap.exe in the debugger.

