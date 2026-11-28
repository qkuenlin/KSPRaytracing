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
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// Compiled by dxc at build time
#include "TestPattern.h" // g_TestPatternCS
#include "ShadowRays.h"  // g_ShadowRaysCS
#include "WorldDebugRays.h" // g_WorldDebugRaysCS
#include "Skinning.h"   // g_SkinningCS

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
    std::atomic<bool> g_skinnedRefit { true }; // false: skinned BLASes are fully rebuilt every frame (diagnostics)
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
    // Shadow pipeline: per camera view, Unity's ray origins (ARGBFloat) in, shadow mask (R8) out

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
        nvrhi::rt::IAccelStruct* boundScene = nullptr; // TLAS in the bindings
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

    // World debug view, per shadow view: primary rays from the camera into the scene, written to Unity's ARGBFloat
    // texture in the format KSPRaytracing/WorldDebug.shader displays
    struct DebugConstants
    {
        float projection[4];
        float cameraPos[4];
        float cameraToWorld[12]; // 3 rows, xyz used
        float lightDir[3];
        float maxDistance;
        float shadowMaxDistance;
        uint32_t mode;
        uint32_t width;
        uint32_t height;
    };

    struct DebugView
    {
        SharedTexture output;
        nvrhi::BindingSetHandle bindings;
        nvrhi::rt::IAccelStruct* boundScene = nullptr;
    };

    struct DebugViewRequest
    {
        ID3D11Texture2D* output = nullptr; // referenced until adopted
        bool pending = false;
        bool enabled = false;              // traced at the view's shadow events while true
        DebugConstants constants = {};
    };

    constexpr int MaxShadowViews = 8;
    ShadowView g_shadowViews[MaxShadowViews];
    DebugView g_debugViews[MaxShadowViews];
    DebugViewRequest g_debugRequests[MaxShadowViews];
    ShadowViewRequest g_shadowRequests[MaxShadowViews];
    std::mutex g_shadowMutex;

    nvrhi::ShaderHandle g_shadowShader;
    nvrhi::BindingLayoutHandle g_shadowLayout;
    nvrhi::ComputePipelineHandle g_shadowPipeline;

    nvrhi::ShaderHandle g_debugShader;
    nvrhi::BindingLayoutHandle g_debugLayout;
    nvrhi::ComputePipelineHandle g_debugPipeline;

    // ----------------------------------------------------------------------------------------------------------------
    // M3 scene: one BLAS per Unity mesh, read from Unity's own GPU buffers (works for non-readable meshes too), and a
    // TLAS rebuilt from the instance list C# sends every frame

    enum PositionFormat { PositionFloat32 = 0, PositionFloat16 = 1 };

    struct MeshRequest
    {
        int id = 0;
        ComPtr<ID3D11Buffer> vertexBuffer, indexBuffer; // Unity's (position stream / index buffer)
        int vertexCount = 0, stride = 0, positionOffset = 0, positionFormat = PositionFloat32;
        bool index32 = false;
        std::vector<int> submeshes; // index start, index count, base vertex per submesh
    };

    // Unity's buffers copied to staging buffers, read back once the GPU got there (Map with DO_NOT_WAIT, no stall)
    struct MeshReadback
    {
        MeshRequest request;
        ComPtr<ID3D11Buffer> vertexStaging, indexStaging;
    };

    // Positions (float3) and 32 bit indices of a mesh read back, waiting for its BLAS build
    struct MeshGeometry
    {
        int id = 0;
        std::vector<float> positions;
        std::vector<uint32_t> indices;
        struct Range { uint32_t indexStart, indexCount, baseVertex; };
        std::vector<Range> ranges;
        uint32_t vertexCount = 0;
    };

    // Keep in sync with NativeScene.Instance (C#)
    struct InstanceData
    {
        float transform[12]; // 3x4 row major, object to world
        int meshId;
        uint32_t mask;
    };

    // M4 skinned meshes: bind pose, bone weights and indices once per mesh (from C#, CPU data), one posed vertex
    // buffer and BLAS per renderer, skinned on the GPU and refit every frame from the bone matrices C# sends
    struct SkinnedMeshData
    {
        int id = 0;
        std::vector<float> positions;     // float3 per vertex
        std::vector<uint32_t> boneIndices; // 4 per vertex
        std::vector<float> boneWeights;    // 4 per vertex
        std::vector<uint32_t> indices;     // absolute (base vertex applied), all submeshes
        uint32_t vertexCount = 0;
    };

    struct SkinnedMesh
    {
        nvrhi::BufferHandle bindPositions, boneIndices, boneWeights, indices;
        uint32_t vertexCount = 0, indexCount = 0;
    };

    struct SkinnedInstanceRequest
    {
        int id, meshId, boneCount;
    };

    struct SkinnedInstance
    {
        int meshId = 0;
        uint32_t boneCount = 0;
        nvrhi::BufferHandle bones, posed;
        nvrhi::BindingSetHandle bindings;
        nvrhi::rt::AccelStructHandle blas;
        uint32_t refits = 0;
        bool built = false;
    };

    struct SkinningConstants
    {
        uint32_t vertexCount;
        uint32_t boneCount;
        uint32_t padding[2];
    };

    constexpr uint32_t SkinnedRebuildInterval = 60; // refits between full rebuilds, refits degrade the BVH quality

    // Set from C# (main thread)
    std::mutex g_sceneMutex;
    std::vector<SkinnedMeshData> g_skinnedMeshRequests;
    std::vector<SkinnedInstanceRequest> g_skinnedInstanceRequests;
    std::unordered_map<int, std::vector<float>> g_poses; // latest bone matrices (3x4 each) per skinned instance
    std::vector<MeshRequest> g_meshRequests;
    std::vector<int> g_meshReleases;
    std::vector<InstanceData> g_instances;
    uint64_t g_instancesGeneration = 0;

    // Render thread only
    std::vector<SkinnedMeshData> g_pendingSkinnedMeshes;
    std::vector<SkinnedInstanceRequest> g_pendingSkinnedInstances;
    std::unordered_map<int, SkinnedMesh> g_skinnedMeshes;
    std::unordered_map<int, SkinnedInstance> g_skinnedInstances;
    std::unordered_map<int, std::vector<float>> g_framePoses;
    nvrhi::ShaderHandle g_skinningShader;
    nvrhi::BindingLayoutHandle g_skinningLayout;
    nvrhi::ComputePipelineHandle g_skinningPipeline;
    std::vector<MeshReadback> g_readbacks;

    // Released scene resources (BLASes, skinned buffers, replaced TLASes), destroyed once the GPU is done with every
    // command list that may still use them. NVRHI keeps a TLAS's BLASes alive only until the TLAS is rebuilt on the
    // CPU, while the GPU may still be tracing the previous frame's TLAS: a BLAS released meanwhile was freed under it
    // (GPU page fault, device removed, seen with heavy GPU load).
    struct RetiredResources
    {
        uint64_t fenceValue; // the shared fence reaches it once the GPU finished the work submitted before the release
        std::vector<nvrhi::RefCountPtr<nvrhi::IResource>> resources;
    };
    std::deque<RetiredResources> g_retired;
    size_t g_retiredCount = 0;

    void Retire(nvrhi::IResource* resource)
    {
        if (!resource) return;

        // Every command list submitted so far signals the fence at most at g_fenceValue; the one being recorded now
        // signals at most 2 above it (D3D11 then D3D12)
        uint64_t value = g_fenceValue + 2;
        if (g_retired.empty() || g_retired.back().fenceValue != value)
            g_retired.push_back({ value, {} });
        g_retired.back().resources.emplace_back(resource);
        g_retiredCount++;
    }

    void CollectRetired()
    {
        if (g_retired.empty() || !g_fence12) return;

        uint64_t completed = g_fence12->GetCompletedValue();
        while (!g_retired.empty() && g_retired.front().fenceValue <= completed)
        {
            g_retiredCount -= g_retired.front().resources.size();
            g_retired.pop_front();
        }
    }
    struct NativeMesh { nvrhi::rt::AccelStructHandle blas; uint64_t geometryBytes = 0, blasBytes = 0; };
    std::unordered_map<int, NativeMesh> g_meshes;
    std::vector<InstanceData> g_frameInstances;
    std::vector<nvrhi::rt::InstanceDesc> g_instanceDescs;
    nvrhi::rt::AccelStructHandle g_tlas;
    size_t g_tlasCapacity = 0;
    uint64_t g_tlasGeneration = ~0ull;
    uint32_t g_tlasInstances = 0, g_tlasMissingBlas = 0, g_tlasBuilds = 0;

    // Pick tool: index in the instance list C# sent of every TLAS instance, for the last TLAS build
    std::vector<int32_t> g_tlasInputs, g_tlasInputsBuilding;
    uint64_t g_tlasInputsGeneration = 0;
    std::mutex g_tlasInputsMutex;
    uint64_t g_blasBytes = 0;

    // ----------------------------------------------------------------------------------------------------------------
    // Stats for the debug window: GPU time per stage from timer queries (read back a few frames later), per frame
    // counters, scene sizes and memory. Published once per frame (KSPRT_SetTime marks frames), read with KSPRT_GetStats.

    enum GpuSection { GpuTotal, GpuMeshBuilds, GpuSkinning, GpuTlas, GpuShadows, GpuDebug, GpuSectionCount };

    // Keep in sync with NativePlugin.Stats (C#)
    struct NativeStats
    {
        float gpuMs[GpuSectionCount];
        int32_t staticMeshes, skinnedMeshes, skinnedInstances, tlasInstances, missingInstances, pendingReadbacks;
        int32_t blasBuilds, refits, rebuilds, posed; // last frame
        int64_t staticGeometryBytes, staticBlasBytes, skinnedBytes, tlasBytes, textureBytes;
    };

    // One set of timer queries per command list, a few in flight
    struct TimerSet
    {
        nvrhi::TimerQueryHandle queries[GpuSectionCount];
        bool used[GpuSectionCount] = {};
        bool pending = false;
        float frame = -1.0f;
    };

    constexpr int TimerSetCount = 8;
    TimerSet g_timerSets[TimerSetCount];
    int g_timerNext = 0;
    TimerSet* g_currentTimers = nullptr; // set being recorded, null when untimed

    float g_gpuAccum[GpuSectionCount] = {}; // completed sets of g_gpuAccumFrame
    float g_gpuAccumFrame = -1.0f;
    float g_gpuPublished[GpuSectionCount] = {};

    float g_statsFrame = -1.0f;
    int32_t g_frameBlasBuilds = 0, g_frameRefits = 0, g_frameRebuilds = 0, g_framePosed = 0;

    std::mutex g_statsMutex;
    NativeStats g_stats = {};

    // Defined with the stats code below, used by the scene builds
    void BeginSection(GpuSection section);
    void EndSection(GpuSection section);
    uint64_t AccelStructBytes(nvrhi::rt::IAccelStruct* as);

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

    void ReleaseScene()
    {
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            g_meshRequests.clear();
            g_meshReleases.clear();
            g_instances.clear();
            g_skinnedMeshRequests.clear();
            g_skinnedInstanceRequests.clear();
            g_poses.clear();
        }

        g_pendingSkinnedMeshes.clear();
        g_pendingSkinnedInstances.clear();
        g_skinnedMeshes.clear();
        g_skinnedInstances.clear();
        g_framePoses.clear();
        g_readbacks.clear();
        g_meshes.clear();
        g_frameInstances.clear();
        g_instanceDescs.clear();
        g_tlas = nullptr;
        g_tlasCapacity = 0;
        g_tlasGeneration = ~0ull;
        g_blasBytes = 0;
        g_retired.clear();
        g_retiredCount = 0;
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

            g_debugViews[i] = DebugView();
            if (g_debugRequests[i].output) g_debugRequests[i].output->Release();
            g_debugRequests[i] = DebugViewRequest();
        }
    }

    void ReleaseAll()
    {
        if (g_device)
            g_device->waitForIdle();

        ReleaseTestTarget();
        ReleaseShadowViews();
        ReleaseScene();
        g_shadowPipeline = nullptr;
        for (TimerSet& set : g_timerSets) set = TimerSet();
        g_currentTimers = nullptr;
        g_debugPipeline = nullptr;
        g_debugLayout = nullptr;
        g_debugShader = nullptr;
        g_skinningPipeline = nullptr;
        g_skinningLayout = nullptr;
        g_skinningShader = nullptr;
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
            nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName("ShadowRays"),
            g_ShadowRaysCS, sizeof(g_ShadowRaysCS));

        g_shadowLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(ShadowConstants))));

        g_shadowPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_shadowShader)
            .addBindingLayout(g_shadowLayout));

        if (!g_shadowShader || !g_shadowLayout || !g_shadowPipeline)
            return false;

        g_debugShader = g_device->createShader(
            nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName("WorldDebugRays"),
            g_WorldDebugRaysCS, sizeof(g_WorldDebugRaysCS));

        g_debugLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(DebugConstants))));

        g_debugPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_debugShader)
            .addBindingLayout(g_debugLayout));

        if (!g_debugShader || !g_debugLayout || !g_debugPipeline)
            return false;

        g_skinningShader = g_device->createShader(
            nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName("Skinning"),
            g_SkinningCS, sizeof(g_SkinningCS));

        g_skinningLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(SkinningConstants))));

        g_skinningPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_skinningShader)
            .addBindingLayout(g_skinningLayout));

        return g_skinningShader && g_skinningLayout && g_skinningPipeline;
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
                    Log(name + ": shared " + std::to_string(view.mask.width) + "x" + std::to_string(view.mask.height) + " input and mask created");
                }
                else
                {
                    Log(name + ": input and mask sizes differ");
                    view = ShadowView();
                }
            }
            else
            {
                view = ShadowView();
            }

            if (input) input->Release(); // references taken in KSPRT_SetShadowView
            if (mask) mask->Release();
        }

        if (!view.input || !view.mask)
            return false;

        constants.width = view.mask.width;
        constants.height = view.mask.height;
        return true;
    }

    float HalfToFloat(uint16_t h)
    {
        uint32_t sign = (h & 0x8000u) << 16, exponent = (h >> 10) & 0x1F, mantissa = h & 0x3FF;
        uint32_t bits;
        if (exponent == 0)
        {
            if (mantissa == 0) bits = sign;
            else
            {
                // Subnormal: normalize
                exponent = 127 - 15 + 1;
                while ((mantissa & 0x400) == 0) { mantissa <<= 1; exponent--; }
                bits = sign | (exponent << 23) | ((mantissa & 0x3FF) << 13);
            }
        }
        else if (exponent == 31) bits = sign | 0x7F800000u | (mantissa << 13);
        else bits = sign | ((exponent + 127 - 15) << 23) | (mantissa << 13);

        float result;
        memcpy(&result, &bits, sizeof(result));
        return result;
    }

    ComPtr<ID3D11Buffer> CreateStagingCopy(ID3D11Buffer* source)
    {
        D3D11_BUFFER_DESC desc = {};
        source->GetDesc(&desc);

        D3D11_BUFFER_DESC stagingDesc = {};
        stagingDesc.ByteWidth = desc.ByteWidth;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        ComPtr<ID3D11Buffer> staging;
        if (FAILED(g_d3d11Device->CreateBuffer(&stagingDesc, nullptr, &staging)))
            return nullptr;

        g_d3d11Context->CopyResource(staging.Get(), source);
        return staging;
    }

    // Positions and indices from the mapped Unity buffers, validated (an index out of range would read outside the
    // vertex buffer on the GPU)
    bool ExtractGeometry(const MeshRequest& request, const uint8_t* vertices, UINT vertexBytes, const uint8_t* indices, UINT indexBytes, MeshGeometry& geometry)
    {
        const int positionBytes = request.positionFormat == PositionFloat16 ? 6 : 12;
        if (request.vertexCount <= 0 || request.stride < positionBytes || request.positionOffset + positionBytes > request.stride ||
            static_cast<uint64_t>(request.vertexCount) * request.stride > vertexBytes)
        {
            Log("scene: mesh " + std::to_string(request.id) + " vertex layout doesn't match its buffer (" + std::to_string(request.vertexCount) +
                " vertices, stride " + std::to_string(request.stride) + ", " + std::to_string(vertexBytes) + " bytes)");
            return false;
        }

        // Unity's vertex buffers are usually exactly vertexCount * stride: anything else hints at a layout computed wrong
        // in C# (scrambled geometry). Logged, not rejected: a buffer can also be larger than needed.
        static int strideWarnings = 0;
        if (vertexBytes % request.vertexCount == 0 && vertexBytes / request.vertexCount != static_cast<UINT>(request.stride) && strideWarnings < 20)
        {
            strideWarnings++;
            Log("scene: mesh " + std::to_string(request.id) + " stride " + std::to_string(request.stride) + " but its buffer has " +
                std::to_string(vertexBytes / request.vertexCount) + " bytes per vertex");
        }

        geometry.id = request.id;
        geometry.vertexCount = static_cast<uint32_t>(request.vertexCount);
        geometry.positions.resize(static_cast<size_t>(request.vertexCount) * 3);

        for (int i = 0; i < request.vertexCount; i++)
        {
            const uint8_t* v = vertices + static_cast<size_t>(i) * request.stride + request.positionOffset;
            float* out = &geometry.positions[static_cast<size_t>(i) * 3];

            if (request.positionFormat == PositionFloat16)
            {
                uint16_t h[3];
                memcpy(h, v, sizeof(h));
                out[0] = HalfToFloat(h[0]); out[1] = HalfToFloat(h[1]); out[2] = HalfToFloat(h[2]);
            }
            else
            {
                memcpy(out, v, 12);
            }
        }

        // Non-finite or absurd positions (broken modded meshes) make acceleration structures fault on some drivers:
        // triangles using them are dropped below
        std::vector<bool> badVertex;
        int badVertices = 0;
        for (int i = 0; i < request.vertexCount; i++)
        {
            const float* position = &geometry.positions[static_cast<size_t>(i) * 3];
            if (!std::isfinite(position[0]) || !std::isfinite(position[1]) || !std::isfinite(position[2]) ||
                std::fabs(position[0]) > 1e7f || std::fabs(position[1]) > 1e7f || std::fabs(position[2]) > 1e7f)
            {
                if (badVertex.empty()) badVertex.assign(request.vertexCount, false);
                badVertex[i] = true;
                badVertices++;
            }
        }
        int droppedTriangles = 0;

        const UINT indexSize = request.index32 ? 4 : 2;

        for (size_t s = 0; s + 2 < request.submeshes.size(); s += 3)
        {
            uint32_t start = static_cast<uint32_t>(request.submeshes[s]);
            uint32_t count = static_cast<uint32_t>(request.submeshes[s + 1]);
            uint32_t baseVertex = static_cast<uint32_t>(request.submeshes[s + 2]);

            if (count < 3) continue;
            if ((static_cast<uint64_t>(start) + count) * indexSize > indexBytes || baseVertex >= geometry.vertexCount)
            {
                Log("scene: mesh " + std::to_string(request.id) + " submesh outside its index buffer");
                return false;
            }

            count -= count % 3;
            uint32_t outStart = static_cast<uint32_t>(geometry.indices.size());
            uint32_t maxIndex = geometry.vertexCount - baseVertex;

            for (uint32_t t = 0; t < count; t += 3)
            {
                uint32_t triangle[3];
                for (uint32_t k = 0; k < 3; k++)
                {
                    uint32_t index;
                    if (request.index32) memcpy(&index, indices + (static_cast<size_t>(start) + t + k) * 4, 4);
                    else { uint16_t i16; memcpy(&i16, indices + (static_cast<size_t>(start) + t + k) * 2, 2); index = i16; }

                    if (index >= maxIndex)
                    {
                        Log("scene: mesh " + std::to_string(request.id) + " has indices out of range");
                        return false;
                    }
                    triangle[k] = index;
                }

                if (!badVertex.empty() && (badVertex[triangle[0] + baseVertex] || badVertex[triangle[1] + baseVertex] || badVertex[triangle[2] + baseVertex]))
                {
                    droppedTriangles++;
                    continue;
                }
                geometry.indices.insert(geometry.indices.end(), triangle, triangle + 3);
            }

            uint32_t kept = static_cast<uint32_t>(geometry.indices.size()) - outStart;
            if (kept > 0)
                geometry.ranges.push_back({ outStart, kept, baseVertex });
        }

        if (badVertices > 0)
            Log("scene: mesh " + std::to_string(request.id) + " has " + std::to_string(badVertices) + " non-finite or huge vertices, " +
                std::to_string(droppedTriangles) + " triangles dropped");

        return !geometry.ranges.empty();
    }

    bool IsSane(const float* values, size_t count, float limit)
    {
        for (size_t i = 0; i < count; i++)
            if (!std::isfinite(values[i]) || std::fabs(values[i]) > limit) return false;
        return true;
    }

    // Render thread, D3D11 side of the scene updates: applies releases, copies newly registered meshes to staging
    // buffers, and reads back the ones the GPU is done copying (without waiting)
    void UpdateSceneReadbacks(std::vector<MeshGeometry>& ready)
    {
        std::vector<MeshRequest> requests;
        std::vector<int> releases;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            requests.swap(g_meshRequests);
            releases.swap(g_meshReleases);

            for (auto& mesh : g_skinnedMeshRequests) g_pendingSkinnedMeshes.push_back(std::move(mesh));
            g_skinnedMeshRequests.clear();
            for (auto& instance : g_skinnedInstanceRequests) g_pendingSkinnedInstances.push_back(instance);
            g_skinnedInstanceRequests.clear();

            for (int id : releases)
                g_poses.erase(id);
        }

        for (int id : releases)
        {
            auto skinnedMesh = g_skinnedMeshes.find(id);
            if (skinnedMesh != g_skinnedMeshes.end())
            {
                Retire(skinnedMesh->second.bindPositions);
                Retire(skinnedMesh->second.boneIndices);
                Retire(skinnedMesh->second.boneWeights);
                Retire(skinnedMesh->second.indices);
                g_skinnedMeshes.erase(skinnedMesh);
            }

            auto skinnedInstance = g_skinnedInstances.find(id);
            if (skinnedInstance != g_skinnedInstances.end())
            {
                Retire(skinnedInstance->second.blas);
                Retire(skinnedInstance->second.posed);
                Retire(skinnedInstance->second.bones);
                Retire(skinnedInstance->second.bindings);
                g_skinnedInstances.erase(skinnedInstance);
            }

            g_framePoses.erase(id);
            for (size_t i = 0; i < g_pendingSkinnedMeshes.size(); i++)
            {
                if (g_pendingSkinnedMeshes[i].id == id)
                {
                    g_pendingSkinnedMeshes.erase(g_pendingSkinnedMeshes.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < g_pendingSkinnedInstances.size(); i++)
            {
                if (g_pendingSkinnedInstances[i].id == id)
                {
                    g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
                    break;
                }
            }

            auto mesh = g_meshes.find(id);
            if (mesh != g_meshes.end())
            {
                g_blasBytes -= mesh->second.geometryBytes;
                Retire(mesh->second.blas);
                g_meshes.erase(mesh);
            }
            for (size_t i = 0; i < g_readbacks.size(); i++)
            {
                if (g_readbacks[i].request.id == id)
                {
                    g_readbacks.erase(g_readbacks.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < requests.size(); i++)
            {
                if (requests[i].id == id)
                {
                    requests.erase(requests.begin() + i);
                    break;
                }
            }
        }

        for (MeshRequest& request : requests)
        {
            MeshReadback readback;
            readback.vertexStaging = CreateStagingCopy(request.vertexBuffer.Get());
            readback.indexStaging = CreateStagingCopy(request.indexBuffer.Get());
            if (!readback.vertexStaging || !readback.indexStaging)
            {
                Log("scene: staging buffers for mesh " + std::to_string(request.id) + " failed");
                continue;
            }

            // Unity's buffers aren't needed anymore
            request.vertexBuffer.Reset();
            request.indexBuffer.Reset();
            readback.request = std::move(request);
            g_readbacks.push_back(std::move(readback));
        }

        for (size_t i = 0; i < g_readbacks.size();)
        {
            MeshReadback& readback = g_readbacks[i];

            D3D11_MAPPED_SUBRESOURCE vertices = {}, indices = {};
            HRESULT hr = g_d3d11Context->Map(readback.vertexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &vertices);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) { i++; continue; }

            if (SUCCEEDED(hr))
            {
                hr = g_d3d11Context->Map(readback.indexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &indices);
                if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
                {
                    g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
                    i++;
                    continue;
                }

                if (SUCCEEDED(hr))
                {
                    D3D11_BUFFER_DESC vertexDesc = {}, indexDesc = {};
                    readback.vertexStaging->GetDesc(&vertexDesc);
                    readback.indexStaging->GetDesc(&indexDesc);

                    MeshGeometry geometry;
                    if (ExtractGeometry(readback.request, static_cast<const uint8_t*>(vertices.pData), vertexDesc.ByteWidth,
                                        static_cast<const uint8_t*>(indices.pData), indexDesc.ByteWidth, geometry))
                        ready.push_back(std::move(geometry));

                    g_d3d11Context->Unmap(readback.indexStaging.Get(), 0);
                }
                g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
            }

            if (FAILED(hr))
                Log("scene: mesh " + std::to_string(readback.request.id) + " readback failed " + Hex(hr));

            g_readbacks.erase(g_readbacks.begin() + i);
        }
    }

    nvrhi::BufferHandle CreateStructuredBuffer(uint64_t bytes, uint32_t stride, bool uav, bool buildInput, nvrhi::ResourceStates state, const char* name)
    {
        return g_device->createBuffer(nvrhi::BufferDesc()
            .setByteSize(bytes)
            .setStructStride(stride)
            .setCanHaveUAVs(uav)
            .setIsAccelStructBuildInput(buildInput)
            .setInitialState(state)
            .setKeepInitialState(true)
            .setDebugName(name));
    }

    // Skinned meshes and instances created from C#'s requests, then every instance with a new pose skinned and its
    // BLAS refit (rebuilt the first time and every SkinnedRebuildInterval refits)
    void UpdateSkinned()
    {
        for (const SkinnedMeshData& data : g_pendingSkinnedMeshes)
        {
            SkinnedMesh mesh;
            mesh.vertexCount = data.vertexCount;
            mesh.indexCount = static_cast<uint32_t>(data.indices.size());

            mesh.bindPositions = CreateStructuredBuffer(data.positions.size() * 4, 12, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bind positions");
            mesh.boneIndices = CreateStructuredBuffer(data.boneIndices.size() * 4, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bone indices");
            mesh.boneWeights = CreateStructuredBuffer(data.boneWeights.size() * 4, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bone weights");
            mesh.indices = CreateStructuredBuffer(data.indices.size() * 4, 4, false, true, nvrhi::ResourceStates::AccelStructBuildInput, "skinned indices");
            if (!mesh.bindPositions || !mesh.boneIndices || !mesh.boneWeights || !mesh.indices) continue;

            g_commandList->writeBuffer(mesh.bindPositions, data.positions.data(), data.positions.size() * 4);
            g_commandList->writeBuffer(mesh.boneIndices, data.boneIndices.data(), data.boneIndices.size() * 4);
            g_commandList->writeBuffer(mesh.boneWeights, data.boneWeights.data(), data.boneWeights.size() * 4);
            g_commandList->writeBuffer(mesh.indices, data.indices.data(), data.indices.size() * 4);

            g_skinnedMeshes[data.id] = mesh;
        }
        g_pendingSkinnedMeshes.clear();

        for (size_t i = 0; i < g_pendingSkinnedInstances.size();)
        {
            const SkinnedInstanceRequest request = g_pendingSkinnedInstances[i];
            auto mesh = g_skinnedMeshes.find(request.meshId);
            if (mesh == g_skinnedMeshes.end() || request.boneCount <= 0)
            {
                Log("scene: skinned instance " + std::to_string(request.id) + " without its mesh " + std::to_string(request.meshId));
                g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
                continue;
            }

            SkinnedInstance instance;
            instance.meshId = request.meshId;
            instance.boneCount = static_cast<uint32_t>(request.boneCount);
            instance.bones = CreateStructuredBuffer(static_cast<uint64_t>(request.boneCount) * 48, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bones");
            instance.posed = CreateStructuredBuffer(static_cast<uint64_t>(mesh->second.vertexCount) * 12, 12, true, true, nvrhi::ResourceStates::UnorderedAccess, "skinned posed vertices");

            if (instance.bones && instance.posed)
            {
                instance.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(0, mesh->second.bindPositions))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(1, mesh->second.boneIndices))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, mesh->second.boneWeights))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(3, instance.bones))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_UAV(0, instance.posed))
                    .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(SkinningConstants))),
                    g_skinningLayout);

                nvrhi::rt::GeometryTriangles triangles;
                triangles.setIndexBuffer(mesh->second.indices)
                    .setIndexFormat(nvrhi::Format::R32_UINT)
                    .setIndexCount(mesh->second.indexCount)
                    .setVertexBuffer(instance.posed)
                    .setVertexFormat(nvrhi::Format::RGB32_FLOAT)
                    .setVertexStride(12)
                    .setVertexCount(mesh->second.vertexCount);

                nvrhi::rt::AccelStructDesc desc;
                desc.setDebugName("skinned " + std::to_string(request.id));
                desc.setBuildFlags(nvrhi::rt::AccelStructBuildFlags::AllowUpdate | nvrhi::rt::AccelStructBuildFlags::PreferFastBuild);
                desc.addBottomLevelGeometry(nvrhi::rt::GeometryDesc().setTriangles(triangles).setFlags(nvrhi::rt::GeometryFlags::Opaque));
                instance.blas = g_device->createAccelStruct(desc);
            }

            if (instance.bindings && instance.blas)
                g_skinnedInstances[request.id] = instance;

            g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
        }

        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            for (auto& pose : g_poses)
                g_framePoses[pose.first].swap(pose.second);
            g_poses.clear();
        }

        if (!g_framePoses.empty()) BeginSection(GpuSkinning);
        for (auto& pose : g_framePoses)
        {
            auto found = g_skinnedInstances.find(pose.first);
            if (found == g_skinnedInstances.end()) continue;

            SkinnedInstance& instance = found->second;
            auto meshFound = g_skinnedMeshes.find(instance.meshId);
            if (meshFound == g_skinnedMeshes.end() || pose.second.size() != static_cast<size_t>(instance.boneCount) * 12) continue;
            const SkinnedMesh& mesh = meshFound->second;

            static int badPoseWarnings = 0;
            if (!IsSane(pose.second.data(), pose.second.size(), 1e7f))
            {
                if (badPoseWarnings++ < 10)
                    Log("scene: skinned instance " + std::to_string(pose.first) + " has non-finite or huge bone matrices, pose skipped");
                continue;
            }

            // 3x4 matrices as rows of float4: same layout
            g_commandList->writeBuffer(instance.bones, pose.second.data(), pose.second.size() * 4);

            SkinningConstants constants = { mesh.vertexCount, instance.boneCount, { 0, 0 } };
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_skinningPipeline).addBindingSet(instance.bindings));
            g_commandList->setPushConstants(&constants, sizeof(constants));
            g_commandList->dispatch((mesh.vertexCount + 63) / 64);

            nvrhi::rt::GeometryTriangles triangles;
            triangles.setIndexBuffer(mesh.indices)
                .setIndexFormat(nvrhi::Format::R32_UINT)
                .setIndexCount(mesh.indexCount)
                .setVertexBuffer(instance.posed)
                .setVertexFormat(nvrhi::Format::RGB32_FLOAT)
                .setVertexStride(12)
                .setVertexCount(mesh.vertexCount);
            nvrhi::rt::GeometryDesc geometry = nvrhi::rt::GeometryDesc().setTriangles(triangles).setFlags(nvrhi::rt::GeometryFlags::Opaque);

            auto flags = nvrhi::rt::AccelStructBuildFlags::AllowUpdate | nvrhi::rt::AccelStructBuildFlags::PreferFastBuild;
            if (instance.built && instance.refits < SkinnedRebuildInterval && g_skinnedRefit.load())
            {
                flags = flags | nvrhi::rt::AccelStructBuildFlags::PerformUpdate;
                instance.refits++;
                g_frameRefits++;
            }
            else
            {
                instance.refits = 0;
                g_frameRebuilds++;
            }

            g_commandList->buildBottomLevelAccelStruct(instance.blas, &geometry, 1, flags);
            instance.built = true;
            g_framePosed++;
        }
        if (!g_framePoses.empty()) EndSection(GpuSkinning);
        g_framePoses.clear();
    }

    // D3D12 side: BLAS builds for the meshes read back, then the TLAS from the latest instance list
    void BuildScene(const std::vector<MeshGeometry>& ready)
    {
        if (!ready.empty()) BeginSection(GpuMeshBuilds);
        for (const MeshGeometry& geometry : ready)
        {
            const uint64_t vertexBytes = geometry.positions.size() * sizeof(float);
            const uint64_t indexBytes = geometry.indices.size() * sizeof(uint32_t);

            nvrhi::BufferHandle vertexBuffer = g_device->createBuffer(nvrhi::BufferDesc()
                .setByteSize(vertexBytes)
                .setIsAccelStructBuildInput(true)
                .setInitialState(nvrhi::ResourceStates::AccelStructBuildInput)
                .setKeepInitialState(true)
                .setDebugName("mesh vertices"));
            nvrhi::BufferHandle indexBuffer = g_device->createBuffer(nvrhi::BufferDesc()
                .setByteSize(indexBytes)
                .setIsAccelStructBuildInput(true)
                .setInitialState(nvrhi::ResourceStates::AccelStructBuildInput)
                .setKeepInitialState(true)
                .setDebugName("mesh indices"));
            if (!vertexBuffer || !indexBuffer) continue;

            g_commandList->writeBuffer(vertexBuffer, geometry.positions.data(), vertexBytes);
            g_commandList->writeBuffer(indexBuffer, geometry.indices.data(), indexBytes);

            nvrhi::rt::AccelStructDesc desc;
            desc.setDebugName("mesh " + std::to_string(geometry.id));
            desc.setBuildFlags(nvrhi::rt::AccelStructBuildFlags::PreferFastTrace);

            for (const MeshGeometry::Range& range : geometry.ranges)
            {
                nvrhi::rt::GeometryTriangles triangles;
                triangles.setIndexBuffer(indexBuffer)
                    .setIndexFormat(nvrhi::Format::R32_UINT)
                    .setIndexOffset(static_cast<uint64_t>(range.indexStart) * sizeof(uint32_t))
                    .setIndexCount(range.indexCount)
                    .setVertexBuffer(vertexBuffer)
                    .setVertexFormat(nvrhi::Format::RGB32_FLOAT)
                    .setVertexOffset(static_cast<uint64_t>(range.baseVertex) * 12)
                    .setVertexStride(12)
                    .setVertexCount(geometry.vertexCount - range.baseVertex);

                desc.addBottomLevelGeometry(nvrhi::rt::GeometryDesc().setTriangles(triangles).setFlags(nvrhi::rt::GeometryFlags::Opaque));
            }

            nvrhi::rt::AccelStructHandle blas = g_device->createAccelStruct(desc);
            if (!blas) continue;

            g_commandList->buildBottomLevelAccelStruct(blas, desc.bottomLevelGeometries.data(), desc.bottomLevelGeometries.size(), desc.buildFlags);
            g_meshes[geometry.id] = { blas, vertexBytes + indexBytes, AccelStructBytes(blas) };
            g_blasBytes += vertexBytes + indexBytes;
            g_frameBlasBuilds++;
        }
        if (!ready.empty()) EndSection(GpuMeshBuilds);

        UpdateSkinned();

        uint64_t generation;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            generation = g_instancesGeneration;
            if (generation != g_tlasGeneration)
                g_frameInstances = g_instances;
        }

        // Rebuilt for every new instance list, and once more when new BLASes arrive with an unchanged list
        if (generation == g_tlasGeneration && ready.empty() && g_tlas)
            return;
        g_tlasGeneration = generation;

        g_instanceDescs.clear();
        g_tlasInputsBuilding.clear();
        g_tlasMissingBlas = 0;
        for (size_t input = 0; input < g_frameInstances.size(); input++)
        {
            const InstanceData& instance = g_frameInstances[input];

            static int badTransformWarnings = 0;
            if (!IsSane(instance.transform, 12, 1e7f))
            {
                if (badTransformWarnings++ < 10)
                    Log("scene: instance of mesh " + std::to_string(instance.meshId) + " has a non-finite or huge transform, skipped");
                continue;
            }

            nvrhi::rt::IAccelStruct* blas = nullptr;
            auto mesh = g_meshes.find(instance.meshId);
            if (mesh != g_meshes.end())
            {
                blas = mesh->second.blas;
            }
            else
            {
                auto skinned = g_skinnedInstances.find(instance.meshId);
                if (skinned != g_skinnedInstances.end() && skinned->second.built)
                    blas = skinned->second.blas;
            }

            if (!blas)
            {
                g_tlasMissingBlas++; // still being read back, or no pose yet
                continue;
            }

            nvrhi::rt::InstanceDesc desc;
            desc.setTransform(instance.transform)
                .setInstanceMask(instance.mask & 0xFF)
                .setInstanceID(instance.mask & 0xFFFFFF) // category, read back by the world debug view
                .setFlags(nvrhi::rt::InstanceFlags::TriangleCullDisable | nvrhi::rt::InstanceFlags::ForceOpaque)
                .setBLAS(blas);
            g_instanceDescs.push_back(desc);
            g_tlasInputsBuilding.push_back(static_cast<int32_t>(input));
        }

        {
            std::lock_guard<std::mutex> lock(g_tlasInputsMutex);
            g_tlasInputs.swap(g_tlasInputsBuilding);
            g_tlasInputsGeneration = generation;
        }

        if (!g_tlas || g_instanceDescs.size() > g_tlasCapacity)
        {
            size_t capacity = 1024;
            while (capacity < g_instanceDescs.size()) capacity *= 2;

            Retire(g_tlas);
            g_tlas = g_device->createAccelStruct(nvrhi::rt::AccelStructDesc()
                .setTopLevelMaxInstances(capacity)
                .setBuildFlags(nvrhi::rt::AccelStructBuildFlags::PreferFastBuild)
                .setDebugName("scene TLAS"));
            g_tlasCapacity = g_tlas ? capacity : 0;
            if (!g_tlas) return;
        }

        BeginSection(GpuTlas);
        g_commandList->buildTopLevelAccelStruct(g_tlas, g_instanceDescs.data(), g_instanceDescs.size(), nvrhi::rt::AccelStructBuildFlags::PreferFastBuild);
        EndSection(GpuTlas);
        g_tlasInstances = static_cast<uint32_t>(g_instanceDescs.size());

        if (g_tlasBuilds++ % 600 == 0)
            Log("scene: " + std::to_string(g_tlasInstances) + " instances, " + std::to_string(g_tlasMissingBlas) + " waiting for their mesh, " +
                std::to_string(g_meshes.size()) + " meshes (" + std::to_string(g_blasBytes / (1024 * 1024)) + " MB of geometry), " +
                std::to_string(g_skinnedInstances.size()) + " skinned, " + std::to_string(g_retiredCount) + " retired, " +
                std::to_string(g_readbacks.size()) + " being read back");
    }

    uint64_t AccelStructBytes(nvrhi::rt::IAccelStruct* as)
    {
        if (!as) return 0;
        auto* resource = static_cast<ID3D12Resource*>(static_cast<void*>(as->getNativeObject(nvrhi::ObjectTypes::D3D12_Resource)));
        return resource ? resource->GetDesc().Width : 0;
    }

    uint64_t BufferBytes(nvrhi::IBuffer* buffer)
    {
        return buffer ? buffer->getDesc().byteSize : 0;
    }

    void BeginSection(GpuSection section)
    {
        if (!g_currentTimers) return;
        g_commandList->beginTimerQuery(g_currentTimers->queries[section]);
    }

    void EndSection(GpuSection section)
    {
        if (!g_currentTimers) return;
        g_commandList->endTimerQuery(g_currentTimers->queries[section]);
        g_currentTimers->used[section] = true;
    }

    // Completed timer sets, in submission order: a set of a newer frame publishes the previous frame's sums
    void PollTimers()
    {
        for (int n = 0; n < TimerSetCount; n++)
        {
            TimerSet& set = g_timerSets[(g_timerNext + n) % TimerSetCount]; // oldest first
            if (!set.pending) continue;

            bool done = true;
            for (int i = 0; i < GpuSectionCount && done; i++)
                if (set.used[i] && !g_device->pollTimerQuery(set.queries[i])) done = false;
            if (!done) break; // later sets can't be done either

            if (set.frame != g_gpuAccumFrame)
            {
                if (g_gpuAccumFrame >= 0.0f) memcpy(g_gpuPublished, g_gpuAccum, sizeof(g_gpuAccum));
                memset(g_gpuAccum, 0, sizeof(g_gpuAccum));
                g_gpuAccumFrame = set.frame;
            }

            for (int i = 0; i < GpuSectionCount; i++)
            {
                if (!set.used[i]) continue;
                g_gpuAccum[i] += g_device->getTimerQueryTime(set.queries[i]) * 1000.0f;
                g_device->resetTimerQuery(set.queries[i]);
                set.used[i] = false;
            }
            set.pending = false;
        }
    }

    // Snapshot of the scene for KSPRT_GetStats, once per frame
    void PublishStats()
    {
        NativeStats stats = {};
        memcpy(stats.gpuMs, g_gpuPublished, sizeof(stats.gpuMs));

        stats.staticMeshes = static_cast<int32_t>(g_meshes.size());
        stats.skinnedMeshes = static_cast<int32_t>(g_skinnedMeshes.size());
        stats.skinnedInstances = static_cast<int32_t>(g_skinnedInstances.size());
        stats.tlasInstances = static_cast<int32_t>(g_tlasInstances);
        stats.missingInstances = static_cast<int32_t>(g_tlasMissingBlas);
        stats.pendingReadbacks = static_cast<int32_t>(g_readbacks.size());
        stats.blasBuilds = g_frameBlasBuilds;
        stats.refits = g_frameRefits;
        stats.rebuilds = g_frameRebuilds;
        stats.posed = g_framePosed;

        for (const auto& mesh : g_meshes)
        {
            stats.staticGeometryBytes += mesh.second.geometryBytes;
            stats.staticBlasBytes += mesh.second.blasBytes;
        }
        for (const auto& mesh : g_skinnedMeshes)
            stats.skinnedBytes += BufferBytes(mesh.second.bindPositions) + BufferBytes(mesh.second.boneIndices) +
                                  BufferBytes(mesh.second.boneWeights) + BufferBytes(mesh.second.indices);
        for (const auto& instance : g_skinnedInstances)
            stats.skinnedBytes += BufferBytes(instance.second.bones) + BufferBytes(instance.second.posed) + AccelStructBytes(instance.second.blas);
        stats.tlasBytes = AccelStructBytes(g_tlas);

        for (int i = 0; i < MaxShadowViews; i++)
        {
            const ShadowView& view = g_shadowViews[i];
            if (view.input) stats.textureBytes += static_cast<int64_t>(view.input.width) * view.input.height * 16;
            if (view.mask) stats.textureBytes += static_cast<int64_t>(view.mask.width) * view.mask.height;
            if (g_debugViews[i].output) stats.textureBytes += static_cast<int64_t>(g_debugViews[i].output.width) * g_debugViews[i].output.height * 16;
        }

        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_stats = stats;
    }

    // Called at the start of every shadow event: new frame -> stats of the previous one published
    void BeginStatsFrame()
    {
        float frame = g_time.load();
        if (frame == g_statsFrame) return;

        if (g_statsFrame >= 0.0f)
            PublishStats();

        g_statsFrame = frame;
        g_frameBlasBuilds = g_frameRefits = g_frameRebuilds = g_framePosed = 0;
    }

    // A free timer set for this command list (none while all are in flight), with the total section started
    void BeginTimers()
    {
        PollTimers();

        g_currentTimers = nullptr;
        TimerSet& set = g_timerSets[g_timerNext];
        if (set.pending) return;

        for (auto& query : set.queries)
        {
            if (!query) query = g_device->createTimerQuery();
            if (!query) return;
        }

        set.frame = g_statsFrame;
        g_currentTimers = &set;
        g_timerNext = (g_timerNext + 1) % TimerSetCount;
        BeginSection(GpuTotal);
    }

    void EndTimers()
    {
        if (!g_currentTimers) return;
        EndSection(GpuTotal);
        g_currentTimers->pending = true;
        g_currentTimers = nullptr;
    }

    // Render thread: picks up a new output texture and the parameters of a view's debug view, returns false when it
    // isn't traced this frame
    bool UpdateDebugView(int index, DebugConstants& constants)
    {
        ID3D11Texture2D* output = nullptr;
        bool pending, enabled;
        {
            std::lock_guard<std::mutex> lock(g_shadowMutex);
            DebugViewRequest& request = g_debugRequests[index];
            pending = request.pending;
            if (pending)
            {
                output = request.output;
                request.output = nullptr;
                request.pending = false;
            }
            enabled = request.enabled;
            constants = request.constants;
        }

        DebugView& view = g_debugViews[index];

        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared texture may still be in use
            view = DebugView();

            if (output)
            {
                if (CreateSharedTexture(output, true, "debug view " + std::to_string(index), view.output))
                    Log("debug view " + std::to_string(index) + ": shared " + std::to_string(view.output.width) + "x" + std::to_string(view.output.height) + " output created");
                output->Release(); // reference taken in KSPRT_SetDebugView
            }
        }

        if (!enabled || !view.output)
            return false;

        constants.width = view.output.width;
        constants.height = view.output.height;
        return true;
    }

    // Render thread, after Unity rendered the ray origins: D3D11 copies them to the shared input, D3D12 computes the
    // mask, D3D11 copies it back into Unity's mask texture. The shared fence orders both directions on the GPU.
    void RenderShadows(int index)
    {
        if (CheckDeviceLost() || index < 0 || index >= MaxShadowViews)
            return;

        BeginStatsFrame();
        CollectRetired();

        ShadowConstants constants = {};
        if (!UpdateShadowView(index, constants))
            return;

        ShadowView& view = g_shadowViews[index];

        DebugConstants debugConstants = {};
        bool debug = UpdateDebugView(index, debugConstants);
        DebugView& debugView = g_debugViews[index];

        std::vector<MeshGeometry> ready;
        UpdateSceneReadbacks(ready);

        g_d3d11Context->CopyResource(view.input.shared11.Get(), view.input.unityTexture.Get());
        g_d3d11Context->Signal(g_fence11.Get(), ++g_fenceValue);
        g_d3d11Context->Flush(); // submit the copy and the signal now, D3D12 waits for them
        g_queue->Wait(g_fence12.Get(), g_fenceValue);

        g_commandList->open();
        BeginTimers();

        BuildScene(ready);
        if (!g_tlas)
        {
            EndTimers();
            g_commandList->close();
            g_device->executeCommandList(g_commandList);
            return;
        }

        // The TLAS build must finish before the rays, issued now since automatic barriers are off for the dispatch
        g_commandList->setAccelStructState(g_tlas, nvrhi::ResourceStates::AccelStructRead);
        g_commandList->commitBarriers();

        if (!view.bindings || view.boundScene != g_tlas.Get())
        {
            view.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.mask.texture))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(ShadowConstants))),
                g_shadowLayout);
            view.boundScene = g_tlas.Get();
        }

        if (debug && (!debugView.bindings || debugView.boundScene != g_tlas.Get()))
        {
            debugView.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, debugView.output.texture))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(DebugConstants))),
                g_debugLayout);
            debugView.boundScene = g_tlas.Get();
        }
        debug = debug && debugView.bindings;

        g_commandList->setEnableAutomaticBarriers(false); // shared textures, see CreateSharedTexture
        BeginSection(GpuShadows);
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_shadowPipeline).addBindingSet(view.bindings));
        g_commandList->setPushConstants(&constants, sizeof(constants));
        g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);
        EndSection(GpuShadows);

        if (debug)
        {
            BeginSection(GpuDebug);
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_debugPipeline).addBindingSet(debugView.bindings));
            g_commandList->setPushConstants(&debugConstants, sizeof(debugConstants));
            g_commandList->dispatch((debugConstants.width + 7) / 8, (debugConstants.height + 7) / 8);
            EndSection(GpuDebug);
        }

        g_commandList->setEnableAutomaticBarriers(true);
        EndTimers();
        g_commandList->close();
        g_device->executeCommandList(g_commandList);

        g_queue->Signal(g_fence12.Get(), ++g_fenceValue);
        g_d3d11Context->Wait(g_fence11.Get(), g_fenceValue);
        g_d3d11Context->CopyResource(view.mask.unityTexture.Get(), view.mask.shared11.Get());
        if (debug)
            g_d3d11Context->CopyResource(debugView.output.unityTexture.Get(), debugView.output.shared11.Get());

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

// World debug view of a shadow view: Unity's output texture (ARGBFloat RenderTexture, GetNativeTexturePtr), adopted
// at the view's next shadow event. nullptr releases it.
KSPRT_EXPORT void KSPRT_SetDebugView(int view, void* outputTexture)
{
    if (view < 0 || view >= MaxShadowViews) return;

    auto* output = static_cast<ID3D11Texture2D*>(outputTexture);
    if (output) output->AddRef();

    std::lock_guard<std::mutex> lock(g_shadowMutex);
    DebugViewRequest& request = g_debugRequests[view];
    if (request.output) request.output->Release();
    request.output = output;
    request.pending = true;
}

// Per frame debug view parameters (main thread). enabled = 0 stops tracing it. projection: P[0][0], P[1][1], P[0][2],
// P[1][2]; cameraPos: xyz + near plane; cameraToWorld: 3x3 rotation, row major.
KSPRT_EXPORT void KSPRT_SetDebugParams(int view, int enabled, int mode, const float* projection, const float* cameraPos, const float* cameraToWorld,
                                       float lightX, float lightY, float lightZ, float maxDistance, float shadowMaxDistance)
{
    if (view < 0 || view >= MaxShadowViews) return;

    std::lock_guard<std::mutex> lock(g_shadowMutex);
    DebugViewRequest& request = g_debugRequests[view];
    request.enabled = enabled != 0;
    if (!request.enabled || !projection || !cameraPos || !cameraToWorld) return;

    DebugConstants& c = request.constants;
    memcpy(c.projection, projection, sizeof(c.projection));
    memcpy(c.cameraPos, cameraPos, sizeof(c.cameraPos));
    for (int row = 0; row < 3; row++)
    {
        for (int column = 0; column < 3; column++)
            c.cameraToWorld[row * 4 + column] = cameraToWorld[row * 3 + column];
        c.cameraToWorld[row * 4 + 3] = 0.0f;
    }
    c.lightDir[0] = lightX;
    c.lightDir[1] = lightY;
    c.lightDir[2] = lightZ;
    c.maxDistance = maxDistance;
    c.shadowMaxDistance = shadowMaxDistance;
    c.mode = static_cast<uint32_t>(mode);
}

// Registers a mesh (main thread): Unity's vertex buffer holding the positions (Mesh.GetNativeVertexBufferPtr of the
// position stream) and index buffer, with the layout. positionFormat: 0 = float3, 1 = half4. submeshes: index start,
// index count, base vertex per submesh. Read back and built into a BLAS on the render thread over the next frames.
// Ids are never reused.
KSPRT_EXPORT void KSPRT_RegisterMesh(int id, void* vertexBuffer, void* indexBuffer, int vertexCount, int stride, int positionOffset,
                                     int positionFormat, int index32, int submeshCount, const int* submeshes)
{
    if (!vertexBuffer || !indexBuffer || submeshCount <= 0 || !submeshes) return;

    MeshRequest request;
    request.id = id;
    request.vertexBuffer = static_cast<ID3D11Buffer*>(vertexBuffer); // ComPtr assignment: AddRef
    request.indexBuffer = static_cast<ID3D11Buffer*>(indexBuffer);
    request.vertexCount = vertexCount;
    request.stride = stride;
    request.positionOffset = positionOffset;
    request.positionFormat = positionFormat;
    request.index32 = index32 != 0;
    request.submeshes.assign(submeshes, submeshes + submeshCount * 3);

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_meshRequests.push_back(std::move(request));
}

// Registers a skinned mesh (main thread): bind pose positions (float3 per vertex), 4 bone indices and weights per
// vertex, and its triangle indices (all submeshes, base vertex applied). Copied.
KSPRT_EXPORT void KSPRT_RegisterSkinnedMesh(int id, const float* positions, const int* boneIndices, const float* boneWeights, int vertexCount,
                                            const int* indices, int indexCount)
{
    if (!positions || !boneIndices || !boneWeights || !indices || vertexCount <= 0 || indexCount < 3) return;

    if (!IsSane(positions, static_cast<size_t>(vertexCount) * 3, 1e7f) || !IsSane(boneWeights, static_cast<size_t>(vertexCount) * 4, 1e3f))
    {
        Log("scene: skinned mesh " + std::to_string(id) + " has non-finite or huge positions or weights, not used");
        return;
    }

    SkinnedMeshData data;
    data.id = id;
    data.vertexCount = static_cast<uint32_t>(vertexCount);
    data.positions.assign(positions, positions + vertexCount * 3);
    data.boneIndices.assign(boneIndices, boneIndices + vertexCount * 4);
    data.boneWeights.assign(boneWeights, boneWeights + vertexCount * 4);

    // Whole triangles with valid indices only: the BLAS build reads vertices at these indices
    int triangles = indexCount / 3;
    data.indices.reserve(static_cast<size_t>(triangles) * 3);
    for (int t = 0; t < triangles; t++)
    {
        const int* triangle = indices + t * 3;
        if (triangle[0] < 0 || triangle[1] < 0 || triangle[2] < 0 || triangle[0] >= vertexCount || triangle[1] >= vertexCount || triangle[2] >= vertexCount)
            continue;
        data.indices.insert(data.indices.end(), { static_cast<uint32_t>(triangle[0]), static_cast<uint32_t>(triangle[1]), static_cast<uint32_t>(triangle[2]) });
    }
    if (data.indices.empty()) return;

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_skinnedMeshRequests.push_back(std::move(data));
}

// A skinned renderer (main thread): its own posed copy of a skinned mesh, used by instances with this id once it has
// a pose. Released with KSPRT_ReleaseMesh.
KSPRT_EXPORT void KSPRT_CreateSkinnedInstance(int id, int meshId, int boneCount)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_skinnedInstanceRequests.push_back({ id, meshId, boneCount });
}

// Current bone matrices of a skinned instance (main thread, every frame): boneCount 3x4 row major matrices, bind pose
// to the renderer's space without scale
KSPRT_EXPORT void KSPRT_SetSkinnedPose(int id, const float* matrices, int boneCount)
{
    if (!matrices || boneCount <= 0) return;

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_poses[id].assign(matrices, matrices + boneCount * 12);
}

KSPRT_EXPORT void KSPRT_ReleaseMesh(int id)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_meshReleases.push_back(id);
}

// Replaces the instance list (main thread, once per frame), used by the next TLAS build
KSPRT_EXPORT void KSPRT_SetInstances(const InstanceData* instances, int count)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_instances.assign(instances, instances + (count > 0 && instances ? count : 0));
    g_instancesGeneration++;
}

// Enables the D3D12 debug layer for the next KSPRT_Initialize (slow, development only)
KSPRT_EXPORT void KSPRT_SetDebugLayer(bool enabled)
{
    g_debugLayer = enabled;
}

// Skinned BLASes refit every frame (true) or fully rebuilt every frame (false, slower, for diagnostics)
KSPRT_EXPORT void KSPRT_SetSkinnedRefit(bool enabled)
{
    g_skinnedRefit.store(enabled);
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

// Stats of the last complete frame (GPU times a few frames late). size: sizeof the caller's struct, for safety.
KSPRT_EXPORT bool KSPRT_GetStats(NativeStats* stats, int size)
{
    if (!stats || size != static_cast<int>(sizeof(NativeStats))) return false;

    std::lock_guard<std::mutex> lock(g_statsMutex);
    *stats = g_stats;
    return true;
}

// Pick tool: the index in C#'s instance list (KSPRT_SetInstances call number *generation) of a TLAS instance of the
// last TLAS build, -1 if unknown
KSPRT_EXPORT int KSPRT_GetTlasInput(int tlasIndex, int64_t* generation)
{
    std::lock_guard<std::mutex> lock(g_tlasInputsMutex);
    if (generation) *generation = static_cast<int64_t>(g_tlasInputsGeneration);
    if (tlasIndex < 0 || tlasIndex >= static_cast<int>(g_tlasInputs.size())) return -1;
    return g_tlasInputs[tlasIndex];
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
