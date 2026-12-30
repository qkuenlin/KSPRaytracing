// The upscalers' common part, see Upscaling.h. Windows SDK D3D12 headers here, never mixed with DirectX-Headers' in the
// same translation unit.

#include "Upscaling.h"
#include "InputsView.h"
#include "UncoveredMotion.h"
#include "Upscaler.h"

#include "../Bridge/Bridge.h"

#include <windows.h>
#include <d3d12.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <mutex>

#define KSPRT_EXPORT extern "C" __declspec(dllexport)

using Microsoft::WRL::ComPtr;

namespace
{
    using namespace Upscaling;

    std::function<void(const std::string&)> g_log;

    const char* const SlotNames[SlotCount] = { "upscale color", "upscale depth", "upscale motion vectors", "upscale output", "upscale glow", "upscale glow depth",
                                               "upscale before transparent", "upscale after transparent", "upscale distortion",
                                               "upscale water reflections" };

    // Unity's textures (ID3D11Texture2D, AddRef'd), handed over by KSPRT_SetUpscaleTextures, adopted at the next event
    struct TextureRequest
    {
        ID3D11Texture2D* textures[SlotCount] = {};
        bool pending = false;

        void Clear()
        {
            for (ID3D11Texture2D* texture : textures)
                if (texture) texture->Release();
            *this = TextureRequest();
        }
    };

    std::mutex g_mutex;
    TextureRequest g_request;
    Frame g_frame;
    std::atomic<bool> g_clear { false };
    std::atomic<float> g_gpuMs { 0.0f };
    std::mutex g_versionMutex;
    std::string g_version;     // the active context's
    std::string g_versions;    // every version the upscaler offers on this device
    std::string g_errors[TypeCount]; // why an upscaler can't run (empty: it can, or wasn't tried), until the next device
    // Ray reconstruction (KSPRT_SetRayReconstruction): the ray traced views it's for as a mask (0: off)
    std::atomic<uint32_t> g_rayReconstructedViews { 0 };
    GuideSource g_guideSource;
    RayReconstructionPasses g_rayReconstruction;
    std::atomic<int> g_inputsViewMode { 0 }; // KSPRT_SetUpscaleInputsView
    InputsView g_inputsView;
    UncoveredMotion g_uncoveredMotion;
    std::string g_rayReconstructionErrors[TypeCount]; // g_versionMutex: why it can't, once loaded
    std::atomic<bool> g_rayReconstructed { false };   // the last upscale
    std::atomic<uint32_t> g_dispatches { 0 };
    std::atomic<int> g_lastResult { -1 };

    // Loaded on a thread of their own (DLSS takes a second or two: a freeze otherwise), at the C# side's demand (Prepare),
    // and then kept until the device goes: switching between them costs only their contexts
    enum class State : int { None, Loading, Ready, Failed };
    std::unique_ptr<Upscaler> g_upscalers[TypeCount]; // the loading thread's own while Loading, else the render thread's
    std::atomic<State> g_states[TypeCount];
    std::atomic<int> g_prepare { 0 };    // the Type to load at the next Prepare
    std::thread* g_loader = nullptr;    // on the heap, never destroyed with the process (a running thread would end it)

    Upscaler* g_upscaler = nullptr; // the current one, of g_upscalers
    Type g_type = Type::None;

    struct Texture
    {
        KSPD3D12_SharedTexture* shared = nullptr;
        ComPtr<ID3D12Resource> own; // the upscale's copy (or the UAV it writes, for the output)
        uint32_t width = 0, height = 0, format = 0;
    };

    Texture g_textures[SlotCount];
    Texture& Get(Slot slot) { return g_textures[static_cast<int>(slot)]; }
    bool IsOutput(int slot) { return slot == static_cast<int>(Slot::Output); }
    uint32_t g_deviceGeneration = 0;

    ComPtr<ID3D12CommandAllocator> g_allocators[3];
    ComPtr<ID3D12GraphicsCommandList> g_list;
    uint64_t g_allocatorFence[3] = {};
    uint32_t g_frameIndex = 0;
    ComPtr<ID3D12QueryHeap> g_timers;
    ComPtr<ID3D12Resource> g_timerReadback;
    bool g_timerPending[3] = {};

    std::unique_ptr<Upscaler> Create(Type type)
    {
        switch (type)
        {
        case Type::Fsr: return CreateFsrUpscaler();
        case Type::Dlss: return CreateDlssUpscaler();
        case Type::Xess: return CreateXessUpscaler();
        default: return nullptr;
        }
    }

    void SetError(Type type, const std::string& error)
    {
        std::lock_guard<std::mutex> lock(g_versionMutex);
        g_errors[static_cast<int>(type)] = error;
    }

    void JoinLoader()
    {
        if (!g_loader) return;
        g_loader->join();
        delete g_loader;
        g_loader = nullptr;
    }

    // The frame's upscaler, the previous one's context released
    void SelectUpscaler(Type type)
    {
        if (type == g_type) return;
        if (g_upscaler) g_upscaler->Release();
        g_upscaler = g_upscalers[static_cast<int>(type)].get();
        g_type = type;
        g_gpuMs.store(0.0f);
        g_lastResult.store(-1);
        std::lock_guard<std::mutex> lock(g_versionMutex);
        g_version.clear();
        g_versions.clear();
    }

    void ReleaseTexture(Texture& texture)
    {
        if (texture.shared) KSPD3D12_ReleaseSharedTexture(texture.shared);
        texture = Texture();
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
            Upscaling::Log(std::string(name) + ": CreateCommittedResource failed");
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

    bool EnsureContext(const Frame& frame)
    {
        const Texture& color = Get(Slot::Color);
        const Texture& output = Get(Slot::Output);
        const Size size = { color.width, color.height, output.width, output.height };
        bool created = false;
        if (!g_upscaler->EnsureContext(reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice()), size, frame, created)) return false;
        if (!created) return true;
        {
            std::lock_guard<std::mutex> lock(g_versionMutex);
            g_version = g_upscaler->Version();
            g_versions = g_upscaler->Offered();
        }
        Upscaling::Log(std::string(g_upscaler->Name()) + ": context " + std::to_string(size.renderW) + "x" + std::to_string(size.renderH) +
                       " -> " + std::to_string(size.displayW) + "x" + std::to_string(size.displayH));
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

namespace Upscaling
{
    void SetLog(std::function<void(const std::string&)> log) { g_log = std::move(log); }

    void Log(const std::string& text)
    {
        if (g_log) g_log(text);
    }

    void WaitIdle()
    {
        KSPD3D12_D3D12ToD3D11();
        // The queue's work so far done: the bridge's fence reached the value just signaled
        while (KSPD3D12_GetCompletedFenceValue() < KSPD3D12_GetFenceValue() && !KSPD3D12_IsDeviceLost())
            Sleep(0);
    }

    // Everything on the device but the upscaler's SDK
    static void ReleaseResources()
    {
        if (g_list) WaitIdle();
        if (g_upscaler) g_upscaler->Release();
        for (Texture& texture : g_textures) ReleaseTexture(texture);
        g_list.Reset();
        for (auto& allocator : g_allocators) allocator.Reset();
        for (auto& fence : g_allocatorFence) fence = 0;
        for (auto& pending : g_timerPending) pending = false;
        g_timers.Reset();
        g_timerReadback.Reset();
        g_rayReconstruction.Release();
        g_inputsView.Release();
        g_uncoveredMotion.Release();
        g_rayReconstructed.store(false);
    }

    void SetGuideSource(GuideSource source) { g_guideSource = std::move(source); }

    bool RayReconstructs(int view)
    {
        return view >= 0 && view < 32 && (g_rayReconstructedViews.load() >> view & 1u) != 0;
    }

    void Release()
    {
        JoinLoader();
        ReleaseResources();
        for (int i = 0; i < TypeCount; i++)
        {
            if (g_upscalers[i]) g_upscalers[i]->Unload();
            g_states[i].store(State::None);
        }
    }

    // A new D3D12 device since the last event (the master switch off and on): everything made on the old one is gone
    static void CheckDevice()
    {
        const uint32_t generation = KSPD3D12_GetDeviceGeneration();
        if (generation == g_deviceGeneration) return;
        JoinLoader();
        for (int i = 0; i < TypeCount; i++)
        {
            if (g_upscalers[i]) g_upscalers[i]->DeviceLost(); // its context destroyed with its device
            g_states[i].store(State::None);
        }
        for (Texture& texture : g_textures) texture = Texture();
        g_list.Reset();
        for (auto& allocator : g_allocators) allocator.Reset();
        g_timers.Reset();
        g_timerReadback.Reset();
        g_rayReconstruction.Release();
        g_inputsView.Release();
        g_uncoveredMotion.Release();
        g_deviceGeneration = generation;
        std::lock_guard<std::mutex> lock(g_versionMutex);
        for (std::string& error : g_errors) error.clear();
        for (std::string& error : g_rayReconstructionErrors) error.clear();
    }

    void Prepare()
    {
        if (KSPD3D12_IsDeviceLost() || !KSPD3D12_GetDevice()) return;
        CheckDevice();
        const int type = g_prepare.load();
        if (type <= 0 || type >= TypeCount || g_states[type].load() != State::None) return;
        for (const auto& state : g_states)
            if (state.load() == State::Loading) return; // one at a time, asked for again
        JoinLoader(); // done already
        if (!g_upscalers[type]) g_upscalers[type] = Create(static_cast<Type>(type));
        g_states[type].store(State::Loading);
        ComPtr<ID3D12Device> device(reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice()));
        g_loader = new std::thread([type, device]
        {
            Upscaler& upscaler = *g_upscalers[type];
            const bool loaded = upscaler.Load(device.Get());
            if (!loaded) SetError(static_cast<Type>(type), upscaler.Error());
            else
            {
                std::lock_guard<std::mutex> lock(g_versionMutex);
                g_rayReconstructionErrors[type] = upscaler.RayReconstructionError();
            }
            g_states[type].store(loaded ? State::Ready : State::Failed);
        });
    }

    void Render()
    {
        if (KSPD3D12_IsDeviceLost() || !KSPD3D12_GetDevice()) return;
        CheckDevice();

        if (g_clear.exchange(false))
        {
            ReleaseResources();
            return;
        }

        TextureRequest request;
        Frame frame;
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
            if (g_upscaler && g_upscaler->HasContext()) WaitIdle();
            for (int i = 0; i < SlotCount; i++)
                Adopt(g_textures[i], request.textures[i], IsOutput(i), SlotNames[i]);
            request.Clear();
        }
        if (g_states[static_cast<int>(frame.type)].load() != State::Ready) return; // not loaded, or not yet (Prepare)
        SelectUpscaler(frame.type);
        if (!g_upscaler) return;
        for (Slot slot : { Slot::Color, Slot::Depth, Slot::Motion, Slot::Output })
            if (!Get(slot).own) return;
        if (!EnsureCommandList()) return;
        if (!EnsureContext(frame))
        {
            SetError(frame.type, g_upscaler->Error()); // the C# side turns the upscaling off
            return;
        }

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

        // The optional ones only in the frames that have them
        auto isRead = [&](int slot)
        {
            if (IsOutput(slot) || !g_textures[slot].own) return false;
            switch (static_cast<Slot>(slot))
            {
            case Slot::Glow: case Slot::GlowDepth: return frame.glowFalloff > 0.0f;
            case Slot::BeforeLayers: case Slot::AfterLayers: return frame.rayReconstruction && frame.layers;
            case Slot::Distortion: return frame.rayReconstruction && frame.distortion;
            case Slot::WaterReflections: return frame.rayReconstruction && frame.waterReflections;
            default: return true;
            }
        };
        for (int i = 0; i < SlotCount; i++)
            if (isRead(i)) KSPD3D12_CopyToShared(g_textures[i].shared);
        KSPD3D12_D3D11ToD3D12();

        g_allocators[index]->Reset();
        g_list->Reset(g_allocators[index].Get(), nullptr);
        if (g_timers) g_list->EndQuery(g_timers.Get(), D3D12_QUERY_TYPE_TIMESTAMP, index * 2);

        // Shared (COMMON, promoted to COPY_SOURCE) -> the upscale's own
        Resources resources;
        for (int i = 0; i < SlotCount; i++)
        {
            Texture& texture = g_textures[i];
            resources.textures[i] = texture.own.Get();
            if (!isRead(i)) continue;
            Barrier(texture.own.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST);
            g_list->CopyResource(texture.own.Get(), KSPD3D12_GetResource(texture.shared));
            Barrier(texture.own.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        }

        // Ray reconstruction in the upscaler's place, with this frame's guides (none in the map view, ...: just upscaled)
        auto* device = reinterpret_cast<ID3D12Device*>(KSPD3D12_GetDevice());
        const Size size = { Get(Slot::Color).width, Get(Slot::Color).height, Get(Slot::Output).width, Get(Slot::Output).height };
        bool rayReconstruct = false;
        GuideView mainGuides, ivaGuides;
        if (frame.rayReconstruction && g_guideSource)
        {
            auto usable = [&](int view, GuideView& guides)
            {
                return view >= 0 && g_guideSource(view, guides) && guides.width == size.renderW && guides.height == size.renderH;
            };
            if (usable(frame.mainView, mainGuides))
                rayReconstruct = g_rayReconstruction.Prepare(device, g_list.Get(), index, size, frame, mainGuides,
                                                             usable(frame.ivaView, ivaGuides) ? &ivaGuides : nullptr, resources);
        }

        if (!rayReconstruct && g_upscaler->WantsUncoveredMotion())
            g_uncoveredMotion.Prepare(device, g_list.Get(), index, size, frame, resources);
        else
            g_uncoveredMotion.Skip();

        const int result = g_upscaler->Dispatch(g_list.Get(), resources, frame);
        if (rayReconstruct)
        {
            const Texture& distortion = Get(Slot::Distortion);
            const bool distorted = frame.distortion && distortion.own && distortion.width == size.renderW && distortion.height == size.renderH;
            g_rayReconstruction.Resolve(device, g_list.Get(), index, size, frame, distorted ? distortion.own.Get() : nullptr, Get(Slot::Output).own.Get());
        }
        const Texture& glow = Get(Slot::Glow);
        const Texture& glowDepth = Get(Slot::GlowDepth);
        if (rayReconstruct && frame.glowFalloff > 0.0f && glow.own && glowDepth.own && glow.width == size.renderW && glow.height == size.renderH)
            g_rayReconstruction.Glow(device, g_list.Get(), index, size, frame, mainGuides, glow.own.Get(), glowDepth.own.Get(),
                                     Get(Slot::Depth).own.Get(), Get(Slot::Output).own.Get());
        if (const int view = g_inputsViewMode.load())
            g_inputsView.Draw(device, g_list.Get(), index, size, frame, view, resources, Get(Slot::Output).own.Get());
        g_rayReconstructed.store(rayReconstruct && result == 0);
        g_lastResult.store(result);
        g_dispatches.fetch_add(1);
        // A failure repeated leaves the screen without an image: given up on, as when it can't load
        static int failures = 0;
        failures = result != 0 ? failures + 1 : 0;
        if (failures == 1) Log(std::string(g_upscaler->Name()) + ": upscale failed (" + std::to_string(result) + ")");
        if (failures == 5 && rayReconstruct)
        {
            // Only that given up on: the C# side goes back to the upscaler and the denoisers
            std::lock_guard<std::mutex> lock(g_versionMutex);
            g_rayReconstructionErrors[static_cast<int>(frame.type)] = "it fails (" + std::to_string(result) + ")";
            failures = 0;
        }
        else if (failures == 5) SetError(frame.type, "the upscale fails (" + std::to_string(result) + ")");

        // The output -> the shared one (COMMON, promoted to COPY_DEST)
        Texture& output = Get(Slot::Output);
        Barrier(output.own.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        g_list->CopyResource(KSPD3D12_GetResource(output.shared), output.own.Get());
        Barrier(output.own.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);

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
        KSPD3D12_CopyFromShared(output.shared);
    }
}

// Unity's textures for the upscale (GetNativeTexturePtr), one per Upscaler.h's Slot (null: none): color (render
// resolution, ARGBHalf or ARGB32), depth (RFloat), motion vectors (RGHalf, UV space), output (display resolution, the
// color's format), glow (render resolution, ARGB32) and its depth (RFloat). Adopted at the next upscale event; none at all (count 0, or all null) releases everything.
KSPRT_EXPORT void KSPRT_SetUpscaleTextures(void* const* textures, int count)
{
    bool any = false;
    for (int i = 0; i < count && i < SlotCount; i++) any = any || textures[i];

    std::lock_guard<std::mutex> lock(g_mutex);
    g_request.Clear();
    if (!any)
    {
        g_clear.store(true);
        return;
    }
    for (int i = 0; i < count && i < SlotCount; i++)
    {
        g_request.textures[i] = static_cast<ID3D11Texture2D*>(textures[i]);
        if (g_request.textures[i]) g_request.textures[i]->AddRef();
    }
    g_request.pending = true;
}

// This frame's parameters: the upscaler and its scaling (Upscaler.h's Type and Scaling), its model (0: its
// choice), the projection's jitter (pixels), the motion vectors' scale to pixel motion, the camera's near / far planes and vertical field of view (radians), the frame time (ms), the
// sharpening (0: off, to 1), reset (the history dropped: a cut, a floating origin shift), the upscaler's debug view
KSPRT_EXPORT void KSPRT_SetUpscaleFrame(int type, int scaling, int model, float jitterX, float jitterY, float motionScaleX, float motionScaleY,
                                        float cameraNear, float cameraFar, float fovY, float frameTimeMs, float sharpness, int reset, int debugView)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    g_frame.type = type > 0 && type < TypeCount ? static_cast<Type>(type) : Type::None;
    g_frame.scaling = static_cast<Scaling>(scaling);
    g_frame.model = model;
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

// Ray reconstruction (DLSS RR) in the upscaler's place, from the ray traced views of the main camera and the IVA camera (-1:
// none), whose denoisers are off and rays one per pixel meanwhile (Plugin.cpp). enabled 0: off; model: its own number, 0:
// its choice
KSPRT_EXPORT void KSPRT_SetRayReconstruction(int enabled, int model, int mainView, int ivaView)
{
    auto bit = [](int view) { return view >= 0 && view < 32 ? 1u << view : 0u; };
    g_rayReconstructedViews.store(enabled && mainView >= 0 ? bit(mainView) | bit(ivaView) : 0u);
    std::lock_guard<std::mutex> lock(g_mutex);
    g_frame.rayReconstruction = enabled != 0;
    g_frame.rayReconstructionModel = model;
    g_frame.mainView = enabled ? mainView : -1;
    g_frame.ivaView = enabled ? ivaView : -1;
}

// KSP's glow on the highlighted parts, over the ray reconstruction's output (HighlightGlow.hlsl): its falloff, the parts'
// colors in the glow texture; 0: none this frame
KSPRT_EXPORT void KSPRT_SetHighlightGlow(float falloff)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    g_frame.glowFalloff = falloff;
}

// What a ray reconstruction has of the transparent objects this frame: layers, the image before and after them
// (Slot::BeforeLayers, AfterLayers), + 2 with the water's reflections (Slot::WaterReflections); distortion, heat haze left out of the image, for its output (Slot::Distortion). raw: it
// runs before the main camera's image effects, the color and the output are HDR
KSPRT_EXPORT void KSPRT_SetUpscaleLayers(int layers, int distortion, int raw)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    g_frame.layers = (layers & 1) != 0;
    g_frame.waterReflections = (layers & 2) != 0;
    g_frame.distortion = distortion != 0;
    g_frame.raw = raw != 0;
}

// The upscale's inputs on the screen in place of its output (InputsView.h; the C# side's Upscaling.InputView), 0: off
KSPRT_EXPORT void KSPRT_SetUpscaleInputsView(int view)
{
    g_inputsViewMode.store(view);
}

// Why an upscaler (Upscaler.h's Type, loaded) can't ray reconstruct, empty when it can: into buffer, its length
KSPRT_EXPORT int KSPRT_GetRayReconstructionError(int type, char* buffer, int size)
{
    std::string text;
    if (type > 0 && type < TypeCount)
    {
        std::lock_guard<std::mutex> lock(g_versionMutex);
        text = g_rayReconstructionErrors[type];
    }
    if (!buffer || size <= 0) return static_cast<int>(text.size());
    const int length = std::min(static_cast<int>(text.size()), size - 1);
    memcpy(buffer, text.data(), static_cast<size_t>(length));
    buffer[length] = '\0';
    return length;
}

// Whether the last upscale was a ray reconstruction
KSPRT_EXPORT int KSPRT_GetRayReconstructed()
{
    return g_rayReconstructed.load() ? 1 : 0;
}

// The last upscale's GPU time (ms), 0 before the first
KSPRT_EXPORT float KSPRT_GetUpscaleGpuMs()
{
    return g_gpuMs.load();
}

// The active upscaler's version name, the versions offered, the upscales dispatched so far and the last one's result
// (0: OK, -1 before the first): "version|offered|dispatches|result" into buffer, its length
KSPRT_EXPORT int KSPRT_GetUpscaleInfo(char* buffer, int size)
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

// Why an upscaler (Upscaler.h's Type) can't run here, empty when it can or wasn't tried yet: into buffer, its length
KSPRT_EXPORT int KSPRT_GetUpscaleError(int type, char* buffer, int size)
{
    std::string text;
    if (type > 0 && type < TypeCount)
    {
        std::lock_guard<std::mutex> lock(g_versionMutex);
        text = g_errors[type];
    }
    if (!buffer || size <= 0) return static_cast<int>(text.size());
    const int length = std::min(static_cast<int>(text.size()), size - 1);
    memcpy(buffer, text.data(), static_cast<size_t>(length));
    buffer[length] = '\0';
    return length;
}

// The upscaler (Upscaler.h's Type) to load at the next RenderEvent_PrepareUpscaler
KSPRT_EXPORT void KSPRT_PrepareUpscaler(int type)
{
    g_prepare.store(type);
}

// The render size an upscaler (ready) wants for a scaling (Upscaler.h's) and a display size; 0: it has none of its own
KSPRT_EXPORT int KSPRT_GetUpscaleRenderSize(int type, int scaling, int displayW, int displayH, int* renderW, int* renderH)
{
    if (type <= 0 || type >= TypeCount || displayW <= 0 || displayH <= 0 || g_states[type].load() != State::Ready) return 0;
    uint32_t width = 0, height = 0;
    if (!g_upscalers[type]->RenderSize(static_cast<Scaling>(scaling), static_cast<uint32_t>(displayW), static_cast<uint32_t>(displayH), width, height))
        return 0;
    *renderW = static_cast<int>(width);
    *renderH = static_cast<int>(height);
    return 1;
}

// 0: not loaded, 1: loading, 2: ready, 3: can't run here (KSPRT_GetUpscaleError)
KSPRT_EXPORT int KSPRT_GetUpscalerState(int type)
{
    return type > 0 && type < TypeCount ? static_cast<int>(g_states[type].load()) : 0;
}
