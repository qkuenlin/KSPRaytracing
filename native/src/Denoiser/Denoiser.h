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

    // One frame of ReLAX or ReBLUR for a view's diffuse GI or its reflections (IndirectRays.hlsl): same camera
    // conventions and texture states as Frame. Diffuse and specular have their own instances.
    enum GIMode
    {
        GIRelax = 1, GIRelaxSh = 2, GIRelaxSpecular = 3, GIRelaxSpecularSh = 4,
        GIReblur = 5, GIReblurSh = 6, GIReblurSpecular = 7, GIReblurSpecularSh = 8,
    };
    inline bool IsSh(int mode) { return mode == GIRelaxSh || mode == GIRelaxSpecularSh || mode == GIReblurSh || mode == GIReblurSpecularSh; }
    inline bool IsSpecular(int mode) { return mode == GIRelaxSpecular || mode == GIRelaxSpecularSh || mode == GIReblurSpecular || mode == GIReblurSpecularSh; }
    inline bool IsReblur(int mode) { return mode >= GIReblur && mode <= GIReblurSpecularSh; }
    // ReBLUR's hit distance normalization (ReblurSettings::hitDistanceParameters, NRD's defaults): keep in sync with
    // IndirectRays.hlsl's ReblurHitDistParams
    constexpr float ReblurHitDistA = 3.0f, ReblurHitDistB = 0.1f, ReblurHitDistC = 20.0f;
    struct GIFrame
    {
        uint16_t width = 0, height = 0;
        float viewToClip[16], viewToClipPrev[16];
        float worldToView[16], worldToViewPrev[16];
        uint32_t frameIndex = 0;
        bool restart = false;
        int mode = GIRelax; // a change recreates the instance
        bool checkerboard = false; // checkerboardMode BLACK: the noisy inputs packed in the left half (IndirectRays.hlsl)

        // Tuning (NRD's defaults, anti-firefly on: one ray per pixel finds the sun and emissives)
        uint32_t maxAccumulatedFrameNum = 30;
        uint32_t maxFastAccumulatedFrameNum = 6;
        float prepassBlurRadius = 30.0f;
        bool antiFirefly = true;
        bool antilag = false; // ReLAX: NRD says start with it off (history resets where the input jumps), tune it carefully
        float disocclusionThreshold = 0.01f;

        ID3D12Resource* viewZ = nullptr;
        ID3D12Resource* normalRoughness = nullptr;
        ID3D12Resource* motion = nullptr;
        ID3D12Resource* in0 = nullptr;  // RGBA16F, IN_DIFF_RADIANCE_HITDIST, IN_DIFF_SH0, IN_SPEC_RADIANCE_HITDIST or IN_SPEC_SH0
        ID3D12Resource* in1 = nullptr;  // RGBA16F, IN_DIFF_SH1 or IN_SPEC_SH1 (SH modes)
        ID3D12Resource* out0 = nullptr; // RGBA16F, OUT_DIFF_RADIANCE_HITDIST, OUT_DIFF_SH0, OUT_SPEC_RADIANCE_HITDIST or OUT_SPEC_SH0
        ID3D12Resource* out1 = nullptr; // RGBA16F, OUT_DIFF_SH1 or OUT_SPEC_SH1 (SH modes)
        ID3D12Resource* validation = nullptr; // RGBA8, OUT_VALIDATION: NRD's debug overlay (enableValidation), null: off
    };

    bool DenoiseGI(int view, ID3D12Device* device, ID3D12CommandQueue* queue, ID3D12GraphicsCommandList* commandList,
                   const GIFrame& frame, std::string& error);

    // Releases one view's instances (SIGMA, ReLAX and ReBLUR), or every one (view < 0), before the device goes. Waits for the queue.
    void Destroy(int view = -1);
}
