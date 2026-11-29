# D3D12 interop: ray tracing next to a D3D11 KSP

KSP runs on D3D11 (fast, compatible with every mod) and the ray tracing runs on a separate D3D12 device on the same
GPU, through a native plugin (`native/`, `KSPRaytracingNative.dll` in `GameData/KSPRaytracing/PluginData`). This also
avoids the Unity 2019.4 ray tracing API and its limitations (no instance removal, no refit, same-frame quirks, proxy
objects, driver crashes on mesh swaps). The Unity DXR backend (`-force-d3d12`, `RaytracingScene`) still exists.

## Frame

```
Unity (D3D11), Camera 00                     Native plugin (own D3D12 device, same adapter)
-----------------------------                -----------------------------------------------
BeforeLighting (deferred) / AfterDepthTexture (forward):
  Blit ray origins (ShadowInputs) -> RT
  plugin event (view index):
    staging copies of new meshes, Map DO_NOT_WAIT on earlier ones
    CopyResource RT -> shared input
    Signal fence ------------------------------------------------>  Wait fence
                                                                    new BLASes, skinning + BLAS refits, TLAS build
                                                                    ShadowRays: input -> shared mask (RayQuery)
                                                                    WorldDebugRays (debug view only)
    Wait fence  <------------------------------------------------  Signal fence
    CopyResource shared mask -> mask RT (and the debug output)
AfterScreenspaceMask (sun): ShadowMaskInjector writes the mask into the screen-space shadow mask
```

## Design as built

- **Device**: KSP loads mods from GameData, so Unity never calls `UnityPluginLoad`. C# passes any texture's native
  pointer, the plugin takes the `ID3D11Device` from it, finds its adapter by LUID and creates the D3D12 device there
  (ray tracing tier 1.1 required). NVRHI (submodule, D3D12 backend only) handles command lists, descriptors, barriers
  and acceleration structures.
- **Bridge** (`native/src/Bridge`): the device, the shared textures, the shared fence, the debug layer and DRED live
  behind a plain C interface (`Bridge.h`, `KSPD3D12_*` exports). The ray tracing code (`Plugin.cpp`) only uses that
  interface and builds NVRHI on the bridge's device and queue, so the bridge can become its own DLL / mod serving
  several clients (an upscaler, for example) without sharing C++ types. It's in the same DLL for now. Initialize /
  Shutdown calls are counted (the device goes with the last client); shared textures released by a client are
  destroyed once the fence passes the work submitted before.
- **Loading**: the DLL lives in `PluginData` (KSP tries to load every other `.dll` in GameData as a C# assembly), is
  loaded with `LoadLibrary` and called through `GetProcAddress` delegates (Mono's `DllImport` doesn't see it).
- **Shared textures**: created on D3D11 (`MISC_SHARED_NTHANDLE | MISC_SHARED`) and opened on D3D12 (D3D11 refused
  D3D12-created ones). On D3D12 they're simultaneous access resources: always in the `COMMON` layout, so NVRHI's
  automatic barriers are off while they're used (they would emit invalid layouts and the device gets removed).
  Unity renders into its own RenderTextures, the plugin copies in and out with `CopyResource`.
- **Sync**: one shared fence (created on D3D12, opened with `ID3D11Device5::OpenSharedFence`), one increasing value
  for both directions. Synchronous within the frame.
- **Static geometry**: C# registers each mesh once with pointers to Unity's own GPU buffers
  (`GetNativeVertexBufferPtr` / `GetNativeIndexBufferPtr`, non-readable meshes included) and the vertex layout
  (computed from `GetVertexAttributes`). The plugin copies them to staging buffers, reads them back once the GPU got
  there (no stall), validates layout and indices, and builds one BLAS per mesh. Meshes rebuilt in place (fairings,
  terrain quads) get a new id.
- **Skinned geometry**: Unity 2019.4 doesn't expose skinned vertex buffers. Each skinned mesh is registered once from
  its CPU copy (bind pose, bone weights, indices), each skinned renderer gets its own posed buffer and a BLAS built
  with `ALLOW_UPDATE`. Every frame C# sends its bone matrices, `Skinning.hlsl` poses the vertices and the BLAS is
  refit (rebuilt every 60 refits). Blend shapes and cloth are ignored.
- **Instances**: every frame C# sends {3x4 transform, mesh id, category mask} for every live renderer, the TLAS is
  rebuilt from it. Dead renderers are simply left out. The category goes into each instance's `InstanceID` for the
  world debug view.
- **Scene scan** (`NativeScene`): the renderer filters are shared with the Unity backend (`SceneSources`: layers, IVA
  internals, terrain range, apparent pixel size, invisible helpers). Scans start every 30 frames and are spread over
  frames with a 1 ms budget per frame.
- **Shaders**: HLSL compute with inline `RayQuery` (SM 6.5), compiled with the Windows SDK `dxc` into headers
  embedded in the DLL.
- **Diagnostics**: D3D12 debug layer forwarded to KSP.log (`nativeDebugLayer`, off by default), DRED breadcrumbs and
  page faults logged on device removal, after which the plugin stops submitting work. The debug window shows the frame
  time and the native GPU time (timer queries).

## Milestones

- **M0 toolchain** (done): plugin DLL builds, loads in KSP (D3D11), creates the D3D12 device.
- **M1 interop** (done): D3D12 compute fills a shared texture with a test pattern, Unity displays it.
- **M2 shadow pipeline** (done): ray origins in, mask out, through `ShadowMaskInjector`, with a stub.
- **M3 scene** (done): BLAS per mesh, per-frame TLAS, inline ray traced shadows, world debug view.
- **M4** (in progress): skinned meshes refit every frame (done), scans spread over frames (done). Next: BLAS
  compaction (NVRHI only compacts through RTXMU, needs a manual post-build size query), scan via KSP events instead of
  `FindObjectsOfType`, an asynchronous mode with one frame of latency instead of the GPU-side wait.

## Building

- Visual Studio Build Tools with the **Desktop development with C++** workload (MSVC, CMake, Windows SDK with `dxc`).
- `git submodule update --init` for NVRHI, then configure `native/` with CMake and build `KSPRaytracingNative`
  (Release). The post-build step copies the DLL into the repo's GameData and, with `KSPDir.props`, into the KSP install.
