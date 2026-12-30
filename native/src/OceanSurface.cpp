#include "OceanSurface.h"

#include <d3d11.h>
#include <wrl/client.h>

#include <cstring>

#include "OceanShade_cs.h"   // g_OceanShadeCS (fxc: D3D11)
#include "OceanSurface_cs.h" // g_OceanSurfaceCS

using Microsoft::WRL::ComPtr;

namespace OceanSurface
{
    namespace
    {
        // The render thread draws a frame while the main thread is already preparing the next one
        constexpr int FrameSlots = 8;
        Frame g_frames[FrameSlots];
        int g_nextFrame = 0;

        constexpr int InputCounts[Passes] = { Inputs, 4 }, OutputCounts[Passes] = { Outputs, 1 };

        ComPtr<ID3D11ComputeShader> g_shaders[Passes];
        ComPtr<ID3D11Buffer> g_constants;
        ComPtr<ID3D11SamplerState> g_samplers[2];
        // The views of the last frame's textures. They keep a reference: a texture's address isn't used again meanwhile
        struct Input { void* texture = nullptr; ComPtr<ID3D11ShaderResourceView> view; } g_inputs[Passes][Inputs];
        struct Output { void* texture = nullptr; ComPtr<ID3D11UnorderedAccessView> view; } g_outputs[Passes][Outputs];
        const char* g_error = "";
        bool g_failed = false;

        constexpr UINT ConstantsSize = sizeof(Frame::constants) + sizeof(Frame::size);
        static_assert(ConstantsSize % 16 == 0, "constant buffers are made of float4");

        // Unity's render textures are typeless
        DXGI_FORMAT Typed(DXGI_FORMAT format)
        {
            switch (format)
            {
            case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
            case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
            case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
            case DXGI_FORMAT_R16_TYPELESS: return DXGI_FORMAT_R16_FLOAT;
            case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
            case DXGI_FORMAT_R8_TYPELESS: return DXGI_FORMAT_R8_UNORM;
            default: return format;
            }
        }

        bool Fail(const char* error)
        {
            if (!g_failed) g_error = error;
            g_failed = true;
            return false;
        }

        bool Create(ID3D11Device* device)
        {
            if (g_shaders[Surface]) return true;
            if (FAILED(device->CreateComputeShader(g_OceanShadeCS, sizeof(g_OceanShadeCS), nullptr, &g_shaders[Shade])) ||
                FAILED(device->CreateComputeShader(g_OceanSurfaceCS, sizeof(g_OceanSurfaceCS), nullptr, &g_shaders[Surface])))
                return Fail("its shaders can't be created");
            const D3D11_BUFFER_DESC buffer = { ConstantsSize, D3D11_USAGE_DYNAMIC, D3D11_BIND_CONSTANT_BUFFER, D3D11_CPU_ACCESS_WRITE, 0, 0 };
            D3D11_SAMPLER_DESC sampler = {};
            sampler.Filter = D3D11_FILTER_ANISOTROPIC;
            sampler.MaxAnisotropy = 2; // Scatterer's
            sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_WRAP;
            sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
            sampler.MaxLOD = D3D11_FLOAT32_MAX;
            HRESULT result = device->CreateBuffer(&buffer, nullptr, &g_constants);
            if (SUCCEEDED(result)) result = device->CreateSamplerState(&sampler, &g_samplers[0]);
            sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            sampler.MaxAnisotropy = 1;
            sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            if (SUCCEEDED(result)) result = device->CreateSamplerState(&sampler, &g_samplers[1]);
            if (FAILED(result))
            {
                for (auto& shader : g_shaders) shader.Reset();
                return Fail("its buffers can't be created");
            }
            return true;
        }

        bool UpdateInput(ID3D11Device* device, Input& input, void* texture)
        {
            if (input.texture == texture && input.view) return true;
            input = Input();
            ID3D11Resource* resource = static_cast<ID3D11Resource*>(texture);
            D3D11_SHADER_RESOURCE_VIEW_DESC desc = {};
            ComPtr<ID3D11Texture2D> flat;
            ComPtr<ID3D11Texture3D> volume;
            if (SUCCEEDED(resource->QueryInterface(IID_PPV_ARGS(&flat))))
            {
                D3D11_TEXTURE2D_DESC source;
                flat->GetDesc(&source);
                desc.Format = Typed(source.Format);
                desc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
                desc.Texture2D.MipLevels = UINT(-1);
            }
            else if (SUCCEEDED(resource->QueryInterface(IID_PPV_ARGS(&volume))))
            {
                D3D11_TEXTURE3D_DESC source;
                volume->GetDesc(&source);
                desc.Format = Typed(source.Format);
                desc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE3D;
                desc.Texture3D.MipLevels = UINT(-1);
            }
            else return Fail("an input isn't a texture");
            if (FAILED(device->CreateShaderResourceView(resource, &desc, &input.view))) return Fail("an input can't be read");
            input.texture = texture;
            return true;
        }

        bool UpdateOutput(ID3D11Device* device, Output& output, void* texture)
        {
            if (output.texture == texture && output.view) return true;
            output = Output();
            ComPtr<ID3D11Texture2D> flat;
            if (FAILED(static_cast<ID3D11Resource*>(texture)->QueryInterface(IID_PPV_ARGS(&flat)))) return Fail("an output isn't a texture");
            D3D11_TEXTURE2D_DESC source;
            flat->GetDesc(&source);
            D3D11_UNORDERED_ACCESS_VIEW_DESC desc = {};
            desc.Format = Typed(source.Format);
            desc.ViewDimension = D3D11_UAV_DIMENSION_TEXTURE2D;
            if (FAILED(device->CreateUnorderedAccessView(flat.Get(), &desc, &output.view))) return Fail("an output can't be written");
            output.texture = texture;
            return true;
        }
    }

    void* Commit(const Frame* frame, int size)
    {
        if (!frame || size != static_cast<int>(sizeof(Frame))) return nullptr;
        const uint32_t pass = frame->size[2];
        if (pass >= Passes) return nullptr;
        for (int i = 0; i < InputCounts[pass]; i++) if (!frame->inputs[i]) return nullptr;
        for (int i = 0; i < OutputCounts[pass]; i++) if (!frame->outputs[i]) return nullptr;
        Frame& slot = g_frames[g_nextFrame];
        g_nextFrame = (g_nextFrame + 1) % FrameSlots;
        slot = *frame;
        return &slot;
    }

    void Render(ID3D11Device* device, ID3D11DeviceContext* context, const void* data)
    {
        if (!device || !context || !data || g_failed || !Create(device)) return;
        const Frame& frame = *static_cast<const Frame*>(data);
        const uint32_t pass = frame.size[2];
        for (int i = 0; i < InputCounts[pass]; i++) if (!UpdateInput(device, g_inputs[pass][i], frame.inputs[i])) return;
        for (int i = 0; i < OutputCounts[pass]; i++) if (!UpdateOutput(device, g_outputs[pass][i], frame.outputs[i])) return;

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (FAILED(context->Map(g_constants.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) return;
        memcpy(mapped.pData, frame.constants, sizeof(frame.constants));
        memcpy(static_cast<char*>(mapped.pData) + sizeof(frame.constants), frame.size, sizeof(frame.size));
        context->Unmap(g_constants.Get(), 0);

        // Unity's state, given back after: its compute stage, and its render targets, which can't be read while bound
        ID3D11RenderTargetView* targets[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT] = {};
        ID3D11DepthStencilView* depthStencil = nullptr;
        ID3D11ComputeShader* shader = nullptr;
        ID3D11ShaderResourceView* oldInputs[Inputs] = {};
        ID3D11UnorderedAccessView* oldOutputs[Outputs] = {};
        ID3D11Buffer* oldConstants = nullptr;
        ID3D11SamplerState* oldSamplers[2] = {};
        context->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, targets, &depthStencil);
        context->CSGetShader(&shader, nullptr, nullptr);
        context->CSGetShaderResources(0, Inputs, oldInputs);
        context->CSGetUnorderedAccessViews(0, Outputs, oldOutputs);
        context->CSGetConstantBuffers(0, 1, &oldConstants);
        context->CSGetSamplers(0, 2, oldSamplers);

        ID3D11ShaderResourceView* inputs[Inputs];
        ID3D11UnorderedAccessView* outputs[Outputs];
        for (int i = 0; i < Inputs; i++) inputs[i] = i < InputCounts[pass] ? g_inputs[pass][i].view.Get() : nullptr;
        for (int i = 0; i < Outputs; i++) outputs[i] = i < OutputCounts[pass] ? g_outputs[pass][i].view.Get() : nullptr;
        const UINT keep[Outputs] = { UINT(-1), UINT(-1) };
        context->OMSetRenderTargets(0, nullptr, nullptr);
        context->CSSetShader(g_shaders[pass].Get(), nullptr, 0);
        context->CSSetUnorderedAccessViews(0, Outputs, outputs, keep);
        context->CSSetShaderResources(0, Inputs, inputs);
        context->CSSetConstantBuffers(0, 1, g_constants.GetAddressOf());
        ID3D11SamplerState* samplers[2] = { g_samplers[0].Get(), g_samplers[1].Get() };
        context->CSSetSamplers(0, 2, samplers);
        context->Dispatch((frame.size[0] + 7) / 8, (frame.size[1] + 7) / 8, 1);

        context->CSSetUnorderedAccessViews(0, Outputs, oldOutputs, keep);
        context->CSSetShaderResources(0, Inputs, oldInputs);
        context->CSSetConstantBuffers(0, 1, &oldConstants);
        context->CSSetSamplers(0, 2, oldSamplers);
        context->CSSetShader(shader, nullptr, 0);
        context->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, targets, depthStencil);
        for (ID3D11RenderTargetView* target : targets) if (target) target->Release();
        for (ID3D11ShaderResourceView* view : oldInputs) if (view) view->Release();
        for (ID3D11UnorderedAccessView* view : oldOutputs) if (view) view->Release();
        for (ID3D11SamplerState* sampler : oldSamplers) if (sampler) sampler->Release();
        if (depthStencil) depthStencil->Release();
        if (shader) shader->Release();
        if (oldConstants) oldConstants->Release();
    }

    void Release()
    {
        for (auto& pass : g_inputs) for (Input& input : pass) input = Input();
        for (auto& pass : g_outputs) for (Output& output : pass) output = Output();
        for (auto& shader : g_shaders) shader.Reset();
        g_constants.Reset();
        for (auto& sampler : g_samplers) sampler.Reset();
        g_failed = false;
    }

    const char* TakeError()
    {
        const char* error = g_error;
        g_error = "";
        return error;
    }
}
