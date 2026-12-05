// Shadow denoising with NVIDIA's NRD (SIGMA), through its NRI integration layer on our D3D12 device and queue.
// Kept in its own translation unit: NRI includes the Windows SDK's D3D12 headers, the rest of the plugin uses
// NVRHI's (DirectX-Headers), and the two must not meet in one file.

#pragma once

#include <stdint.h>
#include <string>

struct ID3D12Device;
struct ID3D12CommandQueue;
struct ID3D12GraphicsCommandList;
struct ID3D12Resource;

namespace Denoiser
{
    // NRD's version and normal encoding, for the log
    std::string LibraryInfo();

    // One frame of SIGMA for a view. Matrices in NRD's conventions: column vectors, column-major storage, non
    // jittered. Every texture is in the UNORDERED_ACCESS state and is left in it.
    struct Frame
    {
        uint16_t width = 0, height = 0;
        float viewToClip[16], viewToClipPrev[16];
        float worldToView[16], worldToViewPrev[16];
        float lightDirection[3]; // towards the light, world space
        uint32_t frameIndex = 0;
        bool restart = false;    // history cleared (new view, camera cut)

        // Tuning (NRD's defaults, except 7 stabilized frames instead of 5)
        float planeDistanceSensitivity = 0.02f; // SIGMA: allowed deviation from the local tangent plane
        uint32_t maxStabilizedFrameNum = 7;     // SIGMA: temporal stabilization frames, 0 = off, max 7
        float disocclusionThreshold = 0.01f;    // relative depth difference that drops the history
        float splitScreen = 0.0f;               // [0; 1] noisy input shown left of this fraction of the screen

        ID3D12Resource* viewZ = nullptr;           // R32F
        ID3D12Resource* normalRoughness = nullptr; // R10G10B10A2, NRD_FrontEnd_PackNormalAndRoughness
        ID3D12Resource* motion = nullptr;          // RGBA16F, pixelUvPrev = pixelUv + xy
        ID3D12Resource* penumbra = nullptr;        // R16F, SIGMA_FrontEnd_PackPenumbra
        ID3D12Resource* output = nullptr;          // R8, SIGMA_BackEnd_UnpackShadow to read; also SIGMA's history
    };

    // Records SIGMA into the command list (render thread), creating or resizing the view's instance as needed. NRD
    // binds its own descriptor heaps and pipelines: the caller restores its own state afterwards. Returns false with
    // the reason in error.
    bool Denoise(int view, ID3D12Device* device, ID3D12CommandQueue* queue, ID3D12GraphicsCommandList* commandList,
                 const Frame& frame, std::string& error);

    // Releases one view's instance, or every one (view < 0), before the device goes. Waits for the queue.
    void Destroy(int view = -1);
}
