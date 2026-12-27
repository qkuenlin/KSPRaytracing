// The upscale's inputs on the screen, for debugging (KSPRT_SetUpscaleInputsView): one or all of them in place of the upscaled
// image, the same textures the upscaler has just read (UpscaleInputsView.hlsl), as NVIDIA's own overlay does in the
// development DLLs. The upscaler runs as always: its history goes on.

#pragma once

#include "Upscaler.h"

namespace Upscaling
{
    class InputsView
    {
    public:
        InputsView();
        ~InputsView();

        // After the upscale; view: the C# side's Upscaling.InputView (not 0). resources: what the upscaler was given
        void Draw(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                  int view, const Resources& resources, ID3D12Resource* output);

        // The GPU done with it; or the device gone
        void Release();

    private:
        struct Objects;
        std::unique_ptr<Objects> m_objects;
        bool m_failed = false;
    };
}
