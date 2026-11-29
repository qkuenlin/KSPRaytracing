// Debug view of the native ray tracing world: primary rays from the camera into the scene's TLAS. Writes the texture
// KSPRaytracing/WorldDebug.shader displays (same as DebugRayGen in RaytracedShadows.raytrace for the Unity backend):
//   x = hit distance (-1 on miss), y = sun visibility at the hit point,
//   z = category mask of the hit instance (its InstanceID), or the instance index + 1 in the InstanceIds mode,
//   w = TLAS instance index + 1 of the hit (0 on miss), for the pick tool.

#include "AlphaTest.hlsli"

RaytracingAccelerationStructure Scene : register(t1);
RWTexture2D<float4> Output : register(u0);

struct Constants
{
    float4 projection;      // x = P[0][0], y = P[1][1], z = P[0][2], w = P[1][2]
    float4 cameraPos;       // xyz = camera world position, w = near plane
    float4 cameraToWorld0;  // rows of the camera to world rotation (xyz)
    float4 cameraToWorld1;
    float4 cameraToWorld2;
    float3 lightDir;        // towards the light
    float maxDistance;      // primary rays
    float shadowMaxDistance;
    uint mode;              // RaytracedShadows.WorldDebugMode
    uint width;
    uint height;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const uint ModeInstanceIds = 5;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float2 uv = (float2(id.xy) + 0.5) / float2(g_Constants.width, g_Constants.height);
    float2 ndc = uv * 2.0 - 1.0;
    float4 p = g_Constants.projection;
    float3 viewDir = float3((ndc.x + p.z) / p.x, (ndc.y + p.w) / p.y, -1.0);
    float3x3 cameraToWorld = float3x3(g_Constants.cameraToWorld0.xyz, g_Constants.cameraToWorld1.xyz, g_Constants.cameraToWorld2.xyz);

    RayDesc ray;
    ray.Origin = g_Constants.cameraPos.xyz;
    ray.Direction = normalize(mul(cameraToWorld, viewDir));
    ray.TMin = max(g_Constants.cameraPos.w, 0.01);
    ray.TMax = g_Constants.maxDistance;

    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
    PROCEED_WITH_ALPHA_TEST(query)

    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
    {
        Output[id.xy] = float4(-1.0, 1.0, 0.0, 0.0);
        return;
    }

    float t = query.CommittedRayT();
    uint category = query.CommittedInstanceID();
    uint instance = query.CommittedInstanceIndex();

    // Sun visibility from the hit point, pulled slightly back towards the camera
    RayDesc shadowRay;
    shadowRay.Origin = ray.Origin + ray.Direction * (t - max(t * 1e-4, 0.005));
    shadowRay.Direction = g_Constants.lightDir;
    shadowRay.TMin = 0.0;
    shadowRay.TMax = g_Constants.shadowMaxDistance;

    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> shadowQuery;
    shadowQuery.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, shadowRay); // as ShadowRays
    PROCEED_WITH_ALPHA_TEST(shadowQuery)
    float visibility = shadowQuery.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0.0 : 1.0;

    float info = g_Constants.mode == ModeInstanceIds ? (float)(instance + 1) : (float)category;
    Output[id.xy] = float4(t, visibility, info, (float)(instance + 1));
}
