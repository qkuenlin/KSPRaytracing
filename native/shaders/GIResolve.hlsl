// Writes NRD ReLAX's or ReBLUR's denoised GI into the GI output at the render resolution (the format IndirectRays.hlsl writes when
// not denoised): rgb = radiance back in gamma space (as KSP renders), w = 1, 0 on sky.
// Traced below the render resolution (scale > 1): ReLAX's outputs are upsampled first (edge aware, Upsample.hlsli, as
// GIUpsample.hlsl), then resolved per render pixel, so the spherical gaussians meet each pixel's own normal, view and
// roughness rather than its traced pixel's.
// Radiance: as is. Diffuse SH: the denoised spherical gaussian resolved against the pixel's normal (recovers
// the normal map's detail the blur lost). Specular SH (the reflections): resolved with NRD_SG_ResolveSpecular
// against the pixel's normal, view direction and roughness (its G-buffer smoothness, 1 on the water: IndirectRays.hlsl
// leaves a water flag in Low's w).
// ReLAX's outputs are read through UAVs: they stay in the UNORDERED_ACCESS state NRD left them in.

// Compiled as DIFFUSE (the RTGI) or SPECULAR (the reflections), CMakeLists.txt's permutations.
#if !defined(DIFFUSE) == !defined(SPECULAR)
#error GIResolve.hlsl: define one of DIFFUSE or SPECULAR
#endif

#include "NRD.hlsli"
#include "Upsample.hlsli"

Texture2D<float4> Input : register(t0); // full resolution ray origins, w = linear view depth (0 on sky)
Texture2D<float4> Guide : register(t1); // full resolution world normals, w = 1 + smoothness (0 on sky)
RWTexture2D<float4> Output : register(u0);    // the GI output, full resolution
RWTexture2D<float4> RelaxOut0 : register(u1); // OUT_DIFF/SPEC_RADIANCE_HITDIST or OUT_DIFF/SPEC_SH0, trace resolution
RWTexture2D<float4> RelaxOut1 : register(u2); // OUT_DIFF/SPEC_SH1
RWTexture2D<float4> Low : register(u3);       // IndirectRays.hlsl's output at the trace resolution (the GI output
                                              // itself at scale 1): w > 0 where traced, SPECULAR: 2 on the water

struct Constants
{
    uint width;       // full resolution
    uint height;
    uint lowWidth;    // trace resolution
    uint lowHeight;
    uint sh;          // 1: ReLAX SH (diffuse or specular, as compiled)
    uint scale;       // render pixels per traced pixel (IndirectRays.hlsl)
    uint reblur;      // 1: ReBLUR's outputs, 0: ReLAX's
    uint padding;
    float3 cameraPos; // world space (specular SH's view direction)
    float padding2;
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
    float3 normal = normalize(guide.xyz);

    // ReLAX's outputs at this pixel: its own at full resolution (Low is the output itself: only this pixel is read),
    // the edge aware blend of its nearest traced pixels below. The packed values are linear in the radiance and SH.
    UpsampleTaps taps;
    if (g_Constants.scale <= 1)
    {
        taps.texel[0] = int2(id.xy);
        taps.weight[0] = 1.0;
        taps.found = Low[id.xy].w > 0.0;
        [unroll]
        for (uint i = 1; i < 4; i++) { taps.texel[i] = int2(id.xy); taps.weight[i] = 0.0; }
    }
    else
    {
        taps = UpsampleWeights(id.xy, input.w, normal, g_Constants.scale,
                               uint2(g_Constants.lowWidth, g_Constants.lowHeight), uint2(g_Constants.width, g_Constants.height),
                               Input, Guide, Low);
    }
    if (!taps.found)
    {
        Output[id.xy] = 0.0;
        return;
    }

    float4 out0 = 0.0, out1 = 0.0;
    float water = 0.0;
    [unroll]
    for (uint k = 0; k < 4; k++)
    {
        if (taps.weight[k] <= 0.0) continue;
        out0 += RelaxOut0[taps.texel[k]] * taps.weight[k];
        if (g_Constants.sh != 0) out1 += RelaxOut1[taps.texel[k]] * taps.weight[k];
        water += (Low[taps.texel[k]].w > 1.5 ? 1.0 : 0.0) * taps.weight[k];
    }

    float3 radiance;
    if (g_Constants.sh != 0)
    {
        NRD_SG sg;
        if (g_Constants.reblur != 0) sg = REBLUR_BackEnd_UnpackSh(out0, out1.xyz);
        else sg = RELAX_BackEnd_UnpackSh(out0, out1.xyz);
#ifdef SPECULAR
        float3 view = normalize(g_Constants.cameraPos - input.xyz);
        float smoothness = water > 0.5 ? 1.0 : saturate(guide.w - 1.0);
        float roughness = 1.0 - smoothness; // NRD's linear roughness: Unity's perceptual roughness
        radiance = NRD_SG_ResolveSpecular(sg, normal, view, roughness);
#else
        radiance = NRD_SG_ResolveDiffuse(sg, normal, normal, 1.0);
#endif
    }
    else
    {
        radiance = g_Constants.reblur != 0 ? REBLUR_BackEnd_UnpackRadianceAndNormHitDist(out0).rgb : RELAX_BackEnd_UnpackRadiance(out0).rgb;
    }

    radiance = all(isfinite(radiance)) ? max(radiance, 0.0) : 0.0;
    Output[id.xy] = float4(pow(radiance, 1.0 / 2.2), 1.0);
}
