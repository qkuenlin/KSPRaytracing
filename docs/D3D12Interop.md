# D3D12 interop: ray tracing next to a D3D11 KSP

Goal: run KSP on D3D11 (fast, compatible with every mod) and do the ray tracing on a separate D3D12 device on the
same GPU, through a native plugin. This also removes the Unity 2019.4 ray tracing API and its limitations
(no instance removal, no refit, same-frame quirks, proxy objects, driver crashes on mesh swaps).

## Architecture

```
Unity (D3D11)                                Native plugin (own D3D12 device, same adapter)
-------------                                -----------------------------------------------
G-buffer / depth
  Blit ray origins -> RT (D3D11)
  plugin event: CopyResource -> shared tex A ---- Signal fence F ---->  Wait F
                                                                         TLAS build/refit
                                                                         compute + RayQuery: A -> mask B
  Wait fence G  <------------------------------- Signal fence G ------  (shared tex B)
  plugin event: CopyResource B -> mask RT
ShadowMaskInjector writes the mask into the sun's screen-space shadow mask (unchanged)
```

- **Device**: `UnityPluginLoad` gets the `ID3D11Device` (`IUnityGraphicsD3D11`), finds its adapter LUID
  (`IDXGIDevice` -> `IDXGIAdapter::GetDesc`), and creates a D3D12 device on that adapter
  (`IDXGIFactory4::EnumAdapterByLuid`). Check `D3D12_RAYTRACING_TIER_1_1` and shader model 6.5 (inline `RayQuery`).
- **Shared resources**: textures created on D3D12 with `D3D12_HEAP_FLAG_SHARED`, NT handle via `CreateSharedHandle`,
  opened on D3D11 with `ID3D11Device1::OpenSharedResource1`. Unity can't render into external textures, so Unity
  renders into its own RenderTextures and the plugin copies in/out on the render thread (`GetNativeTexturePtr`).
- **Sync**: shared fences (`D3D12_FENCE_FLAG_SHARED`, opened with `ID3D11Device5::OpenSharedFence`),
  `ID3D11DeviceContext4::Signal/Wait` on Unity's side, `ID3D12CommandQueue::Wait/Signal` on ours.
  First version is synchronous within the frame (the ray tracing work is well under a millisecond); a one frame
  latency mode can avoid the GPU-side wait later.
- **Plugin calls on the render thread**: `CommandBuffer.IssuePluginEventAndData` at the right camera events.
- **Geometry**: C# hands mesh data (positions + indices) to the plugin once per mesh -> BLAS (compacted later).
  Every frame C# passes the instance list (3x4 transform, mask, BLAS id) -> TLAS build. Skinned meshes: BLAS built
  with `ALLOW_UPDATE` and refit in place with new vertex positions. Instances can simply be removed.
  No proxy GameObjects needed: the plugin owns copies of the geometry.
- **Shaders**: HLSL compute with inline `RayQuery` (SM 6.5), compiled offline with `dxc`, shipped as `.cso`
  next to the plugin (or embedded).

## Milestones

- **M0 toolchain**: plugin DLL builds, loads in KSP (D3D11), logs the adapter, D3D12 device creation, ray tracing
  tier and highest shader model.
- **M1 interop**: D3D12 compute fills a shared texture with a test pattern, Unity displays it (debug view).
  Validates shared textures, fences and render-thread plugin events end to end.
- **M2 shadow pipeline**: ray origins in, mask out, through `ShadowMaskInjector`; ray tracing replaced by a stub
  (e.g. everything lit / a test pattern in world space).
- **M3 scene**: BLAS per mesh from KSP meshes, per-frame TLAS, inline ray traced shadows. Reuse the current scene
  scan and filters (layers, pixel size, IVA, terrain range) on the C# side.
- **M4**: skinned refit every frame, terrain churn, BLAS compaction, perf (async mode, scan via KSP events).

## Toolchain (needed before M0)

- Visual Studio 2022 Build Tools (free) with the **Desktop development with C++** workload: MSVC, CMake and a
  Windows 11 SDK (D3D12 headers, `dxc.exe` with shader model 6.5+).
- Unity native plugin headers: `C:\Program Files\Unity\Editor\Data\PluginAPI` (already installed).
