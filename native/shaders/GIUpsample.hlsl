// GI traced below the render resolution (scale > 1, KSPRT_SetGIScale) and not denoised (raw rays, debug views): the low
// resolution result up to the GI output, edge aware (Upsample.hlsli). Denoised, GIResolve.hlsl upsamples and resolves
// in one pass instead. Output as the low resolution values: rgb = the GI in gamma space, w = 1, 0 on sky.

#include "Upsample.hlsli"

Texture2D<float4> Input : register(t0); // full resolution ray origins, w = linear view depth (0 on sky)
Texture2D<float4> Guide : register(t1); // full resolution world normals, w = 0 on sky
RWTexture2D<float4> Output : register(u0); // the GI output, full resolution
RWTexture2D<float4> Low : register(u1);    // the GI at low resolution

struct Constants
{
    uint width;     // full resolution
    uint height;
    uint lowWidth;
    uint lowHeight;
    uint scale;
    uint3 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    float4 guide = Guide[id.xy];
    if (input.w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Output[id.xy] = 0.0;
        return;
    }

    UpsampleTaps taps = UpsampleWeights(id.xy, input.w, normalize(guide.xyz), g_Constants.scale,
                                        uint2(g_Constants.lowWidth, g_Constants.lowHeight), uint2(g_Constants.width, g_Constants.height),
                                        Input, Guide, Low);
    float3 result = 0.0;
    [unroll]
    for (uint k = 0; k < 4; k++)
        if (taps.weight[k] > 0.0) result += Low[taps.texel[k]].rgb * taps.weight[k];
    Output[id.xy] = taps.found ? float4(result, 1.0) : 0.0;
}
