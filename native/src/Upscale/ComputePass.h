// A few small compute passes on Upscaling.cpp's own command list (RayReconstruction.cpp, InputsView.cpp): a root signature
// (constants, a table of SRVs then UAVs) and a heap with a table for each pass of each frame in flight. Included after
// d3d12.h (the Windows SDK's).

#pragma once

#include <wrl/client.h>

#include <cstdint>

#pragma comment(lib, "d3d12.lib")

namespace Upscaling
{
    constexpr uint32_t FramesInFlight = 3; // Upscaling.cpp's

    inline D3D12_RESOURCE_BARRIER Transition(ID3D12Resource* resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Transition.pResource = resource;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = before;
        barrier.Transition.StateAfter = after;
        return barrier;
    }

    class ComputePasses
    {
    public:
        // b0: 32 bit constants, t0.. and u0..: a table; passes: the tables of one frame
        bool Create(ID3D12Device* device, uint32_t constants, uint32_t srvs, uint32_t uavs, uint32_t passes)
        {
            m_srvs = srvs;
            m_uavs = uavs;
            m_passes = passes;
            D3D12_DESCRIPTOR_RANGE ranges[2] = {};
            ranges[0].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
            ranges[0].NumDescriptors = srvs;
            ranges[1].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
            ranges[1].NumDescriptors = uavs;
            ranges[1].OffsetInDescriptorsFromTableStart = srvs;
            D3D12_ROOT_PARAMETER parameters[2] = {};
            parameters[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
            parameters[0].Constants.Num32BitValues = constants;
            parameters[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
            parameters[1].DescriptorTable.NumDescriptorRanges = 2;
            parameters[1].DescriptorTable.pDescriptorRanges = ranges;
            D3D12_ROOT_SIGNATURE_DESC desc = {};
            desc.NumParameters = 2;
            desc.pParameters = parameters;
            Microsoft::WRL::ComPtr<ID3DBlob> blob, error;
            if (FAILED(D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &error)) ||
                FAILED(device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&m_rootSignature))))
                return false;

            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = {};
            heapDesc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
            heapDesc.NumDescriptors = FramesInFlight * passes * (srvs + uavs);
            heapDesc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
            if (FAILED(device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&m_heap)))) return false;
            m_descriptorSize = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            return true;
        }

        bool CreatePipeline(ID3D12Device* device, const void* shader, size_t size, Microsoft::WRL::ComPtr<ID3D12PipelineState>& pipeline)
        {
            D3D12_COMPUTE_PIPELINE_STATE_DESC desc = {};
            desc.pRootSignature = m_rootSignature.Get();
            desc.CS = { shader, size };
            return SUCCEEDED(device->CreateComputePipelineState(&desc, IID_PPV_ARGS(&pipeline)));
        }

        // The table of a pass in this frame, every descriptor null until set
        uint32_t Table(ID3D12Device* device, uint32_t frameIndex, uint32_t pass)
        {
            const uint32_t table = frameIndex % FramesInFlight * m_passes + pass;
            for (uint32_t i = 0; i < m_srvs; i++) Srv(device, table, i, nullptr);
            for (uint32_t i = 0; i < m_uavs; i++) Uav(device, table, i, nullptr);
            return table;
        }

        // The texture's own format, a null view without it
        void Srv(ID3D12Device* device, uint32_t table, uint32_t index, ID3D12Resource* resource)
        {
            D3D12_SHADER_RESOURCE_VIEW_DESC desc = {};
            desc.Format = Format(resource);
            desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            desc.Texture2D.MipLevels = 1;
            device->CreateShaderResourceView(resource, &desc, Cpu(table, index));
        }

        void Uav(ID3D12Device* device, uint32_t table, uint32_t index, ID3D12Resource* resource)
        {
            D3D12_UNORDERED_ACCESS_VIEW_DESC desc = {};
            desc.Format = Format(resource);
            desc.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
            device->CreateUnorderedAccessView(resource, nullptr, &desc, Cpu(table, m_srvs + index));
        }

        // 8 x 8 groups over width x height; constants: count 32 bit values
        void Run(ID3D12GraphicsCommandList* list, uint32_t table, ID3D12PipelineState* pipeline, const void* constants, uint32_t count,
                 uint32_t width, uint32_t height)
        {
            ID3D12DescriptorHeap* heaps[] = { m_heap.Get() };
            list->SetDescriptorHeaps(1, heaps);
            list->SetComputeRootSignature(m_rootSignature.Get());
            list->SetPipelineState(pipeline);
            list->SetComputeRoot32BitConstants(0, count, constants, 0);
            D3D12_GPU_DESCRIPTOR_HANDLE handle = m_heap->GetGPUDescriptorHandleForHeapStart();
            handle.ptr += static_cast<UINT64>(table) * (m_srvs + m_uavs) * m_descriptorSize;
            list->SetComputeRootDescriptorTable(1, handle);
            list->Dispatch((width + 7) / 8, (height + 7) / 8, 1);
        }

    private:
        // The bridge makes typeless textures for some of Unity's formats
        static DXGI_FORMAT Format(ID3D12Resource* resource)
        {
            const DXGI_FORMAT format = resource ? resource->GetDesc().Format : DXGI_FORMAT_R16G16B16A16_FLOAT;
            switch (format)
            {
            case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
            case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
            case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
            case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
            case DXGI_FORMAT_R16G16_TYPELESS: return DXGI_FORMAT_R16G16_FLOAT;
            case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
            default: return format;
            }
        }

        D3D12_CPU_DESCRIPTOR_HANDLE Cpu(uint32_t table, uint32_t index) const
        {
            D3D12_CPU_DESCRIPTOR_HANDLE handle = m_heap->GetCPUDescriptorHandleForHeapStart();
            handle.ptr += static_cast<SIZE_T>(table * (m_srvs + m_uavs) + index) * m_descriptorSize;
            return handle;
        }

        Microsoft::WRL::ComPtr<ID3D12RootSignature> m_rootSignature;
        Microsoft::WRL::ComPtr<ID3D12DescriptorHeap> m_heap;
        uint32_t m_srvs = 0, m_uavs = 0, m_passes = 0, m_descriptorSize = 0;
    };
}
