// Denoiser guides for NRD SIGMA (docs/D3D12Interop.md), per pixel of a shadow view:
//   OutViewZ           linear view depth (positive), >= 1e6 on sky
//   OutNormalRoughness world normal from Unity's guide texture, packed with NRD_FrontEnd_PackNormalAndRoughness
//   OutMotion          xy = pixelUvPrev - pixelUv, in the textures' own uv convention (row 0 = bottom, like Unity's),
//                      z = viewZPrev - viewZ: NRD would otherwise take the surface as static in the world, wrong for
//                      everything moving with the vessel (the IVA at a few meters per frame: no history at all)
// Motion: a primary ray finds the instance at the pixel, the hit point goes to object space with its current transform
// and back to the world of the previous frame with its previous transform, then through the previous view-projection.
// Every frame stays in its own world space, so KSP's floating origin, Krakensbane, planet rotation and moving vessels
// need no correction. Skinned meshes (kerbals) add their deformation: the motion of the hit triangle's corners since the
// previous pose (GeometryData.hlsli), in object space before the previous transform.
// DebugMode > 0 replaces the shadow mask with a view of the guides (1 motion, 2 normals, 3 depth, 4 primary ray hit).

#include "AlphaTest.hlsli"
#include "NRD.hlsli"

Texture2D<float4> Input : register(t0);                 // ray origins, w = linear view depth (0 on sky)
RaytracingAccelerationStructure Scene : register(t1);
Texture2D<float4> Guide : register(t4);                 // world normal, w = 1 (0 on sky)
StructuredBuffer<float4> PrevTransforms : register(t5); // 3 rows (object to previous world) per TLAS instance

RWTexture2D<float> OutViewZ : register(u0);
RWTexture2D<float4> OutNormalRoughness : register(u1);
RWTexture2D<float4> OutMotion : register(u2);
RWTexture2D<float> Mask : register(u3);

struct Constants
{
    float4 projection;     // x = P[0][0], y = P[1][1], z = P[0][2], w = P[1][2]
    float4 cameraPos;      // xyz = world position, w = near plane
    float4 cameraToWorld0; // rows of the camera to world rotation (xyz)
    float4 cameraToWorld1;
    float4 cameraToWorld2;
    row_major float4x4 prevViewProj; // previous frame's projection * world to camera (Unity's GL convention), sent row major
    float3 lightDir;
    uint debugMode;
    uint width;
    uint height;
    uint hasPrev;          // 0: no previous frame (motion 0)
    uint rayMask;          // the instances the view's rays see (0: all)
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const float SkyViewZ = 1e6;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    uint2 pixel = id.xy;
    float2 uv = (float2(pixel) + 0.5) / float2(g_Constants.width, g_Constants.height);

    float eyeDepth = Input[pixel].w;
    float4 guide = Guide[pixel];

    if (eyeDepth <= 0.0)
    {
        OutViewZ[pixel] = SkyViewZ;
        OutNormalRoughness[pixel] = NRD_FrontEnd_PackNormalAndRoughness(float3(0, 0, 1), 1.0, 0.0);
        OutMotion[pixel] = 0.0;
        if (g_Constants.debugMode != 0) Mask[pixel] = 0.0;
        return;
    }

    // Surface point: the view ray through the pixel, at the pixel's depth (view space z = -1 per unit of depth)
    float4 p = g_Constants.projection;
    float2 ndc = uv * 2.0 - 1.0;
    float3 viewDir = float3((ndc.x + p.z) / p.x, (ndc.y + p.w) / p.y, -1.0);
    float3x3 cameraToWorld = float3x3(g_Constants.cameraToWorld0.xyz, g_Constants.cameraToWorld1.xyz, g_Constants.cameraToWorld2.xyz);
    float3 worldDir = mul(cameraToWorld, viewDir);
    float3 surface = g_Constants.cameraPos.xyz + worldDir * eyeDepth;

    // Ray around the surface only (from slightly before to slightly past it): which instance is there. Nothing in front
    // of it counts, e.g. geometry that isn't drawn but is traced, like the IVA kerbal's own head around the camera,
    // which turns with the view and would give the cockpit the head's motion
    float distance = length(worldDir) * eyeDepth;
    RayDesc ray;
    ray.Origin = g_Constants.cameraPos.xyz;
    ray.Direction = worldDir / length(worldDir);
    ray.TMin = max(max(g_Constants.cameraPos.w, 0.01), distance * 0.98 - 0.1);
    ray.TMax = distance * 1.02 + 0.1;

    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, g_Constants.rayMask != 0 ? g_Constants.rayMask : 0xFF, ray);
    PROCEED_WITH_ALPHA_TEST_SOLID_WATER(query) // the water Unity drew, not what the semi transparent RT water lets through

    bool hit = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    bool water = hit && (query.CommittedInstanceID() & CategoryWater) != 0;
    float3 prevWorld = surface; // nothing traced there: assumed static in the world
    if (hit)
    {
        float3 hitPos = ray.Origin + ray.Direction * query.CommittedRayT();
        float4 position = float4(mul(query.CommittedWorldToObject3x4(), float4(hitPos, 1.0)), 1.0);
        uint instance = query.CommittedInstanceIndex();

        // Only the change of the point's world position is computed: (previous - current transform) * point, plus the
        // skinned deformation. Through object space and back (planets' surfaces: large object coordinates) the point
        // would lose centimeters at random, a pixel of motion on still terrain and water; a still instance's
        // transforms are equal, its motion exactly 0. The offset to the surface Unity drew stays out of it too.
        float3x4 current = query.CommittedObjectToWorld3x4();
        float4 prev0 = PrevTransforms[instance * 3 + 0], prev1 = PrevTransforms[instance * 3 + 1], prev2 = PrevTransforms[instance * 3 + 2];
        float3 change = float3(dot(prev0 - current[0], position), dot(prev1 - current[1], position), dot(prev2 - current[2], position));

        GeometryInfo g = Geometries[query.CommittedInstanceContributionToHitGroupIndex() + query.CommittedGeometryIndex()];
        if (g.dataStart != NoSlot && ((g.dataLayout >> 8) & VertexHasMotion))
        {
            TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, query.CommittedPrimitiveIndex());
            float2 b = query.CommittedTriangleBarycentrics();
            float3 m0 = float3(UnpackHalf2(VertexData[t.motion]), f16tof32(VertexData[t.motion + 1]));
            float3 m1 = float3(UnpackHalf2(VertexData[t.motion + 2]), f16tof32(VertexData[t.motion + 3]));
            float3 m2 = float3(UnpackHalf2(VertexData[t.motion + 4]), f16tof32(VertexData[t.motion + 5]));
            float3 deformation = m0 * (1.0 - b.x - b.y) + m1 * b.x + m2 * b.y;
            if (all(isfinite(deformation)))
                change += float3(dot(prev0.xyz, deformation), dot(prev1.xyz, deformation), dot(prev2.xyz, deformation));
        }

        prevWorld = surface + change;
    }

    float3 motion = 0.0;
    if (g_Constants.hasPrev != 0)
    {
        // Unity's GL projection: w = the view depth
        float4 prevClip = mul(g_Constants.prevViewProj, float4(prevWorld, 1.0));
        if (prevClip.w > 1e-6)
            motion = float3((prevClip.xy / prevClip.w * 0.5 + 0.5) - uv, prevClip.w - eyeDepth);
    }

    // A NaN or zero normal (a G-buffer normal of 0: ShadowInputs' normalize of it, seen in the VAB) or a NaN motion would
    // spread through SIGMA's blur and stay in its history: every still pixel black, only the moving ones (whose history
    // is rejected) left
    if (!all(isfinite(motion))) motion = 0.0;
    float normalLength = dot(guide.xyz, guide.xyz);
    float3 normal = guide.w > 0.0 && normalLength > 1e-8 && isfinite(normalLength) ? guide.xyz * rsqrt(normalLength) : -ray.Direction;

    OutViewZ[pixel] = eyeDepth;
    // ShadowInputs' guide w = 1 + smoothness: NRD's linear roughness is Unity's perceptual roughness (1 - smoothness)
    // Water: fully smooth (WaterSurfaceAt, AlphaTest.hlsli: its G-buffer smoothness is the one below it)
    float roughness = water ? 0.0 : guide.w > 0.0 ? saturate(2.0 - guide.w) : 1.0;
    OutNormalRoughness[pixel] = NRD_FrontEnd_PackNormalAndRoughness(normal, roughness, 0.0);
    OutMotion[pixel] = float4(motion, 0.0);

    if (g_Constants.debugMode == 1) Mask[pixel] = saturate(length(motion.xy * float2(g_Constants.width, g_Constants.height)) / 32.0);
    else if (g_Constants.debugMode == 2) Mask[pixel] = dot(normal, g_Constants.lightDir) * 0.5 + 0.5;
    else if (g_Constants.debugMode == 3) Mask[pixel] = frac(eyeDepth / 20.0);
    else if (g_Constants.debugMode == 4) Mask[pixel] = hit ? 1.0 : 0.0;
}
