// KSPRaytracingNative: D3D12 device created next to Unity's D3D11 device, on the same GPU.
// See docs/D3D12Interop.md.
//
// KSP mods live in GameData, not in the player's Plugins folder, so Unity never calls UnityPluginLoad for this DLL and
// IUnityInterfaces isn't available. Instead C# passes the native pointer of any texture (ID3D11Resource on D3D11),
// and the D3D11 device is taken from it. Render-thread work will go through CommandBuffer.IssuePluginEvent, which
// only needs a function pointer from this DLL.

#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <cstdio>
#include <cstring>
#include <string>

using Microsoft::WRL::ComPtr;

#define KSPRT_EXPORT extern "C" __declspec(dllexport)

namespace
{
    ComPtr<ID3D11Device5> g_d3d11Device;
    ComPtr<ID3D12Device5> g_d3d12Device;
    std::string g_status = "not initialized";

    std::string Narrow(const wchar_t* text)
    {
        char buffer[256];
        size_t converted = 0;
        wcstombs_s(&converted, buffer, text, sizeof(buffer) - 1);
        return buffer;
    }

    std::string Hex(HRESULT hr)
    {
        char buffer[16];
        snprintf(buffer, sizeof(buffer), "0x%08X", static_cast<unsigned>(hr));
        return buffer;
    }

    const char* RaytracingTierName(D3D12_RAYTRACING_TIER tier)
    {
        switch (tier)
        {
        case D3D12_RAYTRACING_TIER_NOT_SUPPORTED: return "not supported";
        case D3D12_RAYTRACING_TIER_1_0: return "1.0";
        case D3D12_RAYTRACING_TIER_1_1: return "1.1";
        default: return "1.2+";
        }
    }

    // Highest shader model the device supports: ask for the highest one these headers know, the runtime answers with
    // what it supports (or fails if the runtime is older than the headers, then retry lower)
    std::string HighestShaderModel(ID3D12Device* device)
    {
        for (int sm = 0x69; sm >= 0x60; --sm)
        {
            D3D12_FEATURE_DATA_SHADER_MODEL data = { static_cast<D3D_SHADER_MODEL>(sm) };
            if (SUCCEEDED(device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &data, sizeof(data))))
            {
                char buffer[8];
                snprintf(buffer, sizeof(buffer), "%d.%d", (data.HighestShaderModel >> 4) & 0xF, data.HighestShaderModel & 0xF);
                return buffer;
            }
        }
        return "< 6.0";
    }

    bool Fail(const std::string& message)
    {
        g_status = "failed: " + message;
        g_d3d12Device.Reset();
        g_d3d11Device.Reset();
        return false;
    }
}

// Creates the D3D12 device on the GPU of Unity's D3D11 device. d3d11Resource: Texture.GetNativeTexturePtr() of any
// texture. Returns true when ray tracing with inline RayQuery (tier 1.1) is available.
KSPRT_EXPORT bool KSPRT_Initialize(void* d3d11Resource)
{
    if (g_d3d12Device)
        return true;

    auto* resource = static_cast<ID3D11Resource*>(d3d11Resource);
    if (!resource)
        return Fail("no D3D11 resource (is the game running on D3D11?)");

    ComPtr<ID3D11Device> device;
    resource->GetDevice(&device);
    if (!device)
        return Fail("ID3D11Resource::GetDevice returned nothing");

    // ID3D11Device5 / ID3D11DeviceContext4 are needed for shared fences
    if (FAILED(device.As(&g_d3d11Device)))
        return Fail("ID3D11Device5 not available (shared fences need Windows 10 1703+)");

    ComPtr<IDXGIDevice> dxgiDevice;
    ComPtr<IDXGIAdapter> dxgiAdapter;
    DXGI_ADAPTER_DESC adapterDesc = {};
    if (FAILED(device.As(&dxgiDevice)) || FAILED(dxgiDevice->GetAdapter(&dxgiAdapter)) || FAILED(dxgiAdapter->GetDesc(&adapterDesc)))
        return Fail("could not find the D3D11 device's adapter");

    ComPtr<IDXGIFactory4> factory;
    HRESULT hr = CreateDXGIFactory2(0, IID_PPV_ARGS(&factory));
    if (FAILED(hr))
        return Fail("CreateDXGIFactory2 " + Hex(hr));

    ComPtr<IDXGIAdapter1> adapter;
    hr = factory->EnumAdapterByLuid(adapterDesc.AdapterLuid, IID_PPV_ARGS(&adapter));
    if (FAILED(hr))
        return Fail("EnumAdapterByLuid " + Hex(hr));

    hr = D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_1, IID_PPV_ARGS(&g_d3d12Device));
    if (FAILED(hr))
        return Fail("D3D12CreateDevice " + Hex(hr));

    D3D12_FEATURE_DATA_D3D12_OPTIONS5 options5 = {};
    g_d3d12Device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &options5, sizeof(options5));

    g_status = "D3D12 device created on " + Narrow(adapterDesc.Description) +
               " (" + std::to_string(adapterDesc.DedicatedVideoMemory / (1024 * 1024)) + " MB)" +
               ", ray tracing tier " + RaytracingTierName(options5.RaytracingTier) +
               ", shader model " + HighestShaderModel(g_d3d12Device.Get());

    if (options5.RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
        return Fail(g_status + " (inline ray tracing needs tier 1.1)");

    return true;
}

// Copies the status text (null terminated) into buffer, returns its full length
KSPRT_EXPORT int KSPRT_GetStatus(char* buffer, int size)
{
    if (buffer && size > 0)
        strncpy_s(buffer, static_cast<size_t>(size), g_status.c_str(), _TRUNCATE);
    return static_cast<int>(g_status.size());
}

KSPRT_EXPORT void KSPRT_Shutdown()
{
    g_d3d12Device.Reset();
    g_d3d11Device.Reset();
    g_status = "shut down";
}
