// KSPRaytracingNative: D3D12 device created next to Unity's D3D11 device, on the same GPU, with NVRHI on top.
// See docs/D3D12Interop.md.
//
// KSP mods live in GameData, not in the player's Plugins folder, so Unity never calls UnityPluginLoad for this DLL and
// IUnityInterfaces isn't available. Instead C# passes the native pointer of any texture (ID3D11Resource on D3D11),
// and the D3D11 device is taken from it. Render-thread work goes through CommandBuffer.IssuePluginEvent, which only
// needs a function pointer from this DLL (KSPRT_GetRenderEventFunc).
//
// Interop between the two devices: textures created on D3D11 (MISC_SHARED_NTHANDLE) and opened on D3D12, copied
// to/from Unity's textures with CopyResource on Unity's context, and a shared fence signaled and waited on by both
// sides to order the work.

// Same D3D12 headers as NVRHI (Microsoft DirectX-Headers), before the Windows SDK's D3D11/DXGI headers
#include <directx/d3d12.h>
#include <directx/d3dx12.h>
#include <directx/d3d12sdklayers.h>
#include <d3d11_4.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <nvrhi/nvrhi.h>
#include <nvrhi/d3d12.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>

// Compiled by dxc at build time
#include "TestPattern.h" // g_TestPatternCS
#include "ShadowStub.h"  // g_ShadowStubCS

using Microsoft::WRL::ComPtr;

#define KSPRT_EXPORT extern "C" __declspec(dllexport)

namespace
{
    // ----------------------------------------------------------------------------------------------------------------
    // Log, drained by C# (KSPRT_PopLog) into KSP.log

    std::mutex g_logMutex;
    std::deque<std::string> g_log;

    void Log(const std::string& text)
    {
        std::lock_guard<std::mutex> lock(g_logMutex);
        if (g_log.size() < 1000) g_log.push_back(text);
    }

    struct MessageCallback : public nvrhi::IMessageCallback
    {
        void message(nvrhi::MessageSeverity severity, const char* messageText) override
        {
            static const char* names[] = { "info", "warning", "error", "fatal" };
            Log(std::string("NVRHI ") + names[static_cast<int>(severity) & 3] + ": " + messageText);
        }
    } g_messageCallback;

    // ----------------------------------------------------------------------------------------------------------------
    // Devices

    ComPtr<ID3D11Device5> g_d3d11Device;
    ComPtr<ID3D11DeviceContext4> g_d3d11Context; // Unity's immediate context, only used on the render thread
    ComPtr<ID3D12Device5> g_d3d12Device;
    ComPtr<ID3D12CommandQueue> g_queue;
    nvrhi::DeviceHandle g_device;
    nvrhi::CommandListHandle g_commandList;

    // Shared fence, one increasing value for both directions: D3D11 signals after copying inputs, D3D12 waits before
    // using them; D3D12 signals after its work, D3D11 waits before copying the results
    ComPtr<ID3D12Fence> g_fence12;
    ComPtr<ID3D11Fence> g_fence11;
    uint64_t g_fenceValue = 0;

    std::string g_status = "not initialized";

    // Diagnostics: D3D12 debug layer (needs the Windows "Graphics Tools" optional feature) with its messages in the
    // log, and DRED breadcrumbs / page fault info logged when the device is removed
    bool g_debugLayer = false;
    bool g_deviceLost = false;
    DWORD g_infoQueueCookie = 0;

    // ----------------------------------------------------------------------------------------------------------------
    // M1 test pattern: D3D12 compute writes a shared texture, D3D11 copies it into a Unity texture

    // A texture shared between both devices, mirroring one of Unity's textures (same size and format group, so
    // D3D11 CopyResource works between them)
    struct SharedTexture
    {
        ComPtr<ID3D11Texture2D> unityTexture; // Unity's RenderTexture
        ComPtr<ID3D11Texture2D> shared11;
        ComPtr<ID3D12Resource> shared12;
        nvrhi::TextureHandle texture;
        UINT width = 0, height = 0;

        explicit operator bool() const { return texture != nullptr; }
    };

    struct TestPatternTarget
    {
        SharedTexture target;
        nvrhi::BindingSetHandle bindings;
    } g_testTarget;

    nvrhi::ShaderHandle g_testShader;
    nvrhi::BindingLayoutHandle g_testLayout;
    nvrhi::ComputePipelineHandle g_testPipeline;

    std::atomic<ID3D11Texture2D*> g_pendingTestTarget { nullptr };
    std::atomic<bool> g_clearTestTarget { false };
    std::atomic<float> g_time { 0.0f };

    struct TestPatternConstants
    {
        float time;
        uint32_t width;
        uint32_t height;
        uint32_t padding;
    };

    // ----------------------------------------------------------------------------------------------------------------
    // M2 shadow pipeline: per camera view, Unity's ray origins (ARGBFloat) in, shadow mask (R8) out

    struct ShadowConstants
    {
        float lightDir[3];
        float maxDistance;
        uint32_t width;
        uint32_t height;
        uint32_t padding[2];
    };

    struct ShadowView
    {
        SharedTexture input, mask;
        nvrhi::BindingSetHandle bindings;
    };

    // Textures and parameters set from C# (main thread), picked up on the render thread
    struct ShadowViewRequest
    {
        ID3D11Texture2D* input = nullptr; // referenced until adopted
        ID3D11Texture2D* mask = nullptr;
        bool pending = false;
        float lightDir[3] = { 0, 1, 0 };
        float maxDistance = 10000.0f;
    };

    constexpr int MaxShadowViews = 8;
    ShadowView g_shadowViews[MaxShadowViews];
    ShadowViewRequest g_shadowRequests[MaxShadowViews];
    std::mutex g_shadowMutex;

    nvrhi::ShaderHandle g_shadowShader;
    nvrhi::BindingLayoutHandle g_shadowLayout;
    nvrhi::ComputePipelineHandle g_shadowPipeline;

    enum RenderEvent
    {
        RenderEvent_TestPattern = 1,
        RenderEvent_Shadows = 2, // IssuePluginEventAndData, data = shadow view index
    };

    // ----------------------------------------------------------------------------------------------------------------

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
        default: return "other";
        }
    }

    // Logs the removal reason, DRED breadcrumbs (last completed GPU operation per command list) and page fault info
    void ReportDeviceRemoved(HRESULT reason)
    {
        g_deviceLost = true;
        Log("D3D12 device removed, reason " + Hex(reason) + ", ray tracing stopped");

        ComPtr<ID3D12DeviceRemovedExtendedData> dred;
        if (!g_d3d12Device || FAILED(g_d3d12Device.As(&dred)))
            return;

        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT breadcrumbs = {};
        if (SUCCEEDED(dred->GetAutoBreadcrumbsOutput(&breadcrumbs)))
        {
            for (const D3D12_AUTO_BREADCRUMB_NODE* node = breadcrumbs.pHeadAutoBreadcrumbNode; node; node = node->pNext)
            {
                UINT completed = node->pLastBreadcrumbValue ? *node->pLastBreadcrumbValue : 0;
                if (completed >= node->BreadcrumbCount) continue; // finished command lists aren't interesting

                std::string ops;
                for (UINT i = 0; i < node->BreadcrumbCount && i < 32; i++)
                    ops += std::string(i ? ", " : "") + (i == completed ? ">" : "") + BreadcrumbOpName(node->pCommandHistory[i]);

                Log(std::string("DRED: command list '") + (node->pCommandListDebugNameA ? node->pCommandListDebugNameA : "?") +
                    "' completed " + std::to_string(completed) + "/" + std::to_string(node->BreadcrumbCount) + " ops: " + ops);
            }
        }

        D3D12_DRED_PAGE_FAULT_OUTPUT pageFault = {};
        if (SUCCEEDED(dred->GetPageFaultAllocationOutput(&pageFault)) && pageFault.PageFaultVA)
        {
            char va[32];
            snprintf(va, sizeof(va), "0x%llX", static_cast<unsigned long long>(pageFault.PageFaultVA));
            std::string names;
            for (auto* node = pageFault.pHeadExistingAllocationNode; node; node = node->pNext)
                names += std::string(names.empty() ? "" : ", ") + (node->ObjectNameA ? node->ObjectNameA : "?");
            Log(std::string("DRED: page fault at ") + va + ", allocations nearby: " + (names.empty() ? "none" : names));
        }
    }

    // Returns true (and reports once) when our D3D12 device is gone
    bool CheckDeviceLost()
    {
        if (g_deviceLost) return true;

        HRESULT reason = g_d3d12Device->GetDeviceRemovedReason();
        if (FAILED(reason))
        {
            ReportDeviceRemoved(reason);
            return true;
        }
        return false;
    }

    void ReleaseTestTarget()
    {
        g_testTarget = TestPatternTarget();
    }

    void ReleaseShadowViews()
    {
        std::lock_guard<std::mutex> lock(g_shadowMutex);
        for (int i = 0; i < MaxShadowViews; i++)
        {
            g_shadowViews[i] = ShadowView();
            if (g_shadowRequests[i].input) g_shadowRequests[i].input->Release();
            if (g_shadowRequests[i].mask) g_shadowRequests[i].mask->Release();
            g_shadowRequests[i] = ShadowViewRequest();
        }
    }

    void ReleaseAll()
    {
        if (g_device)
            g_device->waitForIdle();

        ReleaseTestTarget();
        ReleaseShadowViews();
        g_shadowPipeline = nullptr;
        g_shadowLayout = nullptr;
        g_shadowShader = nullptr;
        g_testPipeline = nullptr;
        g_testLayout = nullptr;
        g_testShader = nullptr;
        g_commandList = nullptr;
        g_device = nullptr;
        g_fence11.Reset();
        g_fence12.Reset();
        g_queue.Reset();
        g_d3d12Device.Reset();
        g_d3d11Context.Reset();
        g_d3d11Device.Reset();
        g_fenceValue = 0;
        g_deviceLost = false;
    }

    bool Fail(const std::string& message)
    {
        g_status = "failed: " + message;
        ReleaseAll();
        return false;
    }

    bool CreateTestPatternPipeline()
    {
        g_testShader = g_device->createShader(
            nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName("TestPattern"),
            g_TestPatternCS, sizeof(g_TestPatternCS));

        g_testLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(TestPatternConstants))));

        g_testPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_testShader)
            .addBindingLayout(g_testLayout));

        return g_testShader && g_testLayout && g_testPipeline;
    }

    bool CreateShadowPipeline()
    {
        g_shadowShader = g_device->createShader(
            nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName("ShadowStub"),
            g_ShadowStubCS, sizeof(g_ShadowStubCS));

        g_shadowLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(ShadowConstants))));

        g_shadowPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_shadowShader)
            .addBindingLayout(g_shadowLayout));

        return g_shadowShader && g_shadowLayout && g_shadowPipeline;
    }

    // Typed format of a Unity texture's format group, for the shared copy (CopyResource needs the same group)
    bool SharedFormat(DXGI_FORMAT unityFormat, DXGI_FORMAT& format, nvrhi::Format& nvrhiFormat)
    {
        switch (unityFormat)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS:
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
            format = DXGI_FORMAT_R8G8B8A8_UNORM; nvrhiFormat = nvrhi::Format::RGBA8_UNORM; return true;
        case DXGI_FORMAT_R8_TYPELESS:
        case DXGI_FORMAT_R8_UNORM:
            format = DXGI_FORMAT_R8_UNORM; nvrhiFormat = nvrhi::Format::R8_UNORM; return true;
        case DXGI_FORMAT_R32G32B32A32_TYPELESS:
        case DXGI_FORMAT_R32G32B32A32_FLOAT:
            format = DXGI_FORMAT_R32G32B32A32_FLOAT; nvrhiFormat = nvrhi::Format::RGBA32_FLOAT; return true;
        default:
            return false;
        }
    }

    // Creates a texture shared by both devices mirroring Unity's texture (render thread).
    // Created on D3D11 and opened on D3D12: D3D11 refused to open a texture created by D3D12 (E_INVALIDARG), the
    // D3D11 -> D3D12 direction is the well supported one.
    // On D3D12 it's a simultaneous access resource (from MISC_SHARED): always in the COMMON layout, implicitly promoted
    // for each use and back to COMMON after every ExecuteCommandLists, so D3D11 can use it between our command lists.
    // NVRHI tracks it as COMMON and its automatic barriers must be off while it's used: they would transition it to
    // another layout, which is invalid (the command list then fails to close and the device is removed).
    bool CreateSharedTexture(ID3D11Texture2D* unityTexture, bool uav, const std::string& name, SharedTexture& result)
    {
        result = SharedTexture();

        D3D11_TEXTURE2D_DESC desc11 = {};
        unityTexture->GetDesc(&desc11);

        DXGI_FORMAT format;
        nvrhi::Format nvrhiFormat;
        if (!SharedFormat(desc11.Format, format, nvrhiFormat) || desc11.SampleDesc.Count != 1)
        {
            Log(name + ": unsupported Unity texture format " + std::to_string(desc11.Format) +
                ", " + std::to_string(desc11.SampleDesc.Count) + " samples");
            return false;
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
            Log(name + ": CreateTexture2D (shared) " + Hex(hr));
            return false;
        }

        ComPtr<IDXGIResource1> dxgiResource;
        HANDLE handle = nullptr;
        hr = shared11.As(&dxgiResource);
        if (SUCCEEDED(hr))
            hr = dxgiResource->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle);
        if (FAILED(hr))
        {
            Log(name + ": IDXGIResource1::CreateSharedHandle " + Hex(hr));
            return false;
        }

        ComPtr<ID3D12Resource> shared12;
        hr = g_d3d12Device->OpenSharedHandle(handle, IID_PPV_ARGS(&shared12));
        CloseHandle(handle);
        if (FAILED(hr))
        {
            Log(name + ": ID3D12Device::OpenSharedHandle " + Hex(hr));
            return false;
        }

        nvrhi::TextureHandle texture = g_device->createHandleForNativeTexture(nvrhi::ObjectTypes::D3D12_Resource, nvrhi::Object(shared12.Get()),
            nvrhi::TextureDesc()
                .setWidth(desc11.Width)
                .setHeight(desc11.Height)
                .setFormat(nvrhiFormat)
                .setIsUAV(uav)
                .setInitialState(nvrhi::ResourceStates::Common)
                .setKeepInitialState(true)
                .setDebugName(name));
        if (!texture)
        {
            Log(name + ": NVRHI texture creation failed");
            return false;
        }

        result.unityTexture = unityTexture;
        result.shared11 = shared11;
        result.shared12 = shared12;
        result.texture = texture;
        result.width = desc11.Width;
        result.height = desc11.Height;
        return true;
    }

    bool AdoptTestTarget(ID3D11Texture2D* unityTexture)
    {
        ReleaseTestTarget();

        SharedTexture target;
        if (!CreateSharedTexture(unityTexture, true, "TestPattern", target))
            return false;

        nvrhi::BindingSetHandle bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
            .addItem(nvrhi::BindingSetItem::Texture_UAV(0, target.texture))
            .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(TestPatternConstants))),
            g_testLayout);
        if (!bindings)
        {
            Log("test pattern: NVRHI binding set creation failed");
            return false;
        }

        g_testTarget.target = target;
        g_testTarget.bindings = bindings;

        Log("test pattern: shared " + std::to_string(target.width) + "x" + std::to_string(target.height) + " texture created");
        return true;
    }

    // Render thread: D3D12 writes the test pattern, D3D11 waits for it and copies it into Unity's texture
    void RenderTestPattern()
    {
        if (CheckDeviceLost())
            return;

        if (g_clearTestTarget.exchange(false))
        {
            g_device->waitForIdle();
            ReleaseTestTarget();
        }

        if (ID3D11Texture2D* pending = g_pendingTestTarget.exchange(nullptr))
        {
            AdoptTestTarget(pending);
            pending->Release(); // reference taken in KSPRT_SetTestPatternTarget
        }

        const SharedTexture& target = g_testTarget.target;
        if (!target)
            return;

        TestPatternConstants constants = { g_time.load(), target.width, target.height, 0 };

        g_commandList->open();
        g_commandList->setEnableAutomaticBarriers(false); // shared texture, see CreateSharedTexture
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_testPipeline).addBindingSet(g_testTarget.bindings));
        g_commandList->setPushConstants(&constants, sizeof(constants));
        g_commandList->dispatch((target.width + 7) / 8, (target.height + 7) / 8);
        g_commandList->setEnableAutomaticBarriers(true);
        g_commandList->close();
        g_device->executeCommandList(g_commandList);

        g_queue->Signal(g_fence12.Get(), ++g_fenceValue);
        g_d3d11Context->Wait(g_fence11.Get(), g_fenceValue);
        g_d3d11Context->CopyResource(target.unityTexture.Get(), target.shared11.Get());

        if (CheckDeviceLost())
            return;

        g_device->runGarbageCollection();
    }

    // Render thread: picks up new textures and the parameters for a shadow view, returns false when it has no textures
    bool UpdateShadowView(int index, ShadowConstants& constants)
    {
        ID3D11Texture2D* input = nullptr;
        ID3D11Texture2D* mask = nullptr;
        bool pending;
        {
            std::lock_guard<std::mutex> lock(g_shadowMutex);
            ShadowViewRequest& request = g_shadowRequests[index];
            pending = request.pending;
            if (pending)
            {
                input = request.input;
                mask = request.mask;
                request.input = request.mask = nullptr;
                request.pending = false;
            }
            memcpy(constants.lightDir, request.lightDir, sizeof(constants.lightDir));
            constants.maxDistance = request.maxDistance;
        }

        ShadowView& view = g_shadowViews[index];

        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared textures may still be in use
            view = ShadowView();

            std::string name = "shadow view " + std::to_string(index);
            if (input && mask &&
                CreateSharedTexture(input, false, name + " input", view.input) &&
                CreateSharedTexture(mask, true, name + " mask", view.mask))
            {
                if (view.input.width == view.mask.width && view.input.height == view.mask.height)
                {
                    view.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                        .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                        .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.mask.texture))
                        .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(ShadowConstants))),
                        g_shadowLayout);
                }
                else
                {
                    Log(name + ": input and mask sizes differ");
                }

                if (view.bindings)
                    Log(name + ": shared " + std::to_string(view.mask.width) + "x" + std::to_string(view.mask.height) + " input and mask created");
                else
                    view = ShadowView();
            }
            else
            {
                view = ShadowView();
            }

            if (input) input->Release(); // references taken in KSPRT_SetShadowView
            if (mask) mask->Release();
        }

        if (!view.bindings)
            return false;

        constants.width = view.mask.width;
        constants.height = view.mask.height;
        return true;
    }

    // Render thread, after Unity rendered the ray origins: D3D11 copies them to the shared input, D3D12 computes the
    // mask, D3D11 copies it back into Unity's mask texture. The shared fence orders both directions on the GPU.
    void RenderShadows(int index)
    {
        if (CheckDeviceLost() || index < 0 || index >= MaxShadowViews)
            return;

        ShadowConstants constants = {};
        if (!UpdateShadowView(index, constants))
            return;

        const ShadowView& view = g_shadowViews[index];

        g_d3d11Context->CopyResource(view.input.shared11.Get(), view.input.unityTexture.Get());
        g_d3d11Context->Signal(g_fence11.Get(), ++g_fenceValue);
        g_d3d11Context->Flush(); // submit the copy and the signal now, D3D12 waits for them
        g_queue->Wait(g_fence12.Get(), g_fenceValue);

        g_commandList->open();
        g_commandList->setEnableAutomaticBarriers(false); // shared textures, see CreateSharedTexture
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_shadowPipeline).addBindingSet(view.bindings));
        g_commandList->setPushConstants(&constants, sizeof(constants));
        g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);
        g_commandList->setEnableAutomaticBarriers(true);
        g_commandList->close();
        g_device->executeCommandList(g_commandList);

        g_queue->Signal(g_fence12.Get(), ++g_fenceValue);
        g_d3d11Context->Wait(g_fence11.Get(), g_fenceValue);
        g_d3d11Context->CopyResource(view.mask.unityTexture.Get(), view.mask.shared11.Get());

        if (CheckDeviceLost())
            return;

        g_device->runGarbageCollection();
    }

    void __stdcall OnRenderEvent(int eventId)
    {
        if (!g_device) return;

        switch (eventId)
        {
        case RenderEvent_TestPattern: RenderTestPattern(); break;
        default: break;
        }
    }

    void __stdcall OnRenderEventAndData(int eventId, void* data)
    {
        if (!g_device) return;

        switch (eventId)
        {
        case RenderEvent_Shadows: RenderShadows(static_cast<int>(reinterpret_cast<intptr_t>(data))); break;
        default: break;
        }
    }
}

// Creates the D3D12 device on the GPU of Unity's D3D11 device, and NVRHI on top of it. d3d11Resource:
// Texture.GetNativeTexturePtr() of any texture. Returns true when ray tracing with inline RayQuery (tier 1.1) is available.
KSPRT_EXPORT bool KSPRT_Initialize(void* d3d11Resource)
{
    if (g_device)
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

    hr = D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_1, IID_PPV_ARGS(&g_d3d12Device));
    if (FAILED(hr))
        return Fail("D3D12CreateDevice " + Hex(hr));

    if (g_debugLayer)
    {
        ComPtr<ID3D12InfoQueue1> infoQueue;
        if (SUCCEEDED(g_d3d12Device.As(&infoQueue)))
            infoQueue->RegisterMessageCallback(OnDebugMessage, D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &g_infoQueueCookie);
    }

    D3D12_FEATURE_DATA_D3D12_OPTIONS5 options5 = {};
    g_d3d12Device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &options5, sizeof(options5));

    std::string deviceInfo = Narrow(adapterDesc.Description) +
                             " (" + std::to_string(adapterDesc.DedicatedVideoMemory / (1024 * 1024)) + " MB)" +
                             ", ray tracing tier " + RaytracingTierName(options5.RaytracingTier) +
                             ", shader model " + HighestShaderModel(g_d3d12Device.Get());

    if (options5.RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
        return Fail(deviceInfo + " (inline ray tracing needs tier 1.1)");

    D3D12_COMMAND_QUEUE_DESC queueDesc = {};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    hr = g_d3d12Device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&g_queue));
    if (FAILED(hr))
        return Fail("CreateCommandQueue " + Hex(hr));
    g_queue->SetName(L"KSPRaytracing queue");

    nvrhi::d3d12::DeviceDesc nvrhiDesc;
    nvrhiDesc.errorCB = &g_messageCallback;
    nvrhiDesc.pDevice = g_d3d12Device.Get();
    nvrhiDesc.pGraphicsCommandQueue = g_queue.Get();
    g_device = nvrhi::d3d12::createDevice(nvrhiDesc);
    if (!g_device)
        return Fail("nvrhi::d3d12::createDevice failed");

    g_commandList = g_device->createCommandList();

    // Shared fence
    hr = g_d3d12Device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&g_fence12));
    if (FAILED(hr))
        return Fail("CreateFence " + Hex(hr));

    HANDLE fenceHandle = nullptr;
    hr = g_d3d12Device->CreateSharedHandle(g_fence12.Get(), nullptr, GENERIC_ALL, nullptr, &fenceHandle);
    if (FAILED(hr))
        return Fail("CreateSharedHandle (fence) " + Hex(hr));

    hr = g_d3d11Device->OpenSharedFence(fenceHandle, IID_PPV_ARGS(&g_fence11));
    CloseHandle(fenceHandle);
    if (FAILED(hr))
        return Fail("OpenSharedFence " + Hex(hr));

    if (!CreateTestPatternPipeline())
        return Fail("test pattern pipeline creation failed");

    if (!CreateShadowPipeline())
        return Fail("shadow pipeline creation failed");

    g_status = "D3D12 + NVRHI device created on " + deviceInfo + ", shared fence ready";
    return true;
}

// Copies the status text (null terminated) into buffer, returns its full length
KSPRT_EXPORT int KSPRT_GetStatus(char* buffer, int size)
{
    if (buffer && size > 0)
        strncpy_s(buffer, static_cast<size_t>(size), g_status.c_str(), _TRUNCATE);
    return static_cast<int>(g_status.size());
}

// Pops the oldest log message into buffer. Returns its full length, or -1 when the log is empty.
// A buffer too small truncates the message (call with size 0 first to get the length without popping).
KSPRT_EXPORT int KSPRT_PopLog(char* buffer, int size)
{
    std::lock_guard<std::mutex> lock(g_logMutex);
    if (g_log.empty())
        return -1;

    int length = static_cast<int>(g_log.front().size());
    if (buffer && size > 0)
    {
        strncpy_s(buffer, static_cast<size_t>(size), g_log.front().c_str(), _TRUNCATE);
        g_log.pop_front();
    }
    return length;
}

// Unity texture (GetNativeTexturePtr of an ARGB32 RenderTexture, ID3D11Texture2D) receiving the test pattern.
// Adopted on the render thread at the next test pattern event. nullptr stops the test pattern.
KSPRT_EXPORT void KSPRT_SetTestPatternTarget(void* d3d11Texture)
{
    auto* texture = static_cast<ID3D11Texture2D*>(d3d11Texture);
    if (texture) texture->AddRef();

    if (ID3D11Texture2D* previous = g_pendingTestTarget.exchange(texture))
        previous->Release();

    if (!texture)
        g_clearTestTarget.store(true);
}

// Shadow view (one per camera, 0..7): Unity's ray origin texture (ARGBFloat RenderTexture) and shadow mask
// (R8 RenderTexture, same size), both GetNativeTexturePtr. Adopted on the render thread at the view's next shadow
// event. nullptr releases the view.
KSPRT_EXPORT void KSPRT_SetShadowView(int view, void* inputTexture, void* maskTexture)
{
    if (view < 0 || view >= MaxShadowViews) return;

    auto* input = static_cast<ID3D11Texture2D*>(inputTexture);
    auto* mask = static_cast<ID3D11Texture2D*>(maskTexture);
    if (input) input->AddRef();
    if (mask) mask->AddRef();

    std::lock_guard<std::mutex> lock(g_shadowMutex);
    ShadowViewRequest& request = g_shadowRequests[view];
    if (request.input) request.input->Release();
    if (request.mask) request.mask->Release();
    request.input = input;
    request.mask = mask;
    request.pending = true;
}

// Per view shadow parameters: direction towards the light (world space, normalized) and maximum ray length
KSPRT_EXPORT void KSPRT_SetShadowParams(int view, float lightX, float lightY, float lightZ, float maxDistance)
{
    if (view < 0 || view >= MaxShadowViews) return;

    std::lock_guard<std::mutex> lock(g_shadowMutex);
    ShadowViewRequest& request = g_shadowRequests[view];
    request.lightDir[0] = lightX;
    request.lightDir[1] = lightY;
    request.lightDir[2] = lightZ;
    request.maxDistance = maxDistance;
}

// Enables the D3D12 debug layer for the next KSPRT_Initialize (slow, development only)
KSPRT_EXPORT void KSPRT_SetDebugLayer(bool enabled)
{
    g_debugLayer = enabled;
}

KSPRT_EXPORT void KSPRT_SetTime(float time)
{
    g_time.store(time);
}

// For CommandBuffer.IssuePluginEvent: runs on Unity's render thread
KSPRT_EXPORT void* KSPRT_GetRenderEventFunc()
{
    return reinterpret_cast<void*>(&OnRenderEvent);
}

// For CommandBuffer.IssuePluginEventAndData: runs on Unity's render thread
KSPRT_EXPORT void* KSPRT_GetRenderEventAndDataFunc()
{
    return reinterpret_cast<void*>(&OnRenderEventAndData);
}

KSPRT_EXPORT void KSPRT_Shutdown()
{
    ReleaseAll();
    g_status = "shut down";
}
