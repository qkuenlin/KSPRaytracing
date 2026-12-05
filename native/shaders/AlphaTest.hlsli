// Alpha testing of ray hits on alpha cut materials (leaves, grass, cutout parts). Instances with such materials are
// not forced opaque: their triangles come out of RayQuery.Proceed() as non-opaque candidates, PassesAlphaTest decides
// whether the texture is opaque at the hit.
//
// Per geometry info: InstanceContributionToHitGroupIndex of the instance + geometry index in its BLAS. The UVs of
// alpha cut meshes are stored per triangle (3 R16G16_FLOAT corners each, in index order) in one shared pool, so a hit
// needs no index lookup; textures are in a bindless table.

struct GeometryInfo
{
    uint uvStart;       // UVs of this geometry's first triangle in UvPool (3 per triangle)
    uint textureSlot;   // Textures, 0xFFFFFFFF = opaque
    float cutoff;       // < 0: glass mask (an emissive map), opaque where its brightness is below -cutoff
    uint padding;
    float4 st;          // UV scale (xy) and offset (zw), the material's _MainTex_ST
};

StructuredBuffer<GeometryInfo> Geometries : register(t2);
Buffer<float2> UvPool : register(t3);
SamplerState AlphaSampler : register(s0);
Texture2D Textures[] : register(t0, space1);

bool PassesAlphaTest(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];
    if (g.textureSlot == 0xFFFFFFFF)
        return true;

    uint corner = g.uvStart + primitive * 3;
    float2 uv0 = UvPool[corner];
    float2 uv1 = UvPool[corner + 1];
    float2 uv2 = UvPool[corner + 2];

    float2 uv = uv0 * (1.0 - barycentrics.x - barycentrics.y) + uv1 * barycentrics.x + uv2 * barycentrics.y;
    uv = uv * g.st.xy + g.st.zw;

    float4 texel = Textures[NonUniformResourceIndex(g.textureSlot)].SampleLevel(AlphaSampler, uv, 0);
    if (g.cutoff < 0.0)
        return max(texel.r, max(texel.g, texel.b)) < -g.cutoff; // lit window panes let the light through
    return texel.a >= g.cutoff;
}

// Commits the candidates that pass the alpha test until the query is done
#define PROCEED_WITH_ALPHA_TEST(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && \
            PassesAlphaTest(query.CandidateInstanceContributionToHitGroupIndex(), query.CandidateGeometryIndex(), \
                            query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics())) \
            query.CommitNonOpaqueTriangleHit(); \
    }
