// A ray reconstruction's (DLSS RR) inputs and output around its evaluation, for Upscaling.cpp: the guides from the ray
// traced views' own textures (Plugin.cpp: ray origins, normals, G-buffer material, reflection rays), the noisy image in
// linear, and the linear result back to KSP's gamma space. Two compute passes, RayReconstructionInputs.hlsl and
// RayReconstructionOutput.hlsl.

#pragma once

#include "Upscaler.h"

#include <functional>

namespace Upscaling
{
    // A ray traced view of this frame, on the D3D12 device
    struct GuideView
    {
        // Simultaneous access textures in COMMON, the view's size
        ID3D12Resource* input = nullptr;    // ray origins, w = linear view depth (0: nothing traced)
        ID3D12Resource* guide = nullptr;    // world normal, w = 1 + smoothness
        ID3D12Resource* albedo = nullptr;   // GBuffer0
        ID3D12Resource* specular = nullptr; // GBuffer1
        // In UNORDERED_ACCESS, null when the reflections weren't traced: direction, w = hit distance
        ID3D12Resource* reflectionRays = nullptr;
        // The water's surface over the opaque scene, in NON_PIXEL_SHADER_RESOURCE, null without: world normal, w > 1.5
        ID3D12Resource* waterNormals = nullptr;
        bool waterReflected = false; // its reflections were traced: Slot::WaterReflections'
        uint32_t width = 0, height = 0;
        float cameraPos[3] = {};
        float worldToView[16] = {}, viewToClip[16] = {}; // row major, row vectors (Guides)
    };

    // Render thread: the view's textures (Plugin.cpp's view index), false when it wasn't traced this frame for a ray
    // reconstruction
    using GuideSource = std::function<bool(int view, GuideView& result)>;

    class RayReconstructionPasses
    {
    public:
        RayReconstructionPasses();
        ~RayReconstructionPasses();

        // Records the inputs' pass; views: the main camera's, and the IVA camera's or null. resources: the frame's, its color
        // and output replaced by the linear ones and its guides set. False when it can't (logged once)
        bool Prepare(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                     const GuideView& main, const GuideView* iva, Resources& resources);
        // Records the output's pass after the evaluation, into output (UNORDERED_ACCESS); distortion: Slot::Distortion's, null
        // without
        void Resolve(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                     ID3D12Resource* distortion, ID3D12Resource* output);

        // KSP's part glow over the resolved output (HighlightGlow.hlsl): glow, glowDepth and depth, their slots'; view: the
        // main camera's
        void Glow(ID3D12Device* device, ID3D12GraphicsCommandList* list, uint32_t frameIndex, const Size& size, const Frame& frame,
                  const GuideView& view, ID3D12Resource* glow, ID3D12Resource* glowDepth, ID3D12Resource* depth, ID3D12Resource* output);

        // The GPU done with them; or the device gone
        void Release();

    private:
        struct Objects;
        std::unique_ptr<Objects> m_objects;
        Guides m_guides;
        bool m_failed = false;
    };
}
