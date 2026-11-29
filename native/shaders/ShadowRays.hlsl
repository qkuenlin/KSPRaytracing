// Ray traced sun shadows (docs/D3D12Interop.md): shadow rays with inline RayQuery against the native scene's TLAS,
// spread over the sun's disc (soft shadows: samples per pixel directions in the cone of the sun's apparent size, a new
// random pattern every frame, not denoised yet). Input: world space ray origins from KSPRaytracing/ShadowInputs (biased along the normal and
// towards the light, w = linear view depth, 0 on sky). Output: shadow mask (1 = lit, 0 = shadowed) for ShadowMaskInjector.

#include "AlphaTest.hlsli"

Texture2D<float4> Input : register(t0);
RaytracingAccelerationStructure Scene : register(t1);
RWTexture2D<float> Mask : register(u0);

struct Constants
{
    float3 lightDir;    // towards the light (the sun's center)
    float maxDistance;
    uint width;
    uint height;
    float cosSunRadius; // cosine of the sun's apparent angular radius, 1 = point light (hard shadows)
    uint samples;       // rays per pixel
    uint frame;         // varies the random pattern
    uint3 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

uint Hash(uint x)
{
    x ^= x >> 16; x *= 0x7feb352d;
    x ^= x >> 15; x *= 0x846ca68b;
    x ^= x >> 16;
    return x;
}

// Orthonormal basis around n (Duff et al. 2017)
void Basis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// Direction i of n towards the sun's disc: R2 low discrepancy sequence, shifted per pixel and frame (Cranley-Patterson)
float3 SunDirection(uint i, float2 shift, float3 tangent, float3 bitangent)
{
    float2 u = frac(shift + float2(0.7548776662, 0.5698402910) * (float)(i + 1));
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
        return;
    }

    RayDesc ray;
    ray.Origin = input.xyz;
    ray.TMin = 0.0;
    ray.TMax = g_Constants.maxDistance;

    float3 tangent, bitangent;
    Basis(g_Constants.lightDir, tangent, bitangent);
    uint seed = Hash(id.x + Hash(id.y + Hash(g_Constants.frame)));
    float2 shift = float2(seed & 0xFFFF, seed >> 16) / 65536.0;

    uint samples = max(g_Constants.samples, 1u);
    bool soft = g_Constants.cosSunRadius < 1.0;
    uint lit = 0;
    for (uint i = 0; i < samples; i++)
    {
        ray.Direction = soft ? SunDirection(i, shift, tangent, bitangent) : g_Constants.lightDir;

        // Any hit is enough, alpha cut materials are tested. Back faces are culled where culling is enabled, terrain
        // only: both faces of everything else occlude
        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> query;
        query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, ray);
        PROCEED_WITH_ALPHA_TEST(query)

        if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT) lit++;
        if (!soft) break; // every sample would be the same ray
    }

    Mask[id.xy] = soft ? (float)lit / (float)samples : (float)lit;
}
