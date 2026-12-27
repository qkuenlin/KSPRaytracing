// See InputsView.h. Windows SDK D3D12 headers here, never mixed with DirectX-Headers' in the same translation unit.

#include "InputsView.h"

#include <windows.h>
#include <d3d12.h>

#include "ComputePass.h"

#include <algorithm>

#include "UpscaleInputsView.h"

namespace
{
    // UpscaleInputsView.hlsl
    struct ViewConstants
    {
        uint32_t width, height, renderWidth, renderHeight, view, flags;
        float cameraNear, cameraFar;
    };
    constexpr uint32_t ConstantCount = sizeof(ViewConstants) / 4;
}

namespace Upscaling
{
    struct InputsView::Objects
    {
        ComputePasses passes;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> pipeline;
    };

    InputsView::InputsView() = default;
    InputsView::~InputsView() = default;

    void InputsView::Release()
    {
        m_objects.reset();
        m_failed = false;
    }

    void InputsView::Draw(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                          int view, const Resources& resources, ID3D12Resource* output)
    {
        if (m_failed) return;
        if (!m_objects)
        {
            m_objects = std::make_unique<Objects>();
            if (!m_objects->passes.Create(device, ConstantCount, 8, 1, 1) ||
                !m_objects->passes.CreatePipeline(device, g_UpscaleInputsViewCS, sizeof(g_UpscaleInputsViewCS), m_objects->pipeline))
            {
                Log("upscale inputs' view: its pass can't be created");
                m_objects.reset();
                m_failed = true;
                return;
            }
        }
        ComputePasses& passes = m_objects->passes;
        const uint32_t table = passes.Table(device, frameIndex, 0);
        const Guides* guides = resources.guides;
        passes.Srv(device, table, 0, resources[Slot::Color]);
        passes.Srv(device, table, 1, guides ? guides->linearDepth : resources[Slot::Depth]);
        passes.Srv(device, table, 2, resources[Slot::Motion]);
        if (guides)
        {
            passes.Srv(device, table, 3, guides->diffuseAlbedo);
            passes.Srv(device, table, 4, guides->specularAlbedo);
            passes.Srv(device, table, 5, guides->normalRoughness);
            passes.Srv(device, table, 6, guides->specularHitDistance);
            passes.Srv(device, table, 7, guides->beforeLayers);
        }
        passes.Uav(device, table, 0, output);

        ViewConstants constants = { size.displayW, size.displayH, size.renderW, size.renderH, static_cast<uint32_t>(view), guides ? 1u : 0u };
        constants.cameraNear = std::max(frame.cameraNear, 1e-3f);
        constants.cameraFar = std::max(frame.cameraFar, constants.cameraNear * 2.0f);

        // The upscaler's writes first
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        barrier.UAV.pResource = output;
        list->ResourceBarrier(1, &barrier);
        passes.Run(list, table, m_objects->pipeline.Get(), &constants, ConstantCount, size.displayW, size.displayH);
    }
}
