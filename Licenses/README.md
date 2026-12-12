# Third-party licenses

KSPRaytracing is licensed under the GPL-3.0 (`LICENSE`). It uses or ships:

| Component | Used for | License |
|---|---|---|
| [NVRHI](https://github.com/NVIDIA-RTX/NVRHI) | D3D12 command lists, resources, acceleration structures (in `KSPRaytracingNative.dll`) | MIT, `NVRHI-LICENSE.txt` |
| [NRI](https://github.com/NVIDIA-RTX/NRI) | NRD's rendering interface (in `KSPRaytracingNative.dll`) | MIT, `NRI-LICENSE.txt` |
| [NRD](https://github.com/NVIDIA-RTX/NRD) | SIGMA, ReBLUR and ReLAX denoisers (in `KSPRaytracingNative.dll`) | NVIDIA RTX SDKs license, `NRD-LICENSE.txt` |
| [FidelityFX SDK](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK) | FSR: its API headers, and the signed `amd_fidelityfx_loader_dx12.dll` and `amd_fidelityfx_upscaler_dx12.dll` shipped in `PluginData` | MIT (the headers and the signed DLLs are in the license's MIT list), `FidelityFX-LICENSE.md` |
| [Deferred](https://github.com/LGhassen/Deferred) | Small rendering helpers adapted from it (`Utils.cs`) | GPL-3.0 |
