// Ray traced sun shadows (M3, docs/D3D12Interop.md): one hard shadow ray per pixel with inline RayQuery against the
// native scene's TLAS. Input: world space ray origins from KSPRaytracing/ShadowInputs (biased along the normal and
// towards the light, w = 0 on sky). Output: shadow mask (1 = lit, 0 = shadowed) for ShadowMaskInjector.

#include "AlphaTest.hlsli"

Texture2D<float4> Input : register(t0);
RaytracingAccelerationStructure Scene : register(t1);
RWTexture2D<float> Mask : register(u0);

struct Constants
{
    float3 lightDir;    // towards the light
    float maxDistance;
    uint width;
    uint height;
    uint2 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    if (input.w < 0.5)
    {
        Mask[id.xy] = 1.0;
        return;
    }

    RayDesc ray;
    ray.Origin = input.xyz;
    ray.Direction = g_Constants.lightDir;
    ray.TMin = 0.0;
    ray.TMax = g_Constants.maxDistance;

    // Any hit is enough, alpha cut materials are tested. Back faces are culled where culling is enabled, terrain only:
    // both faces of everything else occlude
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES | RAY_FLAG_CULL_BACK_FACING_TRIANGLES> query;
    query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, ray);
    PROCEED_WITH_ALPHA_TEST(query)

    Mask[id.xy] = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;
}
