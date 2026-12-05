// Alpha testing of ray hits on alpha cut materials (leaves, grass, cutout parts): instances with alpha cut materials
// are not forced opaque, their triangles come out of RayQuery.Proceed() as non-opaque candidates, PassesAlphaTest
// decides whether the texture is opaque at the hit (at its most detailed level).

#pragma once

#include "Materials.hlsli"

bool PassesAlphaTest(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];
    if (g.alphaSlot == NoSlot || g.dataStart == NoSlot)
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

// Commits the candidates that pass the alpha test until the query is done
#define PROCEED_WITH_ALPHA_TEST(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && \
            PassesAlphaTest(query.CandidateInstanceContributionToHitGroupIndex(), query.CandidateGeometryIndex(), \
                            query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics())) \
            query.CommitNonOpaqueTriangleHit(); \
    }
