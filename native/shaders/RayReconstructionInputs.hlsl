// DLSS Ray Reconstruction's inputs (RayReconstruction.cpp), at the render resolution, right before the upscale:
//   OutColor             the noisy image in linear (the 3D cameras' final image is display referred, in KSP's gamma space;
//                        the noise has to be averaged in linear)
//   OutDiffuseAlbedo     the G-buffer's albedo, linear
//   OutSpecularAlbedo    the G-buffer's specular through the environment BRDF (NVIDIA's guide, 4.2.1), linear
//   OutNormalRoughness   world normal, w = linear roughness (Unity's perceptual roughness)
//   OutDepth             linear view depth: the cameras' projections differ (the IVA's near plane), the depth textures' too
//   OutHitDistance       the reflection rays' hit distance (IndirectRays.hlsl, FlagHitDistance), 0 where there is none
// The IVA camera's surfaces are over the main camera's, as in the image. Both views' normals are in the world's space.
// Pixels nothing was traced for (the sky, beyond the RT world's range, the ocean's surface over the G-buffer's sea floor)
// have no noise: NVIDIA's guide's values for the sky (3.4), but the image itself as the albedo. With a constant one the
// stars are taken for noise and blurred away, more or less with the history (a still camera, after a reset); as the
// surface's own color they are kept.

Texture2D<float4> Color : register(t0);
Texture2D<float> Depth : register(t1);           // Unity's, reversed (1 near), the ocean's surface included

// The views: 0 the main camera, 1 the IVA camera
Texture2D<float4> Inputs[2] : register(t2);      // ray origins, w = linear view depth (0 where nothing is traced)
Texture2D<float4> Guides[2] : register(t4);      // world normal, w = 1 + smoothness
Texture2D<float4> Albedos[2] : register(t6);     // GBuffer0
Texture2D<float4> Speculars[2] : register(t8);   // GBuffer1

RWTexture2D<float4> OutColor : register(u0);
RWTexture2D<float4> OutDiffuseAlbedo : register(u1);
RWTexture2D<float4> OutSpecularAlbedo : register(u2);
RWTexture2D<float4> OutNormalRoughness : register(u3);
RWTexture2D<float> OutDepth : register(u4);
RWTexture2D<float> OutHitDistance : register(u5);
RWTexture2D<float4> Rays[2] : register(u6);      // the reflection rays: direction, w = hit distance (read only)

struct Constants
{
    float3 cameraPos0;
    uint flags0;        // View*
    float3 cameraPos1;
    uint flags1;
    uint width;
    uint height;
    float cameraNear;   // the main camera's
    float cameraFar;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const uint ViewValid = 1;
static const uint ViewRays = 2; // its reflections were traced

// NVIDIA's guide, 4.2.1 (Ray Tracing Gems, chapter 32)
float3 EnvBRDFApprox2(float3 specular, float alpha, float nDotV)
{
    nDotV = abs(nDotV);
    float4 X = float4(1.0, nDotV, nDotV * nDotV, nDotV * nDotV * nDotV);
    float4 Y = float4(1.0, alpha, alpha * alpha, alpha * alpha * alpha);
    const float2x2 M1 = float2x2(0.99044, -1.28514, 1.29678, -0.755907);
    const float3x3 M2 = float3x3(1.0, 2.92338, 59.4188, 20.3225, -27.0302, 222.592, 121.563, 626.13, 316.627);
    const float2x2 M3 = float2x2(0.0365463, 3.32707, 9.0632, -9.04756);
    const float3x3 M4 = float3x3(1.0, 3.59685, -1.36772, 9.04401, -16.3174, 9.22949, 5.56589, 19.7886, -20.2123);
    float bias = dot(mul(M1, X.xy), Y.xy) * rcp(dot(mul(M2, X.xyw), Y.xyw));
    float scale = dot(mul(M3, X.xy), Y.xy) * rcp(dot(mul(M4, X.xzw), Y.xyw));
    bias *= saturate(specular.g * 50.0); // no reflectance at all
    return mad(specular, max(0.0, scale), max(0.0, bias));
}

float3 ToLinear(float3 color) { return pow(saturate(color), 2.2); }

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;
    const uint2 pixel = id.xy;

    OutColor[pixel] = float4(ToLinear(Color[pixel].rgb), 1.0);

    // The view whose surface is in the image here
    const float n = g_Constants.cameraNear, f = g_Constants.cameraFar;
    const float depth = n * f / (n + saturate(Depth[pixel]) * (f - n));
    uint view = 1;
    float4 input = (g_Constants.flags1 & ViewValid) != 0 ? Inputs[1][pixel] : 0.0;
    bool traced = input.w > 0.0;
    if (!traced)
    {
        view = 0;
        input = (g_Constants.flags0 & ViewValid) != 0 ? Inputs[0][pixel] : 0.0;
        // Something drawn well in front of the surface traced: the ocean over its floor
        traced = input.w > 0.0 && depth > input.w * 0.98 - 0.05;
    }

    float4 guide = 0.0;
    if (traced)
    {
        guide = view == 1 ? Guides[1][pixel] : Guides[0][pixel];
        const float lengthSq = dot(guide.xyz, guide.xyz);
        traced = guide.w > 0.0 && lengthSq > 1e-8 && isfinite(lengthSq);
    }
    if (!traced)
    {
        OutDiffuseAlbedo[pixel] = float4(ToLinear(Color[pixel].rgb), 1.0);
        OutSpecularAlbedo[pixel] = 0.0;
        OutNormalRoughness[pixel] = 0.0;
        OutDepth[pixel] = depth;
        OutHitDistance[pixel] = 65504.0; // FP16's largest
        return;
    }

    const float3 normal = normalize(guide.xyz);
    const float roughness = saturate(2.0 - guide.w);
    const float3 cameraPos = view == 1 ? g_Constants.cameraPos1 : g_Constants.cameraPos0;
    const float3 toCamera = normalize(cameraPos - input.xyz);
    const float3 albedo = view == 1 ? Albedos[1][pixel].rgb : Albedos[0][pixel].rgb;
    const float3 specular = view == 1 ? Speculars[1][pixel].rgb : Speculars[0][pixel].rgb;
    const uint flags = view == 1 ? g_Constants.flags1 : g_Constants.flags0;
    const float hitDistance = (flags & ViewRays) == 0 ? 0.0 : view == 1 ? Rays[1][pixel].w : Rays[0][pixel].w;

    OutDiffuseAlbedo[pixel] = float4(ToLinear(albedo), 1.0);
    OutSpecularAlbedo[pixel] = float4(EnvBRDFApprox2(ToLinear(specular), roughness * roughness, dot(normal, toCamera)), 1.0);
    OutNormalRoughness[pixel] = float4(normal, roughness);
    OutDepth[pixel] = input.w;
    OutHitDistance[pixel] = isfinite(hitDistance) ? max(hitDistance, 0.0) : 0.0;
}
