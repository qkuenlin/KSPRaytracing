// The ocean surface (depth, waves' normals) of a Scatterer that doesn't give its own, for the RT water reflections and
// the upscalers (OceanSurface.hlsl), and its ocean under the ray traced shadows (OceanShade.hlsl). On Unity's D3D11
// device: everything they read and write is there.

#pragma once

#include <cstdint>

struct ID3D11Device;
struct ID3D11DeviceContext;

namespace OceanSurface
{
    constexpr int Inputs = 7, Outputs = 2;

    enum Pass { Surface, Shade, Passes };

    // Keep in sync with OceanSurface.hlsl's and OceanShade.hlsl's Constants and NativePlugin.cs' OceanSurfaceFrame
    struct Frame
    {
        // ID3D11Resource. Surface: ocean depth, scene depth, maps 1 to 4, variance; depth, normals.
        // Shade: image, shadowed ocean, shadow mask, positions; image
        void* inputs[Inputs];
        void* outputs[Outputs];
        float constants[44];
        uint32_t size[4]; // width, height, Pass
    };

    // Main thread: the frame kept for its render event, whose data it returns (null: refused)
    void* Commit(const Frame* frame, int size);

    // Render thread
    void Render(ID3D11Device* device, ID3D11DeviceContext* context, const void* data);
    void Release();

    // Empty, or why it doesn't run (reported once)
    const char* TakeError();
}
