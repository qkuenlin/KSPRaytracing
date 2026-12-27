// KSP D3D12 bridge, see Bridge.h.
//
// KSP mods live in GameData, not in the player's Plugins folder, so Unity never calls UnityPluginLoad and
// IUnityInterfaces isn't available: the D3D11 device is taken from the native pointer of any texture C# passes.

#define KSPD3D12_BUILD

// Same D3D12 headers as NVRHI (Microsoft DirectX-Headers), before the Windows SDK's D3D11/DXGI headers
#include <directx/d3d12.h>
#include <directx/d3d12sdklayers.h>
#include <d3d11_4.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include "Bridge.h"

#include <atomic>
#include <cstdio>
#include <deque>
#include <mutex>
#include <string>

using Microsoft::WRL::ComPtr;

struct KSPD3D12_SharedTexture
{
    ComPtr<ID3D11Texture2D> unityTexture;
    ComPtr<ID3D11Texture2D> shared11;
    ComPtr<ID3D12Resource> shared12;
    uint32_t width = 0, height = 0;
    DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
};

namespace
{
    std::atomic<KSPD3D12_LogCallback> g_logCallback { nullptr };

    void Log(const std::string& text)
    {
        if (KSPD3D12_LogCallback callback = g_logCallback.load())
            callback(text.c_str());
    }

    ComPtr<ID3D11Device5> g_d3d11Device;
    ComPtr<ID3D11DeviceContext4> g_d3d11Context; // Unity's immediate context, render thread only
    ComPtr<ID3D12Device5> g_device;
    ComPtr<ID3D12CommandQueue> g_queue;

    // Shared fence, one increasing value for both directions
    ComPtr<ID3D12Fence> g_fence12;
    ComPtr<ID3D11Fence> g_fence11;
    // D3D11 only: orders the copies into shared textures after the work before them (KSPD3D12_CopyToShared)
    ComPtr<ID3D11Fence> g_copyFence;
    uint64_t g_copyFenceValue = 0;
    std::atomic<uint64_t> g_fenceValue { 0 };

    int g_clients = 0;
    uint32_t g_generation = 0;
    bool g_debugLayer = false;
    bool g_deviceLost = false;
    DWORD g_infoQueueCookie = 0;

    std::mutex g_statusMutex;
    std::string g_status = "not initialized";

    void SetStatus(const std::string& status)
    {
        std::lock_guard<std::mutex> lock(g_statusMutex);
        g_status = status;
    }

    // Released shared textures, destroyed once the fence passes their value
    std::deque<std::pair<uint64_t, KSPD3D12_SharedTexture*>> g_releasedTextures;

    void CollectReleasedTextures(bool all)
    {
        uint64_t completed = g_fence12 ? g_fence12->GetCompletedValue() : ~0ull;
        while (!g_releasedTextures.empty() && (all || g_releasedTextures.front().first <= completed))
        {
            delete g_releasedTextures.front().second;
            g_releasedTextures.pop_front();
        }
    }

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

    void CALLBACK OnDebugMessage(D3D12_MESSAGE_CATEGORY, D3D12_MESSAGE_SEVERITY severity, D3D12_MESSAGE_ID id, LPCSTR description, void*)
    {
        if (severity >= D3D12_MESSAGE_SEVERITY_INFO) return;
        static const char* names[] = { "corruption", "error", "warning" };
        Log(std::string("D3D12 ") + names[severity < 3 ? severity : 2] + " #" + std::to_string(id) + ": " + (description ? description : ""));
    }

    const char* BreadcrumbOpName(D3D12_AUTO_BREADCRUMB_OP op)
    {
        switch (op)
        {
        case D3D12_AUTO_BREADCRUMB_OP_SETMARKER: return "SetMarker";
        case D3D12_AUTO_BREADCRUMB_OP_BEGINEVENT: return "BeginEvent";
        case D3D12_AUTO_BREADCRUMB_OP_ENDEVENT: return "EndEvent";
        case D3D12_AUTO_BREADCRUMB_OP_DISPATCH: return "Dispatch";
        case D3D12_AUTO_BREADCRUMB_OP_COPYTEXTUREREGION: return "CopyTextureRegion";
        case D3D12_AUTO_BREADCRUMB_OP_COPYRESOURCE: return "CopyResource";
        case D3D12_AUTO_BREADCRUMB_OP_RESOURCEBARRIER: return "ResourceBarrier";
        case D3D12_AUTO_BREADCRUMB_OP_CLEARUNORDEREDACCESSVIEW: return "ClearUnorderedAccessView";
        case D3D12_AUTO_BREADCRUMB_OP_BUILDRAYTRACINGACCELERATIONSTRUCTURE: return "BuildRaytracingAccelerationStructure";
        case D3D12_AUTO_BREADCRUMB_OP_COPYBUFFERREGION: return "CopyBufferRegion";
        case D3D12_AUTO_BREADCRUMB_OP_COPYTILES: return "CopyTiles";
        case D3D12_AUTO_BREADCRUMB_OP_DRAWINSTANCED: return "DrawInstanced";
        case D3D12_AUTO_BREADCRUMB_OP_DRAWINDEXEDINSTANCED: return "DrawIndexedInstanced";
        case D3D12_AUTO_BREADCRUMB_OP_EXECUTEINDIRECT: return "ExecuteIndirect";
        case D3D12_AUTO_BREADCRUMB_OP_RESOLVESUBRESOURCE: return "ResolveSubresource";
        case D3D12_AUTO_BREADCRUMB_OP_CLEARRENDERTARGETVIEW: return "ClearRenderTargetView";
        case D3D12_AUTO_BREADCRUMB_OP_CLEARDEPTHSTENCILVIEW: return "ClearDepthStencilView";
        case D3D12_AUTO_BREADCRUMB_OP_RESOLVEQUERYDATA: return "ResolveQueryData";
        case D3D12_AUTO_BREADCRUMB_OP_COPYRAYTRACINGACCELERATIONSTRUCTURE: return "CopyRaytracingAccelerationStructure";
        case D3D12_AUTO_BREADCRUMB_OP_EMITRAYTRACINGACCELERATIONSTRUCTUREPOSTBUILDINFO: return "EmitRaytracingAccelerationStructurePostbuildInfo";
        case D3D12_AUTO_BREADCRUMB_OP_DISPATCHRAYS: return "DispatchRays";
        case D3D12_AUTO_BREADCRUMB_OP_BARRIER: return "Barrier";
        default: return "other";
        }
    }

    // Logs the removal reason, DRED breadcrumbs (last completed GPU operation per command list) and page fault info
    void ReportDeviceRemoved(HRESULT reason)
    {
        g_deviceLost = true;
        Log("D3D12 device removed, reason " + Hex(reason));
        SetStatus("D3D12 device removed, reason " + Hex(reason));

        ComPtr<ID3D12DeviceRemovedExtendedData> dred;
        if (!g_device || FAILED(g_device.As(&dred)))
            return;

        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT breadcrumbs = {};
        if (SUCCEEDED(dred->GetAutoBreadcrumbsOutput(&breadcrumbs)))
        {
            for (const D3D12_AUTO_BREADCRUMB_NODE* node = breadcrumbs.pHeadAutoBreadcrumbNode; node; node = node->pNext)
            {
                UINT completed = node->pLastBreadcrumbValue ? *node->pLastBreadcrumbValue : 0;
                if (completed >= node->BreadcrumbCount) continue; // finished command lists aren't interesting

                // Around the first operation that didn't complete (marked with >), with indices
                UINT first = completed > 12 ? completed - 12 : 0;
                UINT last = completed + 12 < node->BreadcrumbCount ? completed + 12 : node->BreadcrumbCount;
                std::string ops = first > 0 ? "... " : "";
                for (UINT i = first; i < last; i++)
                    ops += std::string(i > first ? ", " : "") + (i == completed ? ">" : "") + std::to_string(i) + ":" + BreadcrumbOpName(node->pCommandHistory[i]);
                if (last < node->BreadcrumbCount) ops += ", ...";

                Log(std::string("DRED: command list '") + (node->pCommandListDebugNameA ? node->pCommandListDebugNameA : "?") +
                    "' completed " + std::to_string(completed) + "/" + std::to_string(node->BreadcrumbCount) + " ops: " + ops);
            }
        }

        D3D12_DRED_PAGE_FAULT_OUTPUT pageFault = {};
        if (SUCCEEDED(dred->GetPageFaultAllocationOutput(&pageFault)) && pageFault.PageFaultVA)
        {
            char va[32];
            snprintf(va, sizeof(va), "0x%llX", static_cast<unsigned long long>(pageFault.PageFaultVA));

            auto describe = [](const D3D12_DRED_ALLOCATION_NODE* head)
            {
                std::string names;
                int count = 0;
                for (auto* node = head; node && count < 20; node = node->pNext, count++)
                    names += std::string(names.empty() ? "" : ", ") + (node->ObjectNameA ? node->ObjectNameA : "?") +
                             " (type " + std::to_string(static_cast<int>(node->AllocationType)) + ")";
                return names.empty() ? std::string("none") : names;
            };

            Log(std::string("DRED: page fault at ") + va + ", live allocations there: " + describe(pageFault.pHeadExistingAllocationNode) +
                "; recently freed there: " + describe(pageFault.pHeadRecentFreedAllocationNode));
        }
    }

    void Release()
    {
        // The queue may still run work using released textures: wait for everything
        if (g_queue && g_fence12 && !g_deviceLost)
        {
            uint64_t value = ++g_fenceValue;
            if (SUCCEEDED(g_queue->Signal(g_fence12.Get(), value)) && g_fence12->GetCompletedValue() < value)
            {
                HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
                if (event && SUCCEEDED(g_fence12->SetEventOnCompletion(value, event)))
                    WaitForSingleObject(event, 5000);
                if (event) CloseHandle(event);
            }
        }
        CollectReleasedTextures(true);

        g_fence11.Reset();
        g_copyFence.Reset();
        g_copyFenceValue = 0;
        g_fence12.Reset();
        g_queue.Reset();
        g_device.Reset();
        g_d3d11Context.Reset();
        g_d3d11Device.Reset();
        g_fenceValue = 0;
        g_deviceLost = false;
        g_clients = 0;
    }

    bool Fail(const std::string& message)
    {
        SetStatus("failed: " + message);
        Log("D3D12 bridge: " + message);
        Release();
        return false;
    }

    // Typed format of a Unity texture's format group, for the shared copy (CopyResource needs the same group)
    DXGI_FORMAT SharedFormat(DXGI_FORMAT unityFormat)
    {
        switch (unityFormat)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
            return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_R8_TYPELESS:
        case DXGI_FORMAT_R8_UNORM:
            return DXGI_FORMAT_R8_UNORM;
        case DXGI_FORMAT_R32G32B32A32_TYPELESS:
        case DXGI_FORMAT_R32G32B32A32_FLOAT:
            return DXGI_FORMAT_R32G32B32A32_FLOAT;
        case DXGI_FORMAT_R16G16B16A16_TYPELESS:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
            return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R32_TYPELESS:
        case DXGI_FORMAT_R32_FLOAT:
            return DXGI_FORMAT_R32_FLOAT;
        case DXGI_FORMAT_R16G16_TYPELESS:
        case DXGI_FORMAT_R16G16_FLOAT:
            return DXGI_FORMAT_R16G16_FLOAT;
        case DXGI_FORMAT_R11G11B10_FLOAT: // but not R32G32_FLOAT, which can't be shared
            return DXGI_FORMAT_R11G11B10_FLOAT;
        default:
            return DXGI_FORMAT_UNKNOWN;
        }
    }
}

KSPD3D12_API void KSPD3D12_SetLogCallback(KSPD3D12_LogCallback callback)
{
    g_logCallback.store(callback);
}

KSPD3D12_API void KSPD3D12_SetDebugLayer(bool enabled)
{
    g_debugLayer = enabled;
}

KSPD3D12_API bool KSPD3D12_Initialize(void* d3d11Resource)
{
    if (g_device)
    {
        g_clients++;
        return true;
    }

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

    ComPtr<ID3D11DeviceContext> context;
    device->GetImmediateContext(&context);
    if (FAILED(context.As(&g_d3d11Context)))
        return Fail("ID3D11DeviceContext4 not available");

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

    // DRED: breadcrumbs and page fault info for device removals (must be set before creating the device)
    ComPtr<ID3D12DeviceRemovedExtendedDataSettings> dredSettings;
    if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&dredSettings))))
    {
        dredSettings->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
        dredSettings->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    }

    if (g_debugLayer)
    {
        ComPtr<ID3D12Debug> debug;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debug))))
        {
            debug->EnableDebugLayer();
            Log("D3D12 debug layer enabled");
        }
        else
        {
            Log("D3D12 debug layer not available (Windows optional feature \"Graphics Tools\")");
        }
    }

    hr = D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&g_device));
    if (FAILED(hr))
        return Fail("D3D12CreateDevice " + Hex(hr));

    if (g_debugLayer)
    {
        ComPtr<ID3D12InfoQueue1> infoQueue;
        if (SUCCEEDED(g_device.As(&infoQueue)))
            infoQueue->RegisterMessageCallback(OnDebugMessage, D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &g_infoQueueCookie);
    }

    D3D12_COMMAND_QUEUE_DESC queueDesc = {};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    hr = g_device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&g_queue));
    if (FAILED(hr))
        return Fail("CreateCommandQueue " + Hex(hr));
    g_queue->SetName(L"KSP D3D12 bridge queue");

    // Shared fence
    hr = g_device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&g_fence12));
    if (FAILED(hr))
        return Fail("CreateFence " + Hex(hr));

    HANDLE fenceHandle = nullptr;
    hr = g_device->CreateSharedHandle(g_fence12.Get(), nullptr, GENERIC_ALL, nullptr, &fenceHandle);
    if (FAILED(hr))
        return Fail("CreateSharedHandle (fence) " + Hex(hr));

    if (FAILED(g_d3d11Device->CreateFence(0, D3D11_FENCE_FLAG_NONE, IID_PPV_ARGS(&g_copyFence))))
        g_copyFence.Reset(); // the copies then go without it
    hr = g_d3d11Device->OpenSharedFence(fenceHandle, IID_PPV_ARGS(&g_fence11));
    CloseHandle(fenceHandle);
    if (FAILED(hr))
        return Fail("OpenSharedFence " + Hex(hr));

    g_clients = 1;
    g_generation++;
    SetStatus("D3D12 device on " + Narrow(adapterDesc.Description) + " (" + std::to_string(adapterDesc.DedicatedVideoMemory / (1024 * 1024)) +
              " MB), shader model " + HighestShaderModel(g_device.Get()) + ", shared fence ready");
    return true;
}

KSPD3D12_API void KSPD3D12_Shutdown()
{
    if (g_clients <= 0) return;
    if (--g_clients > 0) return;

    Release();
    SetStatus("shut down");
    Log("D3D12 device released");
}

KSPD3D12_API uint32_t KSPD3D12_GetDeviceGeneration()
{
    return g_generation;
}

KSPD3D12_API int KSPD3D12_GetStatus(char* buffer, int size)
{
    std::lock_guard<std::mutex> lock(g_statusMutex);
    if (buffer && size > 0)
        strncpy_s(buffer, static_cast<size_t>(size), g_status.c_str(), _TRUNCATE);
    return static_cast<int>(g_status.size());
}

KSPD3D12_API ID3D11Device5* KSPD3D12_GetD3D11Device() { return g_d3d11Device.Get(); }
KSPD3D12_API ID3D11DeviceContext4* KSPD3D12_GetD3D11Context() { return g_d3d11Context.Get(); }
KSPD3D12_API ID3D12Device5* KSPD3D12_GetDevice() { return g_device.Get(); }
KSPD3D12_API ID3D12CommandQueue* KSPD3D12_GetQueue() { return g_queue.Get(); }

KSPD3D12_API bool KSPD3D12_IsDeviceLost()
{
    if (!g_device) return true;
    if (g_deviceLost) return true;

    HRESULT reason = g_device->GetDeviceRemovedReason();
    if (FAILED(reason))
    {
        ReportDeviceRemoved(reason);
        return true;
    }
    return false;
}

KSPD3D12_API uint64_t KSPD3D12_GetFenceValue()
{
    return g_fenceValue.load();
}

KSPD3D12_API uint64_t KSPD3D12_GetCompletedFenceValue()
{
    return g_fence12 ? g_fence12->GetCompletedValue() : 0;
}

KSPD3D12_API uint64_t KSPD3D12_D3D11ToD3D12()
{
    if (!g_device) return 0;
    uint64_t value = ++g_fenceValue;
    g_d3d11Context->Signal(g_fence11.Get(), value);
    g_d3d11Context->Flush(); // submit the work and the signal now, D3D12 waits for them


    g_queue->Wait(g_fence12.Get(), value);
    CollectReleasedTextures(false);
    return value;
}

KSPD3D12_API uint64_t KSPD3D12_D3D12ToD3D11()
{
    if (!g_device) return 0;
    uint64_t value = ++g_fenceValue;
    g_queue->Signal(g_fence12.Get(), value);
    g_d3d11Context->Wait(g_fence11.Get(), value);
    return value;
}

// Created on D3D11 and opened on D3D12: D3D11 refused to open a texture created by D3D12 (E_INVALIDARG), the
// D3D11 -> D3D12 direction is the well supported one.
KSPD3D12_API KSPD3D12_SharedTexture* KSPD3D12_CreateSharedTexture(ID3D11Texture2D* unityTexture, bool uav, const char* name)
{
    std::string label = name ? name : "shared texture";
    if (!g_device || !unityTexture) return nullptr;

    D3D11_TEXTURE2D_DESC desc11 = {};
    unityTexture->GetDesc(&desc11);

    DXGI_FORMAT format = SharedFormat(desc11.Format);
    if (format == DXGI_FORMAT_UNKNOWN || desc11.SampleDesc.Count != 1)
    {
        Log(label + ": unsupported Unity texture format " + std::to_string(desc11.Format) +
            ", " + std::to_string(desc11.SampleDesc.Count) + " samples");
        return nullptr;
    }

    D3D11_TEXTURE2D_DESC sharedDesc = {};
    sharedDesc.Width = desc11.Width;
    sharedDesc.Height = desc11.Height;
    sharedDesc.MipLevels = 1;
    sharedDesc.ArraySize = 1;
    sharedDesc.Format = format;
    sharedDesc.SampleDesc.Count = 1;
    sharedDesc.Usage = D3D11_USAGE_DEFAULT;
    sharedDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | (uav ? D3D11_BIND_UNORDERED_ACCESS : 0);
    sharedDesc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;

    ComPtr<ID3D11Texture2D> shared11;
    HRESULT hr = g_d3d11Device->CreateTexture2D(&sharedDesc, nullptr, &shared11);
    if (FAILED(hr))
    {
        Log(label + ": CreateTexture2D (shared) " + Hex(hr));
        return nullptr;
    }

    ComPtr<IDXGIResource1> dxgiResource;
    HANDLE handle = nullptr;
    hr = shared11.As(&dxgiResource);
    if (SUCCEEDED(hr))
        hr = dxgiResource->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle);
    if (FAILED(hr))
    {
        Log(label + ": IDXGIResource1::CreateSharedHandle " + Hex(hr));
        return nullptr;
    }

    ComPtr<ID3D12Resource> shared12;
    hr = g_device->OpenSharedHandle(handle, IID_PPV_ARGS(&shared12));
    CloseHandle(handle);
    if (FAILED(hr))
    {
        Log(label + ": ID3D12Device::OpenSharedHandle " + Hex(hr));
        return nullptr;
    }

    std::wstring wideName(label.begin(), label.end());
    shared12->SetName(wideName.c_str());

    auto* texture = new KSPD3D12_SharedTexture();
    texture->unityTexture = unityTexture;
    texture->shared11 = shared11;
    texture->shared12 = shared12;
    texture->width = desc11.Width;
    texture->height = desc11.Height;
    texture->format = format;
    return texture;
}

KSPD3D12_API void KSPD3D12_ReleaseSharedTexture(KSPD3D12_SharedTexture* texture)
{
    if (!texture) return;
    if (!g_device)
    {
        delete texture;
        return;
    }
    g_releasedTextures.emplace_back(g_fenceValue.load() + 2, texture);
}

KSPD3D12_API ID3D12Resource* KSPD3D12_GetResource(KSPD3D12_SharedTexture* texture)
{
    return texture ? texture->shared12.Get() : nullptr;
}

KSPD3D12_API void KSPD3D12_GetTextureInfo(KSPD3D12_SharedTexture* texture, uint32_t* width, uint32_t* height, uint32_t* dxgiFormat)
{
    if (width) *width = texture ? texture->width : 0;
    if (height) *height = texture ? texture->height : 0;
    if (dxgiFormat) *dxgiFormat = texture ? static_cast<uint32_t>(texture->format) : 0;
}

KSPD3D12_API void KSPD3D12_CopyToShared(KSPD3D12_SharedTexture* texture)
{
    if (!texture || !g_d3d11Context) return;

    // The copy read Unity's texture before the draw that had just written it landed now and then (IVA camera: the
    // previous frame's ray origins, shadows a frame off; the driver doesn't order the copy after it on its own). The
    // context signals and waits on a fence of its own first: the copy starts once the work before it is complete.
    if (g_copyFence)
    {
        const uint64_t value = ++g_copyFenceValue;
        g_d3d11Context->Signal(g_copyFence.Get(), value);
        g_d3d11Context->Wait(g_copyFence.Get(), value);
    }
    g_d3d11Context->CopyResource(texture->shared11.Get(), texture->unityTexture.Get());
}

KSPD3D12_API void KSPD3D12_CopyFromShared(KSPD3D12_SharedTexture* texture)
{
    if (texture && g_d3d11Context)
        g_d3d11Context->CopyResource(texture->unityTexture.Get(), texture->shared11.Get());
}
