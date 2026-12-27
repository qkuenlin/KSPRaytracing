// Ray traced sun shadows (docs/D3D12Interop.md): shadow rays with inline RayQuery against the native scene's TLAS,
// spread over the sun's disc (soft shadows: samples per pixel directions in the cone of the sun's apparent size, a new
// random pattern every frame, not denoised yet). Input: world space ray origins from KSPRaytracing/RayInputs (biased along the normal and
// towards the light, w = linear view depth, 0 on sky). Output: shadow mask (1 = lit, 0 = shadowed) for ShadowMaskInjector.
// SIGMA mode (FlagSigma): one ray per pixel to a random point of the sun's disc, closest occluder, and the penumbra
// for NRD SIGMA (SIGMA_FrontEnd_PackPenumbra) in Penumbra; the mask gets the raw ray until SIGMA writes it. As NRD
// recommends: pixels whose normal (the guide, FlagGuide) faces away from the sun are fully shadowed (occluder at 0),
// and the random pattern loops over 8 frames (SIGMA's history is short: a long sequence shimmers).

#include "Helpers.hlsli"
#include "NRD.hlsli"

Texture2D<float4> Input : register(t0);
RaytracingAccelerationStructure Scene : register(t1);
Texture2D<float2> BlueNoise : register(t4); // 64x64 tile, two independent channels
Texture2D<float4> Guide : register(t5);     // world normals (RayInputs pass 1), w = 0 on sky; with FlagGuide
RWTexture2D<float> Mask : register(u0);
RWTexture2D<float> Penumbra : register(u1);

static const uint FlagSigma = 1;        // SIGMA input (see the top)
static const uint FlagShowPenumbra = 2; // debug: the mask shows the penumbra size instead (1 m = white), black where lit
static const uint FlagNoMask = 4;       // SIGMA mode with the denoiser: the mask is written by SigmaResolve.hlsl
static const uint FlagGuide = 8;        // Guide is bound (else a stand-in)
static const uint SigmaFrames = 8;      // SIGMA mode's random pattern: frames before it repeats

struct Constants
{
    float3 lightDir;    // towards the light (the sun's center)
    float maxDistance;
    uint width;
    uint height;
    float cosSunRadius; // cosine of the sun's apparent angular radius, 1 = point light (hard shadows)
    uint samples;       // rays per pixel
    uint frame;         // varies the random pattern
    uint flags;         // Flag*
    uint rayMask;       // the instances the view's rays see (0: all)
    uint padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

uint RayMask() { return g_Constants.rayMask != 0 ? g_Constants.rayMask : SceneRayMask; }

// Orthonormal basis around n (Duff et al. 2017)
void Basis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// Direction of sample i towards the sun's disc: the pixel's blue noise shifted along the R2 low discrepancy sequence
// by frame and sample (spatially blue noise every frame, evenly spread over the disc through frames and samples)
float3 SunDirection(uint i, float2 noise, uint samples, float3 tangent, float3 bitangent, uint frames)
{
    uint index = (g_Constants.frame % frames) * samples + i; // wrapped: float precision of the R2 products
    float2 u = frac(noise + float2(0.7548776662, 0.5698402910) * (float)index);
    float cosTheta = lerp(1.0, g_Constants.cosSunRadius, u.x); // uniform over the cone's solid angle
    float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));
    float phi = 6.2831853 * u.y;
    return normalize(cos(phi) * sinTheta * tangent + sin(phi) * sinTheta * bitangent + cosTheta * g_Constants.lightDir);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    if (input.w <= 0.0) // sky (w = linear view depth otherwise)
    {
        Mask[id.xy] = 1.0;
        Penumbra[id.xy] = NRD_FP16_MAX;
        return;
    }

    RayDesc ray;
    ray.Origin = input.xyz;
    ray.TMin = 0.0;
    ray.TMax = g_Constants.maxDistance;

    float3 tangent, bitangent;
    Basis(g_Constants.lightDir, tangent, bitangent);
    float2 noise = BlueNoise[id.xy & 63];

    bool soft = g_Constants.cosSunRadius < 1.0;

    if (g_Constants.flags & FlagSigma)
    {
        float c = g_Constants.cosSunRadius;
        float tanSunRadius = soft ? sqrt(saturate(1.0 - c * c)) / max(c, 1e-6) : 0.0;

        // Facing away from the sun: in its own shadow, no ray (NRD: "very important" for SIGMA)
        if (g_Constants.flags & FlagGuide)
        {
            float4 guide = Guide[id.xy];
            if (guide.w > 0.0 && dot(guide.xyz, g_Constants.lightDir) <= 0.0)
            {
                Penumbra[id.xy] = SIGMA_FrontEnd_PackPenumbra(0.0, tanSunRadius);
                if (!(g_Constants.flags & FlagNoMask)) Mask[id.xy] = 0.0;
                return;
            }
        }

        ray.Direction = soft ? SunDirection(0, noise, 1, tangent, bitangent, SigmaFrames) : g_Constants.lightDir;

        // Closest occluder: its distance sets the penumbra size
        RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> query;
        query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, RayMask(), ray);
        PROCEED_WITH_ALPHA_TEST(query)
        APPLY_DEPTH_MASKS(query, Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, RayMask(), ray, false)

        bool hit = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
        float penumbra = SIGMA_FrontEnd_PackPenumbra(hit ? query.CommittedRayT() : NRD_FP16_MAX, tanSunRadius);

        Penumbra[id.xy] = penumbra;
        if (g_Constants.flags & FlagNoMask)
            return;
        if (g_Constants.flags & FlagShowPenumbra)
            Mask[id.xy] = hit ? saturate(penumbra) : 0.0;
        else
            Mask[id.xy] = hit ? 0.0 : 1.0;
        return;
    }

    uint samples = max(g_Constants.samples, 1u);
    uint lit = 0;
    for (uint i = 0; i < samples; i++)
    {
        ray.Direction = soft ? SunDirection(i, noise, samples, tangent, bitangent, 1024) : g_Constants.lightDir;

        // Any hit is enough, alpha cut materials are tested. Back faces are culled where culling is enabled, terrain
        // only: both faces of everything else occlude
        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> query;
        query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, RayMask(), ray);
        PROCEED_WITH_ALPHA_TEST(query)
        APPLY_DEPTH_MASKS_ANY_HIT(query, Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, RayMask(), ray)

        if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT) lit++;
        if (!soft) break; // every sample would be the same ray
    }

    Mask[id.xy] = soft ? (float)lit / (float)samples : (float)lit;
}
