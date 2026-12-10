// AMD FSR upscaling, see Fsr.h. Windows SDK D3D12 headers here (the FidelityFX DX12 header includes <d3d12.h>), never
// mixed with DirectX-Headers' in the same translation unit.

#include "Fsr.h"

#include "../Bridge/Bridge.h"

#include <windows.h>
#include <d3d12.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <atomic>
#include <mutex>
#include <vector>

#include "../../external/FidelityFX/api/include/ffx_api.h"
#include "../../external/FidelityFX/api/include/dx12/ffx_api_dx12.h"
#include "../../external/FidelityFX/upscalers/include/ffx_upscale.h"

#define KSPRT_EXPORT extern "C" __declspec(dllexport)

using Microsoft::WRL::ComPtr;

namespace
{
    std::function<void(const std::string&)> g_log;
    void Log(const std::string& text)
    {
        if (g_log) g_log("FSR: " + text);
    }

    // Unity's textures (ID3D11Texture2D, AddRef'd), handed over by KSPRT_SetFsrTextures, adopted at the next event
    struct TextureRequest
    {
        ID3D11Texture2D* color = nullptr;  // render resolution, ARGBHalf or ARGB32
        ID3D11Texture2D* depth = nullptr;  // render resolution, RFloat (Unity's depth, reversed)
        ID3D11Texture2D* motion = nullptr; // render resolution, RGHalf (Unity's motion vectors, UV space)
        ID3D11Texture2D* output = nullptr; // display resolution, ARGBHalf or ARGB32
        bool pending = false;
    };

    // One frame's parameters (KSPRT_SetFsrFrame)
    struct FrameParams
    {
        float jitterX = 0.0f, jitterY = 0.0f;            // pixels
        float motionScaleX = 0.0f, motionScaleY = 0.0f;  // UV motion -> FSR's pixel motion (current to previous)
        float cameraNear = 0.1f, cameraFar = 1000.0f;
        float fovY = 1.0f;                               // radians
        float frameTimeMs = 16.0f;
        float sharpness = 0.0f;                          // 0: no RCAS
        bool reset = false;
        int debugView = 0;
    };

    std::mutex g_mutex;
    TextureRequest g_request;
    FrameParams g_frame;
    std::atomic<bool> g_clear { false };
    std::atomic<float> g_gpuMs { 0.0f };
    std::mutex g_versionMutex;
    std::string g_version;     // the active context's provider ("FSR 4.x.x", ...)
    std::string g_versions;    // every upscaler version the SDK offers on this device
    std::atomic<uint32_t> g_dispatches { 0 };
    std::atomic<int> g_lastResult { -1 };

    // The loaded SDK
    HMODULE g_loader = nullptr;
    HMODULE g_upscalerDll = nullptr;
    PfnFfxCreateContext g_createContext = nullptr;
    PfnFfxDestroyContext g_destroyContext = nullptr;
    PfnFfxDispatch g_dispatch = nullptr;
    PfnFfxQuery g_query = nullptr;
    bool g_loadFailed = false;

    struct Texture
    {
        KSPD3D12_SharedTexture* shared = nullptr;
        ComPtr<ID3D12Resource> own; // FSR's copy (or the UAV it writes, for the output)
        uint32_t width = 0, height = 0, format = 0;
    };

    Texture g_color, g_depth, g_motion, g_output;
    ffxContext g_context = nullptr;
    uint32_t g_contextRenderW = 0, g_contextRenderH = 0, g_contextDisplayW = 0, g_contextDisplayH = 0;
    bool g_contextDebug = false;
    uint32_t g_deviceGeneration = 0;

    ComPtr<ID3D12CommandAllocator> g_allocators[3];
    ComPtr<ID3D12GraphicsCommandList> g_list;
    uint64_t g_allocatorFence[3] = {};
    uint32_t g_frameIndex = 0;
    ComPtr<ID3D12QueryHeap> g_timers;
    ComPtr<ID3D12Resource> g_timerReadback;
    bool g_timerPending[3] = {};

    std::wstring PluginDirectory()
    {
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCWSTR>(&PluginDirectory), &self);
        wchar_t path[MAX_PATH] = {};
        GetModuleFileNameW(self, path, MAX_PATH);
        std::wstring directory(path);
        return directory.substr(0, directory.find_last_of(L"\\/") + 1);
    }

    std::string Narrow(const std::wstring& text)
    {
        const int size = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
        std::string result(size > 0 ? size : 0, '\0');
        if (size > 0) WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), result.data(), size, nullptr, nullptr);
        return result;
    }

    // The loader finds the upscaler DLL by name: loaded first from PluginData, the loader's lookup gets that one
    bool LoadSdk()
    {
        if (g_createContext) return true;
        if (g_loadFailed) return false;
        const std::wstring directory = PluginDirectory();
        g_upscalerDll = LoadLibraryW((directory + L"amd_fidelityfx_upscaler_dx12.dll").c_str());
        g_loader = LoadLibraryW((directory + L"amd_fidelityfx_loader_dx12.dll").c_str());
        if (!g_upscalerDll || !g_loader)
        {
            Log("amd_fidelityfx_loader_dx12.dll / amd_fidelityfx_upscaler_dx12.dll not found in " + Narrow(directory) +
                " (error " + std::to_string(GetLastError()) + ")");
            g_loadFailed = true;
            return false;
        }
        g_createContext = reinterpret_cast<PfnFfxCreateContext>(GetProcAddress(g_loader, "ffxCreateContext"));
        g_destroyContext = reinterpret_cast<PfnFfxDestroyContext>(GetProcAddress(g_loader, "ffxDestroyContext"));
        g_dispatch = reinterpret_cast<PfnFfxDispatch>(GetProcAddress(g_loader, "ffxDispatch"));
        g_query = reinterpret_cast<PfnFfxQuery>(GetProcAddress(g_loader, "ffxQuery"));
        if (!g_createContext || !g_destroyContext || !g_dispatch || !g_query)
        {
            Log("the loader has no ffxCreateContext / ffxDispatch");
            g_createContext = nullptr;
            g_loadFailed = true;
            return false;
        }
        Log("FidelityFX SDK loaded from " + Narrow(directory));
        return true;
    }

    void DestroyContext()
    {
        if (g_context)
        {
            g_destroyContext(&g_context, nullptr);
            g_context = nullptr;
        }
        g_contextRenderW = g_contextRenderH = g_contextDisplayW = g_contextDisplayH = 0;
    }

    void WaitIdle()
    {
        const uint64_t fence = KSPD3D12_D3D12ToD3D11();
        (void)fence;
        // The queue's work so far done: the bridge's fence reached the value just signaled
        while (KSPD3D12_GetCompletedFenceValue() < KSPD3D12_GetFenceValue() && !KSPD3D12_IsDeviceLost())
            Sleep(0);
    }

    void ReleaseTexture(Texture& texture)
    {
        if (texture.shared) KSPD3D12_ReleaseSharedTexture(texture.shared);
        texture = Texture();
    }

    void ReleaseTextures()
    {
        ReleaseTexture(g_color);
        ReleaseTexture(g_depth);
        ReleaseTexture(g_motion);
        ReleaseTexture(g_output);
    }

    bool Adopt(Texture& texture, ID3D11Texture2D* unityTexture, bool uav, const char* name)
    {
        ReleaseTexture(texture);
        if (!unityTexture) return false;
        texture.shared = KSPD3D12_CreateSharedTexture(unityTexture, false, name);
        if (!texture.shared) return false;
        KSPD3D12_GetTextureInfo(texture.shared, &texture.width, &texture.height, &texture.format);

        D3D12_HEAP_PROPERTIES heap = {};
        heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC desc = {};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = texture.width;
        desc.Height = texture.height;
        desc.DepthOrArraySize = 1;
        desc.MipLevels = 1;
        desc.Format = static_cast<DXGI_FORMAT>(texture.format);
        desc.SampleDesc.Count = 1;
        desc.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
        auto* device = reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice());
        const D3D12_RESOURCE_STATES initial = uav ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        HRESULT hr = device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, initial, nullptr, IID_PPV_ARGS(&texture.own));
        if (FAILED(hr))
        {
            Log(std::string(name) + ": CreateCommittedResource failed");
            ReleaseTexture(texture);
            return false;
        }
        return true;
    }

    bool EnsureCommandList()
    {
        auto* device = reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice());
        if (g_list) return true;
        for (auto& allocator : g_allocators)
            if (FAILED(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator))))
                return false;
        if (FAILED(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, g_allocators[0].Get(), nullptr, IID_PPV_ARGS(&g_list))))
            return false;
        g_list->Close();

        D3D12_QUERY_HEAP_DESC timerDesc = {};
        timerDesc.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
        timerDesc.Count = 6;
        device->CreateQueryHeap(&timerDesc, IID_PPV_ARGS(&g_timers));
        D3D12_HEAP_PROPERTIES heap = {};
        heap.Type = D3D12_HEAP_TYPE_READBACK;
        D3D12_RESOURCE_DESC desc = {};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = 6 * sizeof(uint64_t);
        desc.Height = desc.DepthOrArraySize = desc.MipLevels = 1;
        desc.SampleDesc.Count = 1;
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&g_timerReadback));
        return true;
    }

    void FfxMessage(uint32_t type, const wchar_t* message)
    {
        Log(std::string(type == FFX_API_MESSAGE_TYPE_ERROR ? "error: " : "warning: ") + Narrow(message ? message : L""));
    }

    bool EnsureContext(bool debug)
    {
        if (g_context && g_contextRenderW == g_color.width && g_contextRenderH == g_color.height &&
            g_contextDisplayW == g_output.width && g_contextDisplayH == g_output.height && g_contextDebug == debug)
            return true;
        if (g_context) WaitIdle();
        DestroyContext();

        ffxCreateBackendDX12Desc backend = {};
        backend.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
        backend.device = reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice());

        ffxCreateContextDescUpscaleVersion version = {};
        version.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
        version.header.pNext = &backend.header;
        version.version = FFX_UPSCALER_VERSION;

        ffxCreateContextDescUpscale desc = {};
        desc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        desc.header.pNext = &version.header;
        // Unity's depth is reversed (1 near, 0 far); the color is the camera's final image, display referred, gamma
        // space (KSP renders in gamma), clamped to 0..1 by the copy shader
        desc.flags = FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE |
                     (debug ? FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION : 0u);
        desc.maxRenderSize = { g_color.width, g_color.height };
        desc.maxUpscaleSize = { g_output.width, g_output.height };
        desc.fpMessage = &FfxMessage;

        const ffxReturnCode_t result = g_createContext(&g_context, &desc.header, nullptr);
        if (result != FFX_API_RETURN_OK)
        {
            Log("ffxCreateContext failed (" + std::to_string(result) + ")");
            g_context = nullptr;
            return false;
        }
        g_contextRenderW = g_color.width;
        g_contextRenderH = g_color.height;
        g_contextDisplayW = g_output.width;
        g_contextDisplayH = g_output.height;
        g_contextDebug = debug;

        // Which upscaler the SDK picked for this device (FSR 4 on RDNA 4, else FSR 3.1), and the ones it offers
        ffxQueryGetProviderVersion provider = {};
        provider.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        std::string providerName = g_query(&g_context, &provider.header) == FFX_API_RETURN_OK && provider.versionName
            ? provider.versionName : "unknown";
        uint64_t count = 0;
        ffxQueryDescGetVersions versions = {};
        versions.header.type = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
        versions.createDescType = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
        versions.device = backend.device;
        versions.outputCount = &count;
        std::string offered;
        if (g_query(nullptr, &versions.header) == FFX_API_RETURN_OK && count > 0)
        {
            std::vector<const char*> names(static_cast<size_t>(count), nullptr);
            std::vector<uint64_t> ids(static_cast<size_t>(count), 0);
            versions.versionNames = names.data();
            versions.versionIds = ids.data();
            if (g_query(nullptr, &versions.header) == FFX_API_RETURN_OK)
                for (uint64_t i = 0; i < count; i++)
                    offered += std::string(offered.empty() ? "" : ", ") + (names[i] ? names[i] : "?");
        }
        {
            std::lock_guard<std::mutex> lock(g_versionMutex);
            g_version = providerName;
            g_versions = offered;
        }
        Log("upscaler " + providerName + " (offered: " + (offered.empty() ? "?" : offered) + ")");
        Log("context " + std::to_string(g_color.width) + "x" + std::to_string(g_color.height) + " -> " +
            std::to_string(g_output.width) + "x" + std::to_string(g_output.height));
        return true;
    }

    void Barrier(ID3D12Resource* resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Transition.pResource = resource;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = before;
        barrier.Transition.StateAfter = after;
        g_list->ResourceBarrier(1, &barrier);
    }
}

namespace Fsr
{
    void SetLog(std::function<void(const std::string&)> log) { g_log = std::move(log); }

    void Release()
    {
        if (g_context || g_list)
            WaitIdle();
        DestroyContext();
        ReleaseTextures();
        g_list.Reset();
        for (auto& allocator : g_allocators) allocator.Reset();
        for (auto& fence : g_allocatorFence) fence = 0;
        for (auto& pending : g_timerPending) pending = false;
        g_timers.Reset();
        g_timerReadback.Reset();
    }

    void Render()
    {
        if (KSPD3D12_IsDeviceLost() || !KSPD3D12_GetDevice()) return;

        // A new D3D12 device (the master switch off and on): everything made on the old one is gone
        const uint32_t generation = KSPD3D12_GetDeviceGeneration();
        if (generation != g_deviceGeneration)
        {
            g_context = nullptr; // destroyed with its device
            g_contextRenderW = g_contextRenderH = g_contextDisplayW = g_contextDisplayH = 0;
            g_color = g_depth = g_motion = g_output = Texture();
            g_list.Reset();
            for (auto& allocator : g_allocators) allocator.Reset();
            g_timers.Reset();
            g_timerReadback.Reset();
            g_deviceGeneration = generation;
        }

        if (g_clear.exchange(false))
        {
            Release();
            return;
        }

        TextureRequest request;
        FrameParams frame;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            if (g_request.pending)
            {
                request = g_request;
                g_request = TextureRequest();
            }
            frame = g_frame;
            g_frame.reset = false;
        }
        if (request.pending)
        {
            if (g_context) WaitIdle();
            Adopt(g_color, request.color, false, "FSR color");
            Adopt(g_depth, request.depth, false, "FSR depth");
            Adopt(g_motion, request.motion, false, "FSR motion vectors");
            Adopt(g_output, request.output, true, "FSR output");
            for (ID3D11Texture2D* texture : { request.color, request.depth, request.motion, request.output })
                if (texture) texture->Release();
        }
        if (!g_color.own || !g_depth.own || !g_motion.own || !g_output.own) return;
        if (!LoadSdk() || !EnsureCommandList() || !EnsureContext(frame.debugView != 0)) return;

        // The frame's allocator, free once the GPU is past its last use
        const uint32_t index = g_frameIndex++ % 3;
        while (KSPD3D12_GetCompletedFenceValue() < g_allocatorFence[index] && !KSPD3D12_IsDeviceLost())
            Sleep(0);

        // Timings of this slot's previous frame
        if (g_timerPending[index] && g_timerReadback)
        {
            D3D12_RANGE range = { index * 2 * sizeof(uint64_t), (index * 2 + 2) * sizeof(uint64_t) };
            uint64_t* stamps = nullptr;
            if (SUCCEEDED(g_timerReadback->Map(0, &range, reinterpret_cast<void**>(&stamps))))
            {
                uint64_t frequency = 0;
                KSPD3D12_GetQueue()->GetTimestampFrequency(&frequency);
                const uint64_t begin = stamps[index * 2], end = stamps[index * 2 + 1];
                if (frequency && end > begin) g_gpuMs.store(static_cast<float>((end - begin) * 1000.0 / frequency));
                D3D12_RANGE none = { 0, 0 };
                g_timerReadback->Unmap(0, &none);
            }
            g_timerPending[index] = false;
        }

        KSPD3D12_CopyToShared(g_color.shared);
        KSPD3D12_CopyToShared(g_depth.shared);
        KSPD3D12_CopyToShared(g_motion.shared);
        KSPD3D12_D3D11ToD3D12();

        g_allocators[index]->Reset();
        g_list->Reset(g_allocators[index].Get(), nullptr);
        if (g_timers) g_list->EndQuery(g_timers.Get(), D3D12_QUERY_TYPE_TIMESTAMP, index * 2);

        // Shared (COMMON, promoted to COPY_SOURCE) -> FSR's own
        for (Texture* texture : { &g_color, &g_depth, &g_motion })
        {
            Barrier(texture->own.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST);
            g_list->CopyResource(texture->own.Get(), KSPD3D12_GetResource(texture->shared));
            Barrier(texture->own.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        }

        ffxDispatchDescUpscale dispatch = {};
        dispatch.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
        dispatch.commandList = g_list.Get();
        dispatch.color = ffxApiGetResourceDX12(g_color.own.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.depth = ffxApiGetResourceDX12(g_depth.own.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.motionVectors = ffxApiGetResourceDX12(g_motion.own.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        dispatch.output = ffxApiGetResourceDX12(g_output.own.Get(), FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
        dispatch.jitterOffset = { frame.jitterX, frame.jitterY };
        dispatch.motionVectorScale = { frame.motionScaleX, frame.motionScaleY };
        dispatch.renderSize = { g_color.width, g_color.height };
        dispatch.upscaleSize = { g_output.width, g_output.height };
        dispatch.enableSharpening = frame.sharpness > 0.0f;
        dispatch.sharpness = frame.sharpness;
        dispatch.frameTimeDelta = frame.frameTimeMs;
        dispatch.preExposure = 1.0f;
        dispatch.reset = frame.reset;
        dispatch.cameraNear = frame.cameraNear;
        dispatch.cameraFar = frame.cameraFar;
        dispatch.cameraFovAngleVertical = frame.fovY;
        dispatch.viewSpaceToMetersFactor = 1.0f;
        dispatch.flags = frame.debugView ? FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW : 0u;
        const ffxReturnCode_t result = g_dispatch(&g_context, &dispatch.header);
        g_lastResult.store(static_cast<int>(result));
        g_dispatches.fetch_add(1);
        if (result != FFX_API_RETURN_OK)
        {
            static int failures = 0;
            if (failures++ < 5) Log("ffxDispatch failed (" + std::to_string(result) + ")");
        }

        // FSR's output -> the shared one (COMMON, promoted to COPY_DEST)
        Barrier(g_output.own.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        g_list->CopyResource(KSPD3D12_GetResource(g_output.shared), g_output.own.Get());
        Barrier(g_output.own.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

        if (g_timers)
        {
            g_list->EndQuery(g_timers.Get(), D3D12_QUERY_TYPE_TIMESTAMP, index * 2 + 1);
            g_list->ResolveQueryData(g_timers.Get(), D3D12_QUERY_TYPE_TIMESTAMP, index * 2, 2, g_timerReadback.Get(), index * 2 * sizeof(uint64_t));
            g_timerPending[index] = true;
        }
        g_list->Close();
        ID3D12CommandList* lists[] = { g_list.Get() };
        KSPD3D12_GetQueue()->ExecuteCommandLists(1, lists);

        g_allocatorFence[index] = KSPD3D12_D3D12ToD3D11();
        KSPD3D12_CopyFromShared(g_output.shared);
    }
}

// Unity's textures for the upscale (GetNativeTexturePtr): color (render resolution, ARGBHalf or ARGB32), depth (RFloat),
// motion vectors (RGHalf, UV space), output (display resolution, the color's format). Adopted at the next upscale
// event; all null releases everything.
KSPRT_EXPORT void KSPRT_SetFsrTextures(void* color, void* depth, void* motion, void* output)
{
    if (!color && !depth && !motion && !output)
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        for (ID3D11Texture2D* texture : { g_request.color, g_request.depth, g_request.motion, g_request.output })
            if (texture) texture->Release();
        g_request = TextureRequest();
        g_clear.store(true);
        return;
    }
    std::lock_guard<std::mutex> lock(g_mutex);
    for (ID3D11Texture2D* texture : { g_request.color, g_request.depth, g_request.motion, g_request.output })
        if (texture) texture->Release();
    g_request.color = static_cast<ID3D11Texture2D*>(color);
    g_request.depth = static_cast<ID3D11Texture2D*>(depth);
    g_request.motion = static_cast<ID3D11Texture2D*>(motion);
    g_request.output = static_cast<ID3D11Texture2D*>(output);
    for (ID3D11Texture2D* texture : { g_request.color, g_request.depth, g_request.motion, g_request.output })
        if (texture) texture->AddRef();
    g_request.pending = true;
}

// This frame's parameters: the projection's jitter (pixels), the motion vectors' scale to FSR's pixel motion, the
// camera's near / far planes and vertical field of view (radians), the frame time (ms), the sharpening (0: off, to 1),
// reset (the history dropped: a cut, a floating origin shift), FSR's debug view
KSPRT_EXPORT void KSPRT_SetFsrFrame(float jitterX, float jitterY, float motionScaleX, float motionScaleY, float cameraNear,
                                    float cameraFar, float fovY, float frameTimeMs, float sharpness, int reset, int debugView)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    g_frame.jitterX = jitterX;
    g_frame.jitterY = jitterY;
    g_frame.motionScaleX = motionScaleX;
    g_frame.motionScaleY = motionScaleY;
    g_frame.cameraNear = cameraNear;
    g_frame.cameraFar = cameraFar;
    g_frame.fovY = fovY;
    g_frame.frameTimeMs = frameTimeMs;
    g_frame.sharpness = sharpness;
    g_frame.reset = g_frame.reset || reset != 0; // kept until an upscale used it
    g_frame.debugView = debugView;
}

// The last upscale's GPU time (ms), 0 before the first
KSPRT_EXPORT float KSPRT_GetFsrGpuMs()
{
    return g_gpuMs.load();
}

// The active upscaler's version name, the versions offered, the upscales dispatched so far and the last one's result
// (FFX_API_RETURN_OK: 0, -1 before the first): "version|offered|dispatches|result" into buffer, its length
KSPRT_EXPORT int KSPRT_GetFsrInfo(char* buffer, int size)
{
    std::string text;
    {
        std::lock_guard<std::mutex> lock(g_versionMutex);
        text = (g_version.empty() ? std::string("none yet") : g_version) + "|" + g_versions;
    }
    text += "|" + std::to_string(g_dispatches.load()) + "|" + std::to_string(g_lastResult.load());
    if (!buffer || size <= 0) return static_cast<int>(text.size());
    const int length = std::min(static_cast<int>(text.size()), size - 1);
    memcpy(buffer, text.data(), static_cast<size_t>(length));
    buffer[length] = '\0';
    return length;
}
