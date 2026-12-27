// Debug view of the native ray tracing world: primary rays from the camera into the scene's TLAS. Writes the texture
// KSPRaytracing/WorldDebug.shader displays (same as DebugRayGen in RaytracedShadows.raytrace for the Unity backend):
//   x = hit distance (-1 on miss), y = sun visibility at the hit point,
//   z = category mask of the hit instance (its InstanceID), or the instance index + 1 in the InstanceIds mode, or the
//       color of the surface modes (Albedo, SmoothNormals, Lit: RGB8 packed in 24 bits, r in the low byte),
//   w = TLAS instance index + 1 of the hit (0 on miss), for the pick tool.

#include "AlphaTest.hlsli"
#include "Surface.hlsli"

Texture2D<float4> Input : register(t0); // the shadow pass's ray origins (ShadowRays.hlsl), for the shadow caster pick
RaytracingAccelerationStructure Scene : register(t1);
#include "Lights.hlsli"
#include "HitLighting.hlsli" // t7: the environment
#include "Overlays.hlsli"
#include "Ocean.hlsli"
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
    uint mode;              // RaytracingCamera.WorldDebugMode
    uint width;
    uint height;
    uint lightCount;        // point and spot lights (Lights.hlsli)
    uint rayMask;           // the instances the view's shadow and light rays see (0: all; the camera rays see all)
    uint2 padding;          // explicit: the float4 below starts a new row anyway (Plugin.cpp's DebugConstants)
    float4 ocean;           // Ocean.hlsli: the body's center, the sea level radius (0: no ocean)
    float4 oceanColor;      // rgb: the water's albedo
    float4 sunColor;        // rgb: the sun light's color * intensity, w: 1 with an environment at t7
};

ConstantBuffer<Constants> g_Constants : register(b0);

// The surface modes (Lit to Smoothness) write a color in z, the others the hit's category or instance
static const uint ModeLit = 0;           // what the GI and reflection rays bring back from it (HitLighting.hlsli), plus emission
static const uint ModeAlbedo = 1;        // the material's main texture * color, unlit
static const uint ModeSmoothNormals = 2; // interpolated vertex normals, world space
static const uint ModeEmissive = 3;      // the material's emitted color
static const uint ModeSpecular = 4;      // its specular color
static const uint ModeSmoothness = 5;    // its smoothness (grey)
static const uint ModeInstanceIds = 9;
// Or'd into mode: the center pixel traces the shadow pass's own ray (origin from Input) instead, and writes
// x = hit distance (negative for a back face, 0 if lit), y = visibility, z = origin valid (Input.w), w = instance + 1
static const uint PickShadowCasterFlag = 256;
// Or'd into mode: the center pixel's z is the hit triangle's index in its geometry (pick tool), instead of the category
static const uint PickPrimitiveFlag = 512;
// Or'd into mode: the camera rays see through the glass panes as the shadow rays do (AlphaTest.hlsli), instead of
// seeing them solid as the GI and reflection rays do
static const uint GlassSeeThroughFlag = 1024;
// Or'd into mode: EON diffuse (HitBrdf, s_eonDiffuse), else Lambert
static const uint EonFlag = 2048;
// Or'd into mode: specular at the hits (IndirectRays.hlsl's FlagSpecular)
static const uint SpecularFlag = 4096;

// RGB8 in a float's exact integer range (24 bits), r in the low byte (WorldDebug.shader unpacks it)
float PackColor(float3 color)
{
    uint3 c = (uint3)round(saturate(color) * 255.0);
    return (float)(c.r | (c.g << 8) | (c.b << 16));
}

// Pick tool: instance + 1 and the BLAS geometry (submesh) hit, exact in a float (instances < 2^18, geometries < 64)
float PickCode(uint instance, uint geometry)
{
    return (float)(instance + 1 + min(geometry, 63u) * 262144u);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    s_rayMask = g_Constants.rayMask != 0 ? g_Constants.rayMask : SceneRayMask;
    s_eonDiffuse = (g_Constants.mode & EonFlag) != 0;
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float2 uv = (float2(id.xy) + 0.5) / float2(g_Constants.width, g_Constants.height);

    if ((g_Constants.mode & PickShadowCasterFlag) && id.x == g_Constants.width / 2 && id.y == g_Constants.height / 2)
    {
        uint inputWidth, inputHeight;
        Input.GetDimensions(inputWidth, inputHeight);
        float4 input = Input[min(uint2(uv * float2(inputWidth, inputHeight)), uint2(inputWidth - 1, inputHeight - 1))];

        RayDesc pickRay;
        pickRay.Origin = input.xyz;
        pickRay.Direction = g_Constants.lightDir;
        pickRay.TMin = 0.0;
        pickRay.TMax = g_Constants.shadowMaxDistance;

        // Closest hit (not the first found) with the shadow pass's culling, to name the nearest occluder
        RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> pickQuery;
        pickQuery.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, pickRay);
        PROCEED_WITH_ALPHA_TEST(pickQuery)
        APPLY_DEPTH_MASKS(pickQuery, Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, pickRay, false)

        bool hit = input.w > 0.0 && pickQuery.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
        float distance = hit ? pickQuery.CommittedRayT() * (pickQuery.CommittedTriangleFrontFace() ? 1.0 : -1.0) : 0.0;
        // z: the triangle hit (the origin's validity only matters on a miss)
        Output[id.xy] = float4(distance, hit ? 0.0 : 1.0, hit ? (float)pickQuery.CommittedPrimitiveIndex() : input.w, hit ? PickCode(pickQuery.CommittedInstanceIndex(), pickQuery.CommittedGeometryIndex()) : 0.0);
        return;
    }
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
    query.TraceRayInline(Scene, RAY_FLAG_NONE, SceneRayMask, ray);
    const bool glassSolid = (g_Constants.mode & GlassSeeThroughFlag) == 0;
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && CANDIDATE_PASSES_GLASS(query, glassSolid))
            query.CommitNonOpaqueTriangleHit();
    }
    APPLY_DEPTH_MASKS(query, Scene, RAY_FLAG_NONE, SceneRayMask, ray, glassSolid)

    const bool sceneHit = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    float oceanT;
    const bool oceanHit = OceanHit(g_Constants.ocean, ray.Origin, ray.Direction, sceneHit ? query.CommittedRayT() : ray.TMax, oceanT);
    if (!sceneHit && !oceanHit)
    {
        Output[id.xy] = float4(-1.0, 1.0, 0.0, 0.0);
        return;
    }

    // The ocean (Ocean.hlsli): no instance, category 0
    float t = oceanHit ? oceanT : query.CommittedRayT();
    uint category = oceanHit ? 0u : query.CommittedInstanceID() & 0xFF;
    uint instance = oceanHit ? 0xFFFFFFFFu : query.CommittedInstanceIndex();

    Surface surface;
    if (oceanHit)
        surface = OceanSurface(g_Constants.ocean, g_Constants.oceanColor.rgb, ray.Origin + ray.Direction * t);
    else
    {
        const float footprint = t * 2.0 / (p.y * g_Constants.height); // a pixel's cone: its angle (from the vertical fov) times the distance
        surface = GetSurface(instance, query.CommittedInstanceContributionToHitGroupIndex(), query.CommittedGeometryIndex(),
                             query.CommittedPrimitiveIndex(), query.CommittedTriangleBarycentrics(),
                             (float3x3)query.CommittedWorldToObject3x4(), ray.Direction,
                             query.CommittedObjectRayOrigin() + query.CommittedObjectRayDirection() * t, footprint);
        ApplyOverlays(Scene, query.CommittedInstanceID(), ray.Origin + ray.Direction * t, footprint, surface);
    }

    float visibility = HitSunVisible(surface, ray.Origin, ray.Direction, t, g_Constants.lightDir, g_Constants.shadowMaxDistance) ? 1.0 : 0.0;

    uint mode = g_Constants.mode & 0xFF;
    float info = mode == ModeInstanceIds ? (float)(instance + 1) : (float)category;
    if (mode <= ModeSmoothness)
    {
        float3 color;
        if (mode == ModeAlbedo)
            color = surface.albedo;
        else if (mode == ModeSmoothNormals)
            color = surface.normal * 0.5 + 0.5;
        else if (mode == ModeEmissive)
            color = surface.emissive;
        else if (mode == ModeSpecular)
            color = surface.specular;
        else if (mode == ModeSmoothness)
            color = surface.smoothness;
        else
        {
            // As IndirectRays.hlsl's ShadeHit, with all the lights (what its random pick averages to)
            HitLightInputs inputs;
            inputs.lightDir = g_Constants.lightDir;
            inputs.sunColor = g_Constants.sunColor.rgb;
            inputs.shadowMaxDistance = g_Constants.shadowMaxDistance;
            inputs.lightCount = g_Constants.lightCount;
            inputs.allLights = true;
            inputs.pick = 0.0;
            inputs.specularOn = (g_Constants.mode & SpecularFlag) != 0;
            inputs.minRoughness = GIMinRoughness;
            HitLight light = LightHit(surface, ray.Origin, ray.Direction, t, inputs);
            if (g_Constants.sunColor.w == 0.0) light.ambient = surface.albedo * 0.2; // no environment
            color = light.sun + light.lights + surface.emissive + light.ambient;
        }
        // Invalid values (NaN, infinite, negative) in magenta: they would show as black
        if (any(!isfinite(color)) || any(color < 0.0))
            color = float3(1.0, 0.0, 1.0);
        info = PackColor(color);
    }
    if ((g_Constants.mode & PickPrimitiveFlag) && id.x == g_Constants.width / 2 && id.y == g_Constants.height / 2)
        info = oceanHit ? 0.0 : (float)query.CommittedPrimitiveIndex();
    Output[id.xy] = float4(t, visibility, info, oceanHit ? 0.0 : PickCode(instance, query.CommittedGeometryIndex()));
}
