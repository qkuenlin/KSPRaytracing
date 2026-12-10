// KSP D3D12 bridge: a D3D12 device next to Unity's D3D11 device, on the same GPU, and the interop between both (shared
// textures, one shared fence ordering the work in both directions). See docs/D3D12Interop.md.
//
// Plain C interface: clients build whatever they want on top of the device and queue (KSPRaytracing uses NVRHI) and
// never share C++ types with the bridge, so it can live in its own DLL later and serve several mods.
//
// Threads: KSPD3D12_Initialize / KSPD3D12_Shutdown from the main thread before any render thread work or from a render
// thread event; everything else on Unity's render thread (the D3D11 immediate context is Unity's), unless noted.
//
// A frame of interop work, on the render thread:
//   KSPD3D12_CopyToShared(input)       D3D11 copies Unity's texture into the shared one
//   KSPD3D12_D3D11ToD3D12()            D3D11 signals the fence and flushes, the D3D12 queue waits for it
//   ... record and execute D3D12 work on KSPD3D12_GetQueue() using KSPD3D12_GetResource(texture) ...
//   KSPD3D12_D3D12ToD3D11()            the D3D12 queue signals the fence, D3D11 waits for it
//   KSPD3D12_CopyFromShared(output)    D3D11 copies the shared texture back into Unity's
//
// Shared textures are D3D12 simultaneous access resources: always in the COMMON layout, implicitly promoted for each
// use and decayed back after every ExecuteCommandLists. Never transition them (with NVRHI: automatic barriers off while
// they're used, initial state Common kept).

#pragma once

#include <stdint.h>

struct ID3D11Device5;
struct ID3D11DeviceContext4;
struct ID3D11Texture2D;
struct ID3D12Device5;
struct ID3D12CommandQueue;
struct ID3D12Resource;

#ifdef KSPD3D12_BUILD
#define KSPD3D12_API extern "C" __declspec(dllexport)
#else
#define KSPD3D12_API extern "C"
#endif

typedef struct KSPD3D12_SharedTexture KSPD3D12_SharedTexture; // opaque

// Messages of the bridge (device creation, DRED reports, debug layer, shared texture failures), any thread
typedef void (*KSPD3D12_LogCallback)(const char* message);
KSPD3D12_API void KSPD3D12_SetLogCallback(KSPD3D12_LogCallback callback);

// D3D12 debug layer for the next KSPD3D12_Initialize (slow, development only; needs the Windows "Graphics Tools")
KSPD3D12_API void KSPD3D12_SetDebugLayer(bool enabled);

// Creates the device on the adapter of Unity's D3D11 device. d3d11Resource: Texture.GetNativeTexturePtr() of any
// texture. Returns false on failure (KSPD3D12_GetStatus says why). Calls are counted: each successful one needs its
// KSPD3D12_Shutdown, the device goes with the last one.
KSPD3D12_API bool KSPD3D12_Initialize(void* d3d11Resource);
KSPD3D12_API void KSPD3D12_Shutdown();

// Bumped by every device creation: anything created with an earlier device must be created again
KSPD3D12_API uint32_t KSPD3D12_GetDeviceGeneration();

// Status text (null terminated, truncated to size), returns its full length; any thread
KSPD3D12_API int KSPD3D12_GetStatus(char* buffer, int size);

// The devices and queue (null without a device). Not AddRef'd: valid until KSPD3D12_Shutdown.
KSPD3D12_API ID3D11Device5* KSPD3D12_GetD3D11Device();
KSPD3D12_API ID3D11DeviceContext4* KSPD3D12_GetD3D11Context();
KSPD3D12_API ID3D12Device5* KSPD3D12_GetDevice();
KSPD3D12_API ID3D12CommandQueue* KSPD3D12_GetQueue();

// True once the D3D12 device is removed (reported once in the log with the DRED breadcrumbs and page fault info);
// nothing should be submitted anymore
KSPD3D12_API bool KSPD3D12_IsDeviceLost();

// Fence values. Work submitted so far completes at most at KSPD3D12_GetFenceValue(); the next round of
// KSPD3D12_D3D11ToD3D12 / KSPD3D12_D3D12ToD3D11 signals at most 2 above it. A resource released now can be destroyed
// once KSPD3D12_GetCompletedFenceValue() reaches KSPD3D12_GetFenceValue() + 2. Any thread.
KSPD3D12_API uint64_t KSPD3D12_GetFenceValue();
KSPD3D12_API uint64_t KSPD3D12_GetCompletedFenceValue();

// D3D11 -> D3D12: D3D11 signals after the work issued so far (copies into shared textures) and flushes, the D3D12
// queue waits for it. Returns the fence value.
KSPD3D12_API uint64_t KSPD3D12_D3D11ToD3D12();
// D3D12 -> D3D11: the D3D12 queue signals after the work executed so far, D3D11 waits for it. Returns the fence value.
KSPD3D12_API uint64_t KSPD3D12_D3D12ToD3D11();

// A texture shared by both devices mirroring one of Unity's textures (same size, typed format of its group: RGBA8,
// R8, RGBA32F, RGBA16F, R32F, RG16F), null when unsupported (logged). uav: usable as UAV on D3D12. name: for logs and debuggers.
KSPD3D12_API KSPD3D12_SharedTexture* KSPD3D12_CreateSharedTexture(ID3D11Texture2D* unityTexture, bool uav, const char* name);
// Destroyed once the GPU is done with it (see the fence values): call when the client stopped using it
KSPD3D12_API void KSPD3D12_ReleaseSharedTexture(KSPD3D12_SharedTexture* texture);

// The D3D12 side (not AddRef'd), its size and DXGI format
KSPD3D12_API ID3D12Resource* KSPD3D12_GetResource(KSPD3D12_SharedTexture* texture);
KSPD3D12_API void KSPD3D12_GetTextureInfo(KSPD3D12_SharedTexture* texture, uint32_t* width, uint32_t* height, uint32_t* dxgiFormat);

// D3D11 copies between Unity's texture and the shared one (render thread, before KSPD3D12_D3D11ToD3D12 / after
// KSPD3D12_D3D12ToD3D11)
KSPD3D12_API void KSPD3D12_CopyToShared(KSPD3D12_SharedTexture* texture);
KSPD3D12_API void KSPD3D12_CopyFromShared(KSPD3D12_SharedTexture* texture);
