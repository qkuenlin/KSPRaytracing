// Alpha testing of ray hits on alpha cut materials (leaves, grass, cutout parts): instances with alpha cut materials
// are not forced opaque, their triangles come out of RayQuery.Proceed() as non-opaque candidates, PassesAlphaTest
// decides whether the texture is opaque at the hit (at its most detailed level).
// Glass (NativeScene.GlassMaterials: lit window panes in an opaque emissive material, cutoff < 0) lets the shadow rays
// through its panes, the rays that look at it (camera, GI, reflections: glassSolid) see the panes and their glow.

#pragma once

#include "Materials.hlsli"

bool PassesAlphaTest(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics, bool glassSolid)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];
    if (g.alphaSlot == NoSlot || g.dataStart == NoSlot || (glassSolid && g.cutoff < 0.0))
        return true;
    TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, primitive);
    if (!(t.attributes & VertexHasUv0))
        return true;

    float2 uv = InterpolateUv(t.uv0, barycentrics);
    uv = uv * g.st.xy + g.st.zw;

    float4 texel = Textures[NonUniformResourceIndex(g.alphaSlot)].SampleLevel(AlphaSampler, uv, 0);
    if (g.cutoff < 0.0)
        return max(texel.r, max(texel.g, texel.b)) < -g.cutoff; // lit window panes let the light through
    return texel.a >= g.cutoff;
}

// Water (NativeScene.IncludeWater): semi transparent, each ray goes through or stops at random. Opacity: the
// Fresnel reflectance at the hit's angle over a base opacity, from mostly see through looking down to a mirror at
// grazing angles. The rays that go through see the sea floor, unattenuated.
static const uint CategoryWater = 1u << 7; // RaytracingScene.MaskWater, in the instance's InstanceID
static const float WaterBaseOpacity = 0.35;

// Terrain (RaytracingScene.MaskTerrain, in the instance's InstanceID) is one sided for every ray, as for the shadow rays
// (they cull back faces): Parallax draws the ground displaced from our flat quads, a ray starting on the drawn ground
// below them would hit their underside at once (dark patches in the GI and the reflections). The bounce rays can't cull
// back faces (closed scenery is one sided for the shadow rays only, the VAB seen from inside), so they trace again
// past a terrain back face.
static const uint CategoryTerrain = 1u << 0;
#define COMMITTED_TERRAIN_BACK_FACE(query) \
    ((query).CommittedStatus() == COMMITTED_TRIANGLE_HIT && ((query).CommittedInstanceID() & CategoryTerrain) != 0 && \
     !(query).CommittedTriangleFrontFace())

uint WaterHash(uint x)
{
    x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16;
    return x;
}

// origin, direction, t: the ray's (world space) and the candidate's distance, the random number's seed
bool PassesWater(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics, float3x4 objectToWorld,
                 float3 origin, float3 direction, float t)
{
    float3 normal = 0.0;
    GeometryInfo g = Geometries[contribution + geometryIndex];
    if (g.dataStart != NoSlot)
    {
        TriangleData td = LocateTriangle(g.dataStart, g.dataLayout, primitive);
        normal = DecodeOct16(TriangleShort(td, 0)) * (1.0 - barycentrics.x - barycentrics.y) +
                 DecodeOct16(TriangleShort(td, 1)) * barycentrics.x + DecodeOct16(TriangleShort(td, 2)) * barycentrics.y;
        normal = mul((float3x3)objectToWorld, normal);
    }
    float l = dot(normal, normal);
    float cosTheta = l > 1e-12 ? abs(dot(normal * rsqrt(l), normalize(direction))) : 1.0;
    float fresnel = 0.02 + 0.98 * pow(1.0 - saturate(cosTheta), 5.0);
    float opacity = lerp(WaterBaseOpacity, 1.0, fresnel);

    uint seed = WaterHash(asuint(origin.x) ^ WaterHash(asuint(origin.y) ^ WaterHash(asuint(origin.z) ^
                WaterHash(asuint(direction.x) ^ WaterHash(asuint(direction.y) ^ WaterHash(asuint(direction.z) ^ asuint(t)))))));
    return (seed >> 8) * (1.0 / 16777216.0) < opacity;
}

// Whether a non opaque candidate is hit: water at random, the rest alpha tested (the glass solid or not)
#define CANDIDATE_PASSES_GLASS(query, glassSolid) \
    ((query.CandidateInstanceID() & CategoryWater) != 0 \
        ? PassesWater(query.CandidateInstanceContributionToHitGroupIndex(), query.CandidateGeometryIndex(), \
                      query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics(), query.CandidateObjectToWorld3x4(), \
                      query.WorldRayOrigin(), query.WorldRayDirection(), query.CandidateTriangleRayT()) \
        : PassesAlphaTest(query.CandidateInstanceContributionToHitGroupIndex(), query.CandidateGeometryIndex(), \
                          query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics(), glassSolid))

// Shadow rays: through the glass panes
#define CANDIDATE_PASSES(query) CANDIDATE_PASSES_GLASS(query, false)

// Commits the candidates that pass the alpha test until the query is done
#define PROCEED_WITH_ALPHA_TEST(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && CANDIDATE_PASSES(query)) \
            query.CommitNonOpaqueTriangleHit(); \
    }

// The same for the rays that look at the surfaces (camera, GI, reflections): the glass panes are solid
#define PROCEED_WITH_ALPHA_TEST_SOLID_GLASS(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && CANDIDATE_PASSES_GLASS(query, true)) \
            query.CommitNonOpaqueTriangleHit(); \
    }

// The same with the water (and the glass) solid: the rays finding the surface Unity drew (which includes the oceans,
// opaque there)
#define PROCEED_WITH_ALPHA_TEST_SOLID_WATER(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && \
            ((query.CandidateInstanceID() & CategoryWater) != 0 || CANDIDATE_PASSES_GLASS(query, true))) \
            query.CommitNonOpaqueTriangleHit(); \
    }

// Whether the traced water is the surface at distance along the camera ray (unit direction), within Guides.hlsl's
// window (2%). Unity draws the oceans in forward rendering, after the G-buffer: their pixels keep the smoothness of what
// is below the water (a submerged rover's), the water itself is fully smooth.
bool WaterSurfaceAt(RaytracingAccelerationStructure scene, float3 cameraPos, float3 direction, float distance)
{
    RayDesc ray;
    ray.Origin = cameraPos;
    ray.Direction = direction;
    ray.TMin = max(distance * 0.98 - 0.1, 0.0);
    ray.TMax = distance * 1.02 + 0.1;

    bool water = false;
    RayQuery<RAY_FLAG_CULL_OPAQUE | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(scene, RAY_FLAG_NONE, 0x7F, ray); // SceneRayMask (Helpers.hlsli)
    while (query.Proceed())
    {
        if ((query.CandidateInstanceID() & CategoryWater) != 0)
        {
            water = true;
            query.Abort();
        }
    }
    return water;
}
