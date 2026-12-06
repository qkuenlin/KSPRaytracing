// Writes NRD ReLAX's denoised diffuse GI into the GI output (the format IndirectRays.hlsl writes when not denoised):
// rgb = radiance back in gamma space (as KSP renders), w = 1, 0 on sky.
// ReLAX diffuse: its radiance as is. ReLAX diffuse SH: the denoised spherical gaussian resolved against the pixel's own
// normal (recovers the normal map's detail the blur lost). ReLAX specular SH (the reflections): resolved with
// NRD_SG_ResolveSpecular against the pixel's normal, view direction and roughness (from the smoothness IndirectRays.hlsl
// used, left in Output's w: 1 + smoothness, the water's corrected).
// ReLAX's outputs are read through UAVs: they stay in the UNORDERED_ACCESS state NRD left them in.

#include "NRD.hlsli"

Texture2D<float4> Input : register(t0); // ray origins, w = 0 on sky
Texture2D<float4> Guide : register(t1); // world normals, w = 0 on sky
RWTexture2D<float4> Output : register(u0);
RWTexture2D<float4> RelaxOut0 : register(u1); // OUT_DIFF/SPEC_RADIANCE_HITDIST or OUT_DIFF/SPEC_SH0
RWTexture2D<float4> RelaxOut1 : register(u2); // OUT_DIFF/SPEC_SH1

struct Constants
{
    uint width;
    uint height;
    uint sh; // 1: ReLAX diffuse SH, 2: ReLAX specular SH
    uint scale; // render pixels per traced pixel (IndirectRays.hlsl): width and height are the trace resolution
    float3 cameraPos; // world space (specular SH's view direction)
    float padding;
};

static const uint ShDiffuse = 1;
static const uint ShSpecular = 2;

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    uint2 inputSize;
    Input.GetDimensions(inputSize.x, inputSize.y);
    uint2 source = min(id.xy * g_Constants.scale + g_Constants.scale / 2, inputSize - 1);
    float4 guide = Guide[source];
    if (Input[source].w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Output[id.xy] = 0.0;
        return;
    }

    float3 radiance;
    if (g_Constants.sh == ShSpecular)
    {
        float3 normal = normalize(guide.xyz);
        float3 view = normalize(g_Constants.cameraPos - Input[source].xyz);
        float traced = Output[id.xy].w;
        float smoothness = traced > 0.0 ? saturate(traced - 1.0) : saturate(guide.w - 1.0);
        float roughness = 1.0 - smoothness; // NRD's linear roughness: Unity's perceptual roughness
        NRD_SG sg = RELAX_BackEnd_UnpackSh(RelaxOut0[id.xy], RelaxOut1[id.xy].xyz);
        radiance = NRD_SG_ResolveSpecular(sg, normal, view, roughness);
    }
    else if (g_Constants.sh == ShDiffuse)
    {
        float3 normal = normalize(guide.xyz);
        NRD_SG sg = RELAX_BackEnd_UnpackSh(RelaxOut0[id.xy], RelaxOut1[id.xy].xyz);
        radiance = NRD_SG_ResolveDiffuse(sg, normal, normal, 1.0);
    }
    else
    {
        radiance = RELAX_BackEnd_UnpackRadiance(RelaxOut0[id.xy]).rgb;
    }

    radiance = all(isfinite(radiance)) ? max(radiance, 0.0) : 0.0;
    Output[id.xy] = float4(pow(radiance, 1.0 / 2.2), 1.0);
}
