// DLSS Ray Reconstruction's output (linear) back to the image KSP draws: display referred, gamma space
// (RayReconstruction.cpp, the inverse of RayReconstructionInputs.hlsl's). The engines' heat haze on the way (HeatHaze.cs): left
// out of the noisy image, whose pixels it moves away from their depth, motion and material, it moves the clean one's here.

Texture2D<float4> Linear : register(t0);
Texture2D<float2> Distortion : register(t1); // render resolution: the UV shown instead of the pixel's own, negative: its own
RWTexture2D<float4> Output : register(u0);

struct Constants
{
    uint width; // the output's
    uint height;
    uint renderWidth;
    uint renderHeight;
    float2 jitter; // render pixels: the image is moved by it
    uint flags;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const uint Distorted = 1; // there is a Distortion this frame
static const uint Raw = 2; // before the image effects: beyond white too

// How far, in UV
float2 OffsetAt(int2 pixel)
{
    const int2 size = int2(g_Constants.renderWidth, g_Constants.renderHeight);
    pixel = clamp(pixel, 0, size - 1);
    const float2 uv = Distortion[pixel];
    return all(uv >= 0.0) && all(uv <= 1.0) ? uv - (pixel + 0.5) / size : 0.0;
}

float3 LinearAt(float2 position)
{
    const int2 last = int2(g_Constants.width, g_Constants.height) - 1;
    const int2 corner = (int2)floor(position);
    const float2 f = position - corner;
    const float3 a = Linear[clamp(corner, 0, last)].rgb, b = Linear[clamp(corner + int2(1, 0), 0, last)].rgb;
    const float3 c = Linear[clamp(corner + int2(0, 1), 0, last)].rgb, d = Linear[clamp(corner + int2(1, 1), 0, last)].rgb;
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;
    float3 color = Linear[id.xy].rgb;
    if ((g_Constants.flags & Distorted) != 0)
    {
        const float2 size = float2(g_Constants.width, g_Constants.height);
        const float2 position = (id.xy + 0.5) / size * float2(g_Constants.renderWidth, g_Constants.renderHeight) + g_Constants.jitter - 0.5;
        const int2 corner = (int2)floor(position);
        const float2 f = position - corner;
        const float2 offset = lerp(lerp(OffsetAt(corner), OffsetAt(corner + int2(1, 0)), f.x),
                                   lerp(OffsetAt(corner + int2(0, 1)), OffsetAt(corner + int2(1, 1)), f.x), f.y);
        if (any(abs(offset * size) > 0.02)) color = LinearAt(id.xy + offset * size);
    }
    color = (g_Constants.flags & Raw) != 0 ? max(color, 0.0) : saturate(color);
    Output[id.xy] = float4(all(isfinite(color)) ? pow(color, 1.0 / 2.2) : 0.0, 1.0);
}
