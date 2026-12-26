// See RayReconstruction.h. Windows SDK D3D12 headers here, never mixed with DirectX-Headers' in the same translation unit.

#include "RayReconstruction.h"

#include <windows.h>
#include <d3d12.h>

#include "ComputePass.h"

#include <algorithm>
#include <cstring>

#include "RayReconstructionInputs.h"
#include "RayReconstructionOutput.h"
#include "HighlightGlow.h"

using Microsoft::WRL::ComPtr;

namespace
{
    constexpr uint32_t InputSrvs = 10;  // RayReconstructionInputs.hlsl: t0 to t9
    constexpr uint32_t InputUavs = 8;   // u0 to u7
    constexpr uint32_t ConstantCount = 12;

    // RayReconstructionInputs.hlsl
    struct InputConstants
    {
        float cameraPos0[3];
        uint32_t flags0;
        float cameraPos1[3];
        uint32_t flags1;
        uint32_t width, height;
        float cameraNear, cameraFar;
    };
    static_assert(sizeof(InputConstants) == ConstantCount * 4, "RayReconstructionInputs.hlsl's Constants");
    constexpr uint32_t ViewValid = 1, ViewRays = 2;

    // HighlightGlow.hlsl
    struct GlowConstants
    {
        uint32_t width, height, renderWidth, renderHeight;
        float jitter[2];
        float falloff;
        uint32_t padding;
        float cameraPos[3];
    };
    static_assert(sizeof(GlowConstants) <= ConstantCount * 4, "the root signature's constants");

    // What the inputs' pass writes, in its UAVs' order
    enum Target { LinearColor, DiffuseAlbedo, SpecularAlbedo, NormalRoughness, LinearDepth, HitDistance, InputTargets, LinearOutput = InputTargets, TargetCount };
    constexpr DXGI_FORMAT TargetFormats[TargetCount] = {
        DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT,
        DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT_R16_FLOAT, DXGI_FORMAT_R16G16B16A16_FLOAT };
}

namespace Upscaling
{
    struct RayReconstructionPasses::Objects
    {
        ComputePasses passes;
        ComPtr<ID3D12PipelineState> inputs, output, glow;
        ComPtr<ID3D12Resource> targets[TargetCount]; // between two frames: NON_PIXEL_SHADER_RESOURCE, LinearOutput UNORDERED_ACCESS
        Size size;

        bool CreatePipelines(ID3D12Device* device)
        {
            return passes.Create(device, ConstantCount, InputSrvs, InputUavs, 3) &&
                   passes.CreatePipeline(device, g_RayReconstructionInputsCS, sizeof(g_RayReconstructionInputsCS), inputs) &&
                   passes.CreatePipeline(device, g_RayReconstructionOutputCS, sizeof(g_RayReconstructionOutputCS), output) &&
                   passes.CreatePipeline(device, g_HighlightGlowCS, sizeof(g_HighlightGlowCS), glow);
        }

        // The size changed: the upscale's context too, the GPU was waited for (Upscaler::EnsureContext)
        bool CreateTargets(ID3D12Device* device, const Size& newSize)
        {
            if (targets[0] && size == newSize) return true;
            if (targets[0]) WaitIdle();
            for (auto& target : targets) target.Reset();
            size = newSize;
            for (int i = 0; i < TargetCount; i++)
            {
                D3D12_HEAP_PROPERTIES properties = {};
                properties.Type = D3D12_HEAP_TYPE_DEFAULT;
                D3D12_RESOURCE_DESC desc = {};
                desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
                desc.Width = i == LinearOutput ? size.displayW : size.renderW;
                desc.Height = i == LinearOutput ? size.displayH : size.renderH;
                desc.DepthOrArraySize = desc.MipLevels = 1;
                desc.Format = TargetFormats[i];
                desc.SampleDesc.Count = 1;
                desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
                const D3D12_RESOURCE_STATES state = i == LinearOutput ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
                if (FAILED(device->CreateCommittedResource(&properties, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr, IID_PPV_ARGS(&targets[i]))))
                {
                    for (auto& target : targets) target.Reset();
                    return false;
                }
            }
            return true;
        }
    };

    RayReconstructionPasses::RayReconstructionPasses() = default;
    RayReconstructionPasses::~RayReconstructionPasses() = default;

    void RayReconstructionPasses::Release()
    {
        m_objects.reset();
        m_failed = false;
    }

    bool RayReconstructionPasses::Prepare(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size,
                                          const Frame& frame, const GuideView& main, const GuideView* iva, Resources& resources)
    {
        if (m_failed) return false;
        if (!m_objects)
        {
            m_objects = std::make_unique<Objects>();
            if (!m_objects->CreatePipelines(device)) m_failed = true;
        }
        if (m_failed || !m_objects->CreateTargets(device, size))
        {
            Log("ray reconstruction: its passes or textures can't be created");
            m_objects.reset();
            m_failed = true;
            return false;
        }
        Objects& o = *m_objects;

        const uint32_t table = o.passes.Table(device, frameIndex, 0);
        const GuideView none;
        const GuideView* views[2] = { &main, iva ? iva : &none };
        o.passes.Srv(device, table, 0, resources[Slot::Color]);
        o.passes.Srv(device, table, 1, resources[Slot::Depth]);
        for (uint32_t i = 0; i < 2; i++)
        {
            o.passes.Srv(device, table, 2 + i, views[i]->input);
            o.passes.Srv(device, table, 4 + i, views[i]->guide);
            o.passes.Srv(device, table, 6 + i, views[i]->albedo);
            o.passes.Srv(device, table, 8 + i, views[i]->specular);
            o.passes.Uav(device, table, InputTargets + i, views[i]->reflectionRays);
        }
        for (uint32_t i = 0; i < InputTargets; i++) o.passes.Uav(device, table, i, o.targets[i].Get());

        InputConstants constants = {};
        memcpy(constants.cameraPos0, main.cameraPos, sizeof(constants.cameraPos0));
        memcpy(constants.cameraPos1, views[1]->cameraPos, sizeof(constants.cameraPos1));
        constants.flags0 = ViewValid | (main.reflectionRays ? ViewRays : 0);
        constants.flags1 = iva ? ViewValid | (iva->reflectionRays ? ViewRays : 0) : 0;
        constants.width = size.renderW;
        constants.height = size.renderH;
        constants.cameraNear = std::max(frame.cameraNear, 1e-3f);
        constants.cameraFar = std::max(frame.cameraFar, constants.cameraNear * 2.0f);

        D3D12_RESOURCE_BARRIER barriers[InputTargets];
        for (int i = 0; i < InputTargets; i++)
            barriers[i] = Transition(o.targets[i].Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        list->ResourceBarrier(InputTargets, barriers);
        o.passes.Run(list, table, o.inputs.Get(), &constants, ConstantCount, size.renderW, size.renderH);
        for (auto& barrier : barriers) std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
        list->ResourceBarrier(InputTargets, barriers);

        m_guides.diffuseAlbedo = o.targets[DiffuseAlbedo].Get();
        m_guides.specularAlbedo = o.targets[SpecularAlbedo].Get();
        m_guides.normalRoughness = o.targets[NormalRoughness].Get();
        m_guides.linearDepth = o.targets[LinearDepth].Get();
        m_guides.specularHitDistance = o.targets[HitDistance].Get();
        // The camera of the nearest surfaces, the ones whose reflections move the most
        const GuideView& camera = iva ? *iva : main;
        memcpy(m_guides.worldToView, camera.worldToView, sizeof(m_guides.worldToView));
        memcpy(m_guides.viewToClip, camera.viewToClip, sizeof(m_guides.viewToClip));
        resources.guides = &m_guides;
        resources.textures[static_cast<int>(Slot::Color)] = o.targets[LinearColor].Get();
        resources.textures[static_cast<int>(Slot::Output)] = o.targets[LinearOutput].Get();
        return true;
    }

    void RayReconstructionPasses::Resolve(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size,
                                          ID3D12Resource* output)
    {
        Objects& o = *m_objects;
        const uint32_t table = o.passes.Table(device, frameIndex, 1);
        o.passes.Srv(device, table, 0, o.targets[LinearOutput].Get());
        o.passes.Uav(device, table, 0, output);

        D3D12_RESOURCE_BARRIER barrier = Transition(o.targets[LinearOutput].Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        list->ResourceBarrier(1, &barrier);
        const uint32_t constants[2] = { size.displayW, size.displayH };
        o.passes.Run(list, table, o.output.Get(), constants, 2, size.displayW, size.displayH);
        std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
        list->ResourceBarrier(1, &barrier);
    }

    void RayReconstructionPasses::Glow(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size,
                                       const Frame& frame, const GuideView& view, ID3D12Resource* glow, ID3D12Resource* glowDepth,
                                       ID3D12Resource* depth, ID3D12Resource* output)
    {
        Objects& o = *m_objects;
        const uint32_t table = o.passes.Table(device, frameIndex, 2);
        o.passes.Srv(device, table, 0, glow);
        o.passes.Srv(device, table, 1, view.input);
        o.passes.Srv(device, table, 2, view.guide);
        o.passes.Srv(device, table, 3, glowDepth);
        o.passes.Srv(device, table, 4, depth);
        o.passes.Uav(device, table, 0, output);

        GlowConstants constants = { size.displayW, size.displayH, size.renderW, size.renderH, { frame.jitterX, frame.jitterY }, frame.glowFalloff };
        memcpy(constants.cameraPos, view.cameraPos, sizeof(constants.cameraPos));

        // After the resolve
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        barrier.UAV.pResource = output;
        list->ResourceBarrier(1, &barrier);
        o.passes.Run(list, table, o.glow.Get(), &constants, sizeof(constants) / 4, size.displayW, size.displayH);
    }
}
