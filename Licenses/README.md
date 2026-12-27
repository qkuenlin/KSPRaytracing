# Third-party licenses

KSPRaytracing is licensed under the MIT license (`LICENSE`). It uses or ships these components, each under its own
license:

| Component | Used for | License |
|---|---|---|
| [NVRHI](https://github.com/NVIDIA-RTX/NVRHI) | D3D12 command lists, resources, acceleration structures (in `KSPRaytracingNative.dll`) | MIT, `NVRHI-LICENSE.txt` |
| [NRI](https://github.com/NVIDIA-RTX/NRI) | NRD's rendering interface (in `KSPRaytracingNative.dll`) | MIT, `NRI-LICENSE.txt` |
| [NRD](https://github.com/NVIDIA-RTX/NRD) | SIGMA, ReBLUR and ReLAX denoisers (in `KSPRaytracingNative.dll`, object code) | NVIDIA RTX SDKs license, `NRD-LICENSE.txt` |
| [FidelityFX SDK](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK) | FSR: its API headers, and the signed `amd_fidelityfx_loader_dx12.dll` and `amd_fidelityfx_upscaler_dx12.dll` shipped in `PluginData` | MIT (the headers and the signed DLLs are in the license's MIT list), `FidelityFX-LICENSE.md` |
| [Streamline](https://github.com/NVIDIA-RTX/Streamline) | DLSS's integration: its API headers, and the signed `sl.interposer.dll`, `sl.common.dll`, `sl.dlss.dll` and `sl.dlss_d.dll` shipped in `PluginData` | MIT, `Streamline-LICENSE.txt` |
| [DLSS](https://github.com/NVIDIA/DLSS) | DLSS Super Resolution and Ray Reconstruction: the signed `nvngx_dlss.dll` and `nvngx_dlssd.dll` shipped in `PluginData` | NVIDIA RTX SDKs license, `DLSS-LICENSE.txt` |
| [XeSS](https://github.com/intel/xess) | XeSS Super Resolution: its API headers, and the signed `libxess.dll` shipped in `PluginData` | Intel Simplified Software License, `XeSS-LICENSE.txt`, and its own third parties', `XeSS-third-party-programs.txt` |
| Unity built-in shaders | The deferred lighting and reflections passes start from Unity's `Internal-DeferredShading` and `Internal-DeferredReflections` (in the `raytracingshaders` bundle) | MIT, `Unity-BuiltinShaders-LICENSE.txt` |

KSPRaytracing uses NVIDIA® Real-time Denoisers (NRD) and NVIDIA® DLSS, © NVIDIA Corporation. It is not sponsored or endorsed by NVIDIA,
AMD or Unity Technologies.

KSPRaytracing works with the [Deferred](https://github.com/LGhassen/Deferred) mod at runtime (it reads the globals and
stencil values Deferred sets, and installs its own lighting passes in place of Deferred's); it contains none of
Deferred's code.
