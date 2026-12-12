# KSPRaytracing

Hardware ray traced sun shadows for Kerbal Space Program, using Unity 2019.4's experimental DXR API.

Requirements:
- KSP 1.12 started with `-force-d3d12`, and a DXR capable GPU.
- The [Deferred](https://github.com/LGhassen/Deferred) mod (a CKAN dependency, see `CKAN/KSPRaytracing.netkan`).
  Ray traced shadows also work with KSP's stock forward rendering, but forward rendering itself is much slower;
  a message is shown at startup when Deferred is missing (`warnWithoutDeferred` in the config).

## How it works

- **Ray tracing world** (`RaytracingScene`): hidden proxy copies of parts, KSC, PQS terrain (within ray range),
  IVA interiors and optionally kerbals, rebuilt as the scene changes. Proxies keep Unity's acceleration structure
  safe from KSP destroying or rebuilding its meshes.
- **Shadows** (`RaytracingCamera`): one hard shadow ray per pixel, from world positions reconstructed from depth.
- **Integration** (`ShadowMaskInjector`): the result replaces (or is combined with) the shadow cascades in the sun's
  screen-space shadow mask (`LightEvent.AfterScreenspaceMask`). The cascade shadow map itself is untouched, and mods
  that combine into the mask afterwards (EVE-Redux cloud shadows and eclipses, Scatterer caustics) stack on top.
- **Debug window** (Ctrl+Alt+R): toggles and a view of the ray tracing world (shaded, normals, distance, sun shadow,
  categories, instance ids).

## Building

1. Copy `KSPDir.props.example` to `KSPDir.props` and set your KSP install path.
2. Plugin: build `KSPRaytracing.sln` (Rider: the `KSP (DX12)` run configuration builds, then starts KSP).
   The build copies `KSPRaytracing.dll` and the default config into `GameData/KSPRaytracing` of your install.
3. Shaders: open `shaders/KSPRaytracingShaders` with Unity 2019.4.18f1 and run *Assets > Build KSPRaytracing shaders*.
   The bundle is written to `GameData/KSPRaytracing/Shaders` and copied into your install.

The `.run` configuration assumes KSP in `~/Desktop/KSP Dev`, adjust it in Rider if yours is elsewhere.
