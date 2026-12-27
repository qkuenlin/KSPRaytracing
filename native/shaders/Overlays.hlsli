// Layers blended over a surface (InstanceOverlay helpers: mods' soot, streaks), on the surfaces the rays hit.

#pragma once

#include "Helpers.hlsli"
#include "Surface.hlsli"

// Layers over a surface, within this distance of it (meters)
static const float OverlayReach = 0.01;
// The specular and smoothness fade faster than the color. SurfaceLayers.cs GlossFade
static const float OverlayGlossFade = 2.5;

// The hit's surface under its instance's layers, blended as Unity does (alpha), the two nearest the surface in their
// order. position: the hit (world space), footprint: the ray's width there (as GetSurface's).
void ApplyOverlays(RaytracingAccelerationStructure scene, uint instanceId, float3 position, float footprint, inout Surface s)
{
    if ((instanceId & InstanceOverlaid) == 0)
        return;

    RayDesc ray;
    ray.Origin = position;
    ray.Direction = s.normal;
    ray.TMin = 0.0;
    ray.TMax = OverlayReach;

    float4 lower = 0.0, upper = 0.0;
    float lowerT = NoCrossing;
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(scene, RAY_FLAG_FORCE_NON_OPAQUE, HelperRayMask, ray);
    while (query.Proceed())
    {
        if ((query.CandidateInstanceID() & InstanceOverlay) == 0)
            continue;
        GeometryInfo g = Geometries[query.CandidateInstanceContributionToHitGroupIndex() + query.CandidateGeometryIndex()];
        if (g.dataStart == NoSlot)
            continue;
        TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, query.CandidatePrimitiveIndex());
        float4 color = g.color;
        if (g.albedoSlot != NoSlot && (t.attributes & VertexHasUv0))
            color *= SampleMaterial(g.albedoSlot, InterpolateUv(t.uv0, query.CandidateTriangleBarycentrics()), g.st, g.uvDensity.x,
                                    footprint * length(query.CandidateWorldToObject3x4()[0].xyz));
        color.a = saturate(color.a);

        if (query.CandidateTriangleRayT() < lowerT)
        {
            upper = lower;
            lower = color;
            lowerT = query.CandidateTriangleRayT();
        }
        else
            upper = color;
    }

    s.albedo = lerp(lerp(s.albedo, lower.rgb, lower.a), upper.rgb, upper.a);
    // Matt (soot, ash): the specular and smoothness under them faded out. As SurfaceLayers.cs in the normal view
    const float uncovered = saturate(1.0 - lower.a * OverlayGlossFade) * saturate(1.0 - upper.a * OverlayGlossFade);
    s.specular *= uncovered;
    s.smoothness *= uncovered;
}
