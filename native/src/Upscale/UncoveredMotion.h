// The motion without a history for the pixels something nearer has just moved off (UpscaleUncovered.hlsl), for Upscaling.cpp
// and the upscalers that ghost there without it (Upscaler::WantsUncoveredMotion).

#pragma once

#include "Upscaler.h"

namespace Upscaling
{
    class UncoveredMotion
    {
    public:
        UncoveredMotion();
        ~UncoveredMotion();

        // Before the upscale: its motion in place of the resources' (left as it is when it can't be made)
        void Prepare(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                     Resources& resources);

        // A frame without it: the next one has no previous
        void Skip() { m_hasPrevious = false; }

        // The GPU done with it; or the device gone
        void Release();

    private:
        struct Objects;
        std::unique_ptr<Objects> m_objects;
        bool m_failed = false, m_hasPrevious = false;
    };
}
