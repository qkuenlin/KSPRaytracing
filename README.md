<img src="docs/logo.png" alt="KSPRaytracing logo" width="96" align="right">

# KSPRaytracing

Hardware ray tracing for Kerbal Space Program 1.12: ray traced sun shadows, global illumination, reflections, glass and
water reflections, and AMD FSR, NVIDIA DLSS or Intel XeSS upscaling.

KSP keeps running on D3D11, its default API, which every mod supports. The ray tracing runs on a separate D3D12 device
on the same GPU, created by a native plugin that shares textures and a fence with Unity's D3D11 device (see
[How it works](#how-it-works)).

**[Download](https://github.com/qkuenlin/KSPRaytracing/releases)** · **[Forum thread](https://forum.kerbalspaceprogram.com/topic/232337-112x-kspraytracing-010-raytracing-for-ksp/)** (discussion, questions and announcements) · **[Issues](https://github.com/qkuenlin/KSPRaytracing/issues)**

## Before / after

Stock KSP 1.12 with Deferred on the left, with KSPRaytracing on the right.

![Before / after comparison: KSC, cockpit, Mun, Minmus, EVA in orbit and Duna](docs/before-after-modded.jpg)

In a modded install (Scatterer, EVE Redux, Parallax Continued and more), before and after:

![Before / after comparison in a modded install: launch pad, Eve, surface base and stations in orbit](docs/before-after.jpg)

## Installation

Download the release zip and merge its `GameData` folder into your KSP install's `GameData`. Install
[Deferred](https://github.com/LGhassen/Deferred) too. The zip includes AMD's FSR DLLs; the source repository doesn't
(see [FSR DLL](#fsr-dll)).

## Requirements

- KSP 1.12 on Windows, started normally (D3D11).
- A GPU with DXR tier 1.1 (inline ray tracing): NVIDIA RTX 20 series or newer, AMD RX 6000 series or newer, Intel Arc.
- The [Deferred](https://github.com/LGhassen/Deferred) mod. The shadows also work with KSP's stock forward rendering,
  but forward rendering is much slower, and the GI, reflections and shading need Deferred's G-buffer. A message is
  shown at startup when Deferred is missing (`warnWithoutDeferred` in the config).
- For FSR: AMD's signed FidelityFX upscaler DLL: in the release zip, not in this repository (see [FSR DLL](#fsr-dll)).
- For DLSS: an NVIDIA RTX GPU, and NVIDIA's signed Streamline and DLSS DLLs (see [DLSS DLLs](#dlss-dlls)).
- For XeSS: any GPU with shader model 6.4 (every one with hardware ray tracing), Intel's signed XeSS DLL (see
  [XeSS DLL](#xess-dll)), and the Microsoft Visual C++ Redistributable (x64) 14.40 or newer.

## Features

All of them can be turned on and off, and tuned, in the settings window (the **RT** button in KSP's toolbar, or **Ctrl+Alt+R**, keys set in
`KSPRaytracing.cfg`). **Save settings** keeps the window's values for the next start
(`GameData/KSPRaytracing/PluginData/settings.cfg`); **Reset to defaults** goes back to the config's.

### Ray traced shadows
- Sun shadows traced from every pixel against the whole ray tracing world, replacing KSP's shadow cascades in the sun's
  screen-space shadow mask: no cascade resolution limits, no shadow acne or peter-panning, shadows at any distance
  within the ray length (10 km by default).
- Soft shadows from the sun's real angular size (scalable), several rays per pixel, denoised by NVIDIA's NRD SIGMA
  (Shadows tab, *Denoiser*: SIGMA or Off).
- Shadows in the IVA, cast by the cockpit and the outside.
- Fades back to KSP's cascades towards the end of the ray traced range, so distant terrain keeps its shadows.

### Ray traced global illumination (RTGI)
- One bounce of diffuse light per pixel from the G-buffer, replacing Deferred's ambient: light bouncing off the ground,
  parts and buildings, color bleeding, ambient occlusion from real geometry.
- Lit by the sun (with its ray traced shadow at the hit), KSP's point and spot lights, its reentry light (on the active
  vessel), emissive surfaces (cockpit lights, engine glow), and the sky captured from KSP's (or Scatterer's) sky.
- Denoised by NRD ReBLUR in NRD's SH mode (spherical gaussians, keeps normal map detail) by default. The denoiser can be
  changed in the settings window (RTGI tab, *Denoiser*: Off, ReLAX, ReLAXSH, ReBLUR, ReBLURSH).
- Traced and denoised at a quarter of the render resolution by default (half per axis), or at full or a sixteenth
  (a quarter per axis) resolution, then upsampled to the image (RTGI tab, *Resolution*).
- Checkerboard rays (half the traced pixels each frame, reconstructed by the denoiser; on by default) and an optional
  screen-space trace before the rays.
- The IVA lit by the GI: KSP's baked IVA lightmaps are dimmed while it does.

### Ray traced reflections
- Glossy reflections from each pixel's roughness (GGX), replacing the reflection probe's specular and Deferred's SSR:
  parts reflecting each other and the terrain, off-screen objects included. Denoised by NRD ReLAX
  in SH mode by default; changed in the settings window (Reflections tab, *Denoiser*: Off, ReLAX,
  ReLAXSH, ReBLUR, ReBLURSH).
- Like the RTGI: a quarter of the render resolution by default, full or a sixteenth selectable (Reflections tab,
  *Resolution*), with checkerboard rays on by default.
- Glass and water reflections: helmet visors, windows and Scatterer's ocean get exact mirror reflections with Fresnel,
  at a quarter resolution by default (full or a sixteenth selectable, Glass, water tab). The ray traced shadows fall on
  Scatterer's ocean too, with its public versions.
- Dark glossy areas of textures (painted windows) optionally treated as mirrors.

### Shading
- GGX/Trowbridge–Reitz specular for the sun and the lights in Deferred's lighting pass, in place of Unity's (Shading
  tab, *Specular shading model*: GGX or Unity; GGX by default).
- EON diffuse ([Portsmouth, Kutz and Hill 2024](https://arxiv.org/abs/2410.18026): Fujii's Oren-Nayar plus its
  multiple scattering, energy preserving) in place of Lambert, in the render's lights and at the rays' hits (Shading
  tab, *Diffuse shading model*: EON or Lambert; EON by default). Its roughness comes from the same surface's GGX:
  - GGX alpha = perceptual roughness² (after the roughness curve below);
  - Oren-Nayar σ = atan(alpha) / √2 (Frostbite's mapping, appendix B of *Moving Frostbite to PBR*);
  - Oren-Nayar A = 1 − 0.5 σ² / (σ² + 0.33), B = 0.45 σ² / (σ² + 0.09);
  - EON roughness r = B / A (Fujii's parameter).
- A tunable roughness curve: Deferred's conversion from KSP's shininess leaves most parts rough, so every pass
  (the RT reflections, the GGX lights and the reflections pass) reads the G-buffer's roughness as roughness ^ x
  (x above 1: smoother; 1.8 by default), with its own curve for the terrain (1 by default). The G-buffer itself is
  left as Deferred wrote it (Shading tab, *Roughness curve* and *Ground's roughness curve*).

### The ray tracing world
- Parts, kerbals (skinned on the GPU every frame), flags, KSC buildings, PQS terrain, IVA interiors, Parallax
  Continued's terrain and scatters (trees, rocks, ground clutter near the camera), planets' oceans and Scatterer's
  ocean (as a sea level sphere).
- Kept in sync incrementally: KSP's events, plus scans spread over frames with a time budget.
- Can skip the outside behind the cockpit while in IVA.

### Upscaling (FSR, DLSS, XeSS)
- AMD FSR (FidelityFX SDK, FSR 4 where the GPU supports it, else FSR 3) for the whole 3D view: galaxy, scaled space,
  local scene, IVA and other mods' effects, all rendered at the lower resolution; the UI stays at the display
  resolution.
- Native AA (no scaling), Quality, Balanced, Performance and Ultra Performance modes, sharpening, and texture mip bias.
- Works in flight, IVA, map view, the tracking station and the editors.
- NVIDIA DLSS Super Resolution (through Streamline) on RTX GPUs, over the same 3D view: DLAA (NativeAA), Quality,
  Balanced, Performance, Ultra Performance. Its model can be chosen (J, K, L, M, or NVIDIA's choice for the scaling).
- Intel XeSS Super Resolution on any GPU, over the same 3D view: Native AA, Ultra Quality Plus, Ultra Quality, Quality,
  Balanced, Performance, Ultra Performance. The same mode renders at a lower resolution than FSR's or DLSS's (Quality:
  1.7x per axis, not 1.5x).
- NVIDIA DLSS Ray Reconstruction (Upscaling tab, with DLSS selected; off by default): one network denoises the ray
  tracing and upscales. While it's on, the shadows', GI's and reflections' own denoisers are off, and each of the three
  traces one ray per pixel at the render resolution, whatever their settings, as do the glass and water reflections
  (never denoised on their own). It needs Deferred; the map view and the
  tracking station are only upscaled. It has its own models (D, E, F, or NVIDIA's choice). KSP's outline and
  glow on the selected parts are drawn after it (not in IVA). In Native AA, outside the cockpit, it runs before the image
  effects (TUFX's exposure, colors, bloom), which then work on the clean image; in the other modes and in IVA, after them.

### Debug and diagnostics
- Per-pass GPU timings and memory (Timings and Memory tabs).
- Debug views: the ray tracing world (lit, albedo, normals, emissive, distance, sun shadow, object categories, instance
  ids, with a pick tool), the GI alone, the reflections alone, glass and water alone, the raw shadow mask, NRD's
  validation overlay, FSR's debug view, the upscaler's inputs (color, depth, motion vectors, and Ray Reconstruction's
  albedos, normals, roughness, hit distance and color without transparent objects), one by one or all in a grid.
- An on/off switch and an A/B bypass to compare with the game's own rendering.

## Mods

### Tested together

Tested in one install of KSP 1.12.5, all loaded together, in these versions (December 2026). Other versions may work as
well, they weren't tested.

| Mod | Version tested |
|---|---|
| [Deferred](https://github.com/LGhassen/Deferred) (required) | 1.3.5.0 |
| [Scatterer](https://github.com/LGhassen/Scatterer) | 0.0878; 0.0856 with the volumetric clouds |
| [EVE Redux](https://github.com/LGhassen/EnvironmentalVisualEnhancements) | 1.11.7.2; 2.1.3.0 with its volumetric clouds (early access, June 2023) |
| [Parallax Continued](https://github.com/Gameslinx/Parallax-Continued) | 1.1.2 (terrain and scatter textures 1.1.1, planet textures 1.0.3) |
| [TUFX](https://github.com/KSPModStewards/TUFX) | 1.1.1 |
| [BurstPQS](https://github.com/Phantomical/BurstPQS) | 1.0.36 |
| [Procedural Tiled Heatshields](https://github.com/timduebi/Procedural-Tiled-Heatshields) | 2.0.0 |
| [Reforged Materials Redux](https://github.com/J4COB1534/Reforged-Materials) | 1.1.3 |
| Kopernicus | release 257 |
| ReStock, ReStock+ | 1.5.1 |
| TexturesUnlimited | 1.6.4.30 |
| Waterfall | 0.11.0 (Stock Waterfall Effects 0.8.0) |
| Firefly | 1.0.6 |
| [Emberwake](https://github.com/Tatara-Works/Emberwake) | 0.15.0 (tested without Firefly) |
| [KSP Tethers](https://github.com/CritZitGaming/KSP-Tethers) | 1.1.0 |
| Conformal Decals | 0.4.2 |
| Distant Object Enhancement | 2.2.1.8 |
| Singularity | 0.994 |
| Shabby | 0.4.2 |
| Kerbal Konstructs | 1.12.3.0 |
| Outer Planets Mod | 2.2.12 |
| KSP Community Fixes | 1.41.1 |
| KSPTextureLoader | 1.0.47 |

And a large set of part and gameplay mods: Near Future Aeronautics 2.1.2, Construction 1.3.3, Electrical 2.0.1,
Exploration 1.1.3, Launch Vehicles 2.2.2, Propulsion 1.3.6, Solar 1.3.3 and Spacecraft 1.4.6, Far Future Technologies
1.4.2, Kerbal Atomics 1.3.4, Cryo Engines 2.0.8, Cryo Tanks 1.6.7, Heat Control 0.6.2, SystemHeat 0.9.1, Space Dust
0.5.5, Kerbalism 3.44, Tantares 28.0, TantaresLV 16.2, and Wild Blue Industries' Blueshift 1.19.1, Buffalo 2 1.12.1,
DSEV 3.35.2 and Pathfinder 1.45.1.

### Mods with specific behavior

Everything below happens through reflection or Unity's own APIs: none of these mods is a dependency, and nothing
happens without them.

- **Deferred**
  - Required for the GI, the reflections and the shading. KSPRaytracing installs its own versions of Deferred's
    reflections pass (where the GI and the RT reflections replace the ambient and the probe's specular) and lighting
    pass (GGX, EON), and gives Deferred's back when they're off.
  - Deferred's SSR is turned off on the flight camera while the RT reflections replace it, and back on afterwards.
  - Deferred's SMAA is turned off while upscaling.
  - Its terrain shaders' stencil value marks the ground (smoothness remapping for the ground).
- **Scatterer**
  - The ray traced shadows go into the sun's screen-space shadow mask before Scatterer reads it: its copy of the mask
    and its caustics include them; its godrays still read KSP's cascade shadow map, which is left untouched.
  - Its ocean is added to the ray tracing world as a sea level sphere, with its water color.
  - RT water reflections read Scatterer's ocean G-buffer (depth, waves' normals). While they're on, Scatterer's own
    ocean sky reflections and its ocean SSR are turned off (in memory only, its settings aren't saved), and given back
    after.
  - Its last public version (0.0878) doesn't give that G-buffer: the plugin makes it from Scatterer's own depth copy and
    wave maps, for the reflections and for the upscaling below.
  - They're drawn right after its ocean, under its atmosphere, the clouds and the other transparent objects.
  - Its ocean reads KSP's cascade shadow map itself, not the screen-space mask. With its public versions (0.0878, 0.0881)
    it gets the ray traced shadows instead: drawn once without shadows and once all in shadow, mixed by rays traced from
    the water (Glass, water tab). Its newer versions' ocean keeps the cascades.
  - Ray Reconstruction is given the waves' normals, the sea's own color as its diffuse albedo and the light it reflects as
    its specular one, which keeps the waves' detail: with the reflectance alone they're blurred as noise.
  - With upscaling, the ocean surface gives the upscaler its depth and motion (Unity's would be the sea floor's under it).
  - Scatterer's TAA and SMAA are turned off while upscaling.
  - Its sky is in KSP's reflection probes: the GI's sky is captured from there when Scatterer is installed.
- **EVE Redux**
  - Cloud shadows and eclipses multiply into the screen-space shadow mask after the ray traced shadows.
  - Its wet surfaces' command buffer runs before the ray tracing, so the puddles' smoothness and normals are
    reflected.
  - Volumetric clouds with upscaling: they're rendered at the render resolution and jittered with the rest of the frame
    (EVE's own reprojection follows the jitter), and remade when the render size changes.
  - Its screen-space cloud quad is never put in the ray tracing world.
- **Parallax Continued**
  - Its terrain shading (textures by slope and altitude) and its KSC ground are reproduced in the ray tracing world's
    materials.
  - Its scatters (drawn with GPU instancing, with no renderers) are read from Parallax's GPU buffers and added as
    instances: trees and rocks up to a distance, ground clutter near the camera, tinted by the terrain's color.
- **TUFX (Unity's post-processing stack)**: its anti-aliasing (FXAA, SMAA, TAA) is turned off while upscaling, and
  given back after. The jitter is applied after TUFX resets the camera's projection. With Ray Reconstruction in Native AA,
  its effects are applied to the denoised image.
- **Waterfall**: with Ray Reconstruction, the engines' heat haze (which bends the image behind it) is drawn on the
  denoised image instead of the noisy one (not in IVA).
- **Emberwake, volumetric clouds and other transparent effects**: Ray Reconstruction is also given the image from before
  they're drawn, to tell them from the surfaces behind them. No change on their side.
- **TexturesUnlimited**: its editor reflection probe (8 bit, rendered once) is passed over for Deferred's HDR VAB/SPH
  probe as the GI's sky in the editors.
- **ReStock**: its depth masks (invisible surfaces closing the mouths of intakes and jet engines, hiding the parts they're
  sunk in) hide the same things from the rays.
- **Procedural Tiled Heatshields**: its weathering (soot and ash streaks) is a transparent layer over the tiles, drawn by
  KSP over the lit image. KSPRaytracing makes it part of the tiles' surface instead:
  - In the rays: the layer isn't hit itself, it's blended on the tiles where the rays hit them (GI, reflections, RT world
    view), and follows the mod when it projects the streaks again along the airflow.
  - In the normal view: it's blended into Deferred's G-buffer before the lighting, and KSP's own drawing of it is skipped
    on the ray traced cameras. The streaks then get the ray traced shadows, GI and reflections of the tiles, and
    Ray Reconstruction has them in its guides instead of taking them for light. On by default, can be turned off in the
    settings window (*Weathering layers lit with the hull*).
  - In both, it changes the tiles' albedo, and takes away their specular and smoothness (soot is matt) 2.5 times faster
    than their color. The mod's textures, placement and strength are used as they are.
  - The tiles' glow is left to KSP, and doesn't light the GI.
- **KSP Tethers**: its ropes are objects of their own that appear in flight, with a mesh rebuilt every frame. New objects
  are looked for on every scan of the scene, and meshes that keep changing shape are followed every frame, as the skinned
  ones are (no change for this mod alone: other mods' are too).
- **BurstPQS**: its terrain quads are created empty and filled later: they're looked at again once they have a mesh.
- **ReStock, SystemHeat**: modules driving an emissive color (ReStock's radiators' heat glow, SystemHeat's color
  animator) light the GI like the stock cockpit lights.

## FSR DLL

The FSR upscaler DLL, `amd_fidelityfx_upscaler_dx12.dll` (about 57 MB), is **not in this repository** (the release
zip has it). To build from source, get it from AMD's
[FidelityFX SDK](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK) (`Kits/FidelityFX/signedbin/`) and
put it in `native/external/FidelityFX/signedbin/`, next to `amd_fidelityfx_loader_dx12.dll`. The native build copies
both into `GameData/KSPRaytracing/PluginData`. Without it, everything else works and the Upscaling tab offers no FSR.

## DLSS DLLs

DLLs of NVIDIA's, **not in this repository**: `sl.interposer.dll`, `sl.common.dll`, `sl.dlss.dll` and `nvngx_dlss.dll`,
and for Ray Reconstruction `sl.dlss_d.dll` and `nvngx_dlssd.dll`. To build with DLSS, get them from the [Streamline SDK](https://github.com/NVIDIA-RTX/Streamline/releases)
2.14.16 (`bin/x64/`, not `bin/x64/development/`) and put them in `native/external/Streamline/bin/`. The native build
copies them into `GameData/KSPRaytracing/PluginData`. Without them, everything else works and selecting DLSS says what
is missing.

## XeSS DLL

`libxess.dll` (about 78 MB) is Intel's, **not in this repository**. To build with XeSS, get it from the
[XeSS SDK](https://github.com/intel/xess/releases) 3.0.2 (`bin/`) and put it in `native/external/XeSS/bin/`. The native
build copies it into `GameData/KSPRaytracing/PluginData`. Without it, everything else works and selecting XeSS says what
is missing.

## How it works

### Overview

```mermaid
flowchart LR
    subgraph KSP["KSP process"]
        subgraph Unity["Unity 2019.4, D3D11"]
            Managed["KSPRaytracing.dll (C#)<br/>RaytracingCamera, NativeScene,<br/>ShadowMaskInjector, Upscaling"]
            Deferred["Deferred / KSP<br/>G-buffer, lighting"]
            D3D11["D3D11 device<br/>Unity's RenderTextures"]
        end
        subgraph Native["KSPRaytracingNative.dll (PluginData)"]
            Plugin["Plugin.cpp<br/>scene, BLAS/TLAS, passes"]
            NRD["NRD<br/>SIGMA, ReBLUR, ReLAX"]
            FSR["Upscaling.cpp<br/>FsrUpscaler.cpp (FidelityFX SDK),<br/>DlssUpscaler.cpp (Streamline),<br/>XessUpscaler.cpp (XeSS SDK),<br/>RayReconstruction.cpp (its guides)"]
            Bridge["Bridge<br/>D3D12 device on the same adapter,<br/>shared textures, shared fence"]
        end
        D3D12["D3D12 device<br/>NVRHI, inline RayQuery (SM 6.5)"]
    end
    Managed -- "LoadLibrary / GetProcAddress<br/>meshes, instances, cameras, settings" --> Plugin
    Managed -- "IssuePluginEvent<br/>(render thread)" --> Plugin
    Plugin --> NRD
    Plugin --> Bridge
    FSR --> Bridge
    Bridge --> D3D12
    Bridge <-->|"shared textures + fence<br/>(CopyResource in and out)"| D3D11
    Deferred --> D3D11
```

- **Device**: KSP loads mods from GameData, so Unity never calls the native plugin's load hook. The C# side passes a
  texture's native pointer; the bridge takes Unity's `ID3D11Device` from it, finds its adapter by LUID and creates a
  D3D12 device there. NVRHI handles command lists, descriptors, barriers and acceleration structures.
- **Loading**: the DLL lives in `PluginData` (KSP would try to load any `.dll` elsewhere in GameData as a C# assembly),
  loaded with `LoadLibrary` and called through `GetProcAddress` delegates.
- **Shared textures**: created on D3D11, opened on D3D12. Unity renders into its own RenderTextures; the plugin copies
  them into the shared ones, works on D3D12, and copies the results back. One shared fence orders both directions on
  the GPU.
- **Scene**: every mesh is registered once from Unity's own GPU buffers (one BLAS each); skinned meshes are skinned on
  the GPU every frame and their BLAS refit; every frame the C# side sends the instances (transform, mesh, material,
  category) and the TLAS is rebuilt. Materials (textures, colors, emission) go into bindless tables for the GI and
  reflection hits.
- **Shaders**: HLSL compute with inline `RayQuery`, compiled with `dxc` and embedded in the DLL. The Unity side's
  shaders are in an asset bundle (`raytracingshaders`).

### A frame

```mermaid
sequenceDiagram
    autonumber
    participant U as Unity camera (D3D11)
    participant P as Native plugin (D3D12)
    participant D as Deferred / KSP passes
    participant UI as UI camera

    Note over U: G-buffer and depth (at the render size with upscaling)
    U->>U: RayInputs: ray origins, NRD guides, IVA and ground masks
    U->>P: plugin event (the camera's view)
    P->>P: copy the inputs in (shared textures), fence
    P->>P: scene updates, skinning, BLAS refits, TLAS
    P->>P: shadow rays + SIGMA
    P->>P: GI rays + ReBLUR diffuse, reflection rays + ReLAX specular
    P->>U: fence, copy the shadow mask, GI and reflections back
    U->>D: sun's screen-space mask: ray traced shadows written in (ShadowMaskInjector)
    D->>D: reflections pass: RTGI and RT reflections replace the ambient and the probes
    D->>D: lighting pass: GGX and EON, shadows from the mask
    U->>U: Scatterer's ocean
    U->>P: glass event: shadow and mirror rays for the ocean
    P->>U: ocean's shadows, then its reflections composited over it
    U->>U: transparent pass (Scatterer's atmosphere, clouds, particles, glass)
    U->>P: glass event: mirror rays for visors and windows
    P->>U: glass reflections, composited over the image
    Note over U: Ray Reconstruction here in Native AA, outside the cockpit: the upscale event below, its output back in the image
    Note over U: image effects (TUFX, Scatterer, EVE)
    UI->>P: upscale event: the 3D view, its depth and motion vectors
    P->>UI: upscaled image, drawn before the UI
```

- **Per camera**: each ray traced camera (`RaytracingCamera`, the flight camera and the IVA camera) has its own view in
  the plugin, with its own textures and denoiser histories. Its command buffer runs before Deferred's reflections pass
  (after the G-buffer), or after the depth texture in forward rendering.
- **Shadows into KSP's pipeline**: the result goes into the sun's screen-space shadow mask (`LightEvent.AfterScreenspaceMask`),
  so KSP's and other mods' shaders see it as the sun's shadows. KSP's cascade shadow map itself is left as it is.
- **Upscaling**: while on, every 3D camera renders into the screen's lower left corner at the render resolution
  (`Camera.rect`) with a jittered projection, so other mods' effects run at that size with no changes on their side.
  The UI camera copies that corner, the upscaler (FSR, DLSS or XeSS) upscales it on the D3D12 device, and the output is
  drawn before the UI.
  For DLSS and XeSS, the pixels something nearer has just moved off get a motion off the screen (`UncoveredMotion.cpp`):
  they would otherwise keep copies of a craft over a dark sky.
- **Ray Reconstruction**: the noisy image, turned to linear, with guides made from the ray traced views' textures
  (`RayReconstructionInputs.hlsl`): albedo, specular albedo, normals and roughness, view depth and the reflection rays'
  hit distance, the IVA camera's over the flight camera's; and the image copied before the transparent pass
  (`TransparentLayers.cs`).
  - In Native AA without the IVA camera, it runs in the flight camera, after the transparent pass: its input is the raw
    HDR image, its output replaces it, and the image effects come after.
  - Otherwise it runs at the upscalers' place, on the final image: the flight camera's own image is smaller than the
    screen, or the cockpit is still to be drawn over it. The copy from before the transparent pass hasn't gone through the
    image effects there, so it differs from the final image by what they change.

More detail on the interop: [docs/D3D12Interop.md](docs/D3D12Interop.md).

## Configuration

`GameData/KSPRaytracing/KSPRaytracing.cfg` holds the defaults (ray length, layers, IVA, skinned meshes, shadow samples,
Parallax scatter distances and budgets, glass materials, the window's keys). Notable:

- `rtgi = true` registers every mesh with its UVs, normals and materials, needed for the GI, the reflections and the
  glass reflections (on by default). With `false`, only the shadows run, with less memory.
- `nativeDebugLayer = true` forwards the D3D12 debug layer to KSP.log (slow, needs Windows' Graphics Tools).

## Building

1. Copy `KSPDir.props.example` to `KSPDir.props` and set your KSP install path.
2. **Native plugin**: Visual Studio Build Tools with the *Desktop development with C++* workload (MSVC, CMake, the
   Windows SDK with `dxc`). Run `git submodule update --init` (NVRHI, NRD, NRI), put the FSR DLL in place (see
   [FSR DLL](#fsr-dll)), configure `native/` with CMake and build `KSPRaytracingNative` in Release. `-DKSP_DEPLOY=OFF` leaves
   your KSP install alone. The DLL, its PDB and
   the FidelityFX DLLs are copied into `GameData/KSPRaytracing/PluginData` of the repo and of your install.
3. **C# plugin**: build `KSPRaytracing.sln` (Rider: the `KSP (DX11)` run configuration builds, then starts KSP). The build copies
   `KSPRaytracing.dll` and the default config into `GameData/KSPRaytracing` of your install.
4. **Shaders**: open `shaders/KSPRaytracingShaders` with Unity 2019.4.18f1 and run *Assets > Build KSPRaytracing
   shaders*. The bundle is written to `GameData/KSPRaytracing/Shaders` and copied into your install.

The `.run` configuration assumes KSP in `~/Desktop/KSP Dev`, adjust it in Rider if yours is elsewhere.

The Unity DXR backend (`-force-d3d12`, `RaytracingScene`) still exists, with the shadows only; the native D3D11 mode
is the one to use.

## License

MIT, see [LICENSE](LICENSE). Third party: NVRHI and NRI (NVIDIA, MIT), NRD (NVIDIA RTX SDKs license),
Streamline (NVIDIA, MIT), DLSS (NVIDIA RTX SDKs license), XeSS (Intel Simplified Software License), the FidelityFX SDK and its signed DLLs (AMD, MIT), Unity's
built-in deferred shaders (MIT); see [Licenses](Licenses).

KSPRaytracing uses NVIDIA® Real-time Denoisers (NRD) and NVIDIA® DLSS, © NVIDIA Corporation. It is not sponsored or endorsed by NVIDIA,
AMD or Unity Technologies.
