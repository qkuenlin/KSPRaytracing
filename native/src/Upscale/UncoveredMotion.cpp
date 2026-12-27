// See UncoveredMotion.h. Windows SDK D3D12 headers here, never mixed with DirectX-Headers' in the same translation unit.

#include "UncoveredMotion.h"

#include <windows.h>
#include <d3d12.h>

#include "ComputePass.h"

#include <utility>

#include "UpscaleUncovered.h"

namespace
{
    // UpscaleUncovered.hlsl
    struct UncoveredConstants
    {
        uint32_t width, height;
        float motionScale[2];
        uint32_t hasPrevious;
    };
    constexpr uint32_t ConstantCount = sizeof(UncoveredConstants) / 4;

    bool CreateTexture(ID3D12Device* device, uint32_t width, uint32_t height, DXGI_FORMAT format, Microsoft::WRL::ComPtr<ID3D12Resource>& texture)
    {
        D3D12_HEAP_PROPERTIES properties = {};
        properties.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC desc = {};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = width;
        desc.Height = height;
        desc.DepthOrArraySize = desc.MipLevels = 1;
        desc.Format = format;
        desc.SampleDesc.Count = 1;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        return SUCCEEDED(device->CreateCommittedResource(&properties, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE,
                                                         nullptr, IID_PPV_ARGS(texture.ReleaseAndGetAddressOf())));
    }
}

namespace Upscaling
{
    struct UncoveredMotion::Objects
    {
        ComputePasses passes;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> pipeline;
        // Between two frames: NON_PIXEL_SHADER_RESOURCE
        Microsoft::WRL::ComPtr<ID3D12Resource> motion;
        Microsoft::WRL::ComPtr<ID3D12Resource> surfaces[2]; // this frame's and the previous one's, in turn
        uint32_t width = 0, height = 0;
        int current = 0;
    };

    UncoveredMotion::UncoveredMotion() = default;
    UncoveredMotion::~UncoveredMotion() = default;

    void UncoveredMotion::Release()
    {
        m_objects.reset();
        m_failed = m_hasPrevious = false;
    }

    void UncoveredMotion::Prepare(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size,
                                  const Frame& frame, Resources& resources)
    {
        if (m_failed) return;
        if (m_objects && (m_objects->width != size.renderW || m_objects->height != size.renderH))
        {
            WaitIdle();
            Release();
        }
        if (!m_objects)
        {
            m_objects = std::make_unique<Objects>();
            Objects& made = *m_objects;
            made.width = size.renderW;
            made.height = size.renderH;
            if (!made.passes.Create(device, ConstantCount, 3, 2, 1) ||
                !made.passes.CreatePipeline(device, g_UpscaleUncoveredCS, sizeof(g_UpscaleUncoveredCS), made.pipeline) ||

                !CreateTexture(device, size.renderW, size.renderH, DXGI_FORMAT_R16G16_FLOAT, made.motion) ||
                !CreateTexture(device, size.renderW, size.renderH, DXGI_FORMAT_R16G16B16A16_FLOAT, made.surfaces[0]) ||
                !CreateTexture(device, size.renderW, size.renderH, DXGI_FORMAT_R16G16B16A16_FLOAT, made.surfaces[1]))
            {
                Log("the uncovered pixels' motion can't be created: upscaling without it");
                m_objects.reset();
                m_failed = true;
                return;
            }
        }

        Objects& objects = *m_objects;

        ID3D12Resource* motion = objects.motion.Get();
        ID3D12Resource* current = objects.surfaces[objects.current].Get();
        const uint32_t table = objects.passes.Table(device, frameIndex, 0);
        objects.passes.Srv(device, table, 0, resources[Slot::Depth]);
        objects.passes.Srv(device, table, 1, resources[Slot::Motion]);
        objects.passes.Srv(device, table, 2, objects.surfaces[1 - objects.current].Get());
        objects.passes.Uav(device, table, 0, motion);
        objects.passes.Uav(device, table, 1, current);

        D3D12_RESOURCE_BARRIER barriers[2] = {
            Transition(motion, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS),

            Transition(current, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS) };
        list->ResourceBarrier(2, barriers);
        const UncoveredConstants constants = { size.renderW, size.renderH, { frame.motionScaleX, frame.motionScaleY },
                                               m_hasPrevious && !frame.reset ? 1u : 0u };
        objects.passes.Run(list, table, objects.pipeline.Get(), &constants, ConstantCount, size.renderW, size.renderH);
        for (D3D12_RESOURCE_BARRIER& barrier : barriers) std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
        list->ResourceBarrier(2, barriers);

        objects.current = 1 - objects.current;
        m_hasPrevious = true;
        resources.textures[static_cast<int>(Slot::Motion)] = motion;
    }
}
