// Helper instances: surfaces of the scene that aren't hit by the rays, but change what the rays see. Parts' depth masks
// (ReStock's intakes, engines) and layers blended over a part (mods' soot, streaks). They're alone on a bit of the instance
// masks the other rays leave out, so they cost nothing until a ray hits something they concern: an instance flagged for
// it, which looks for them with a ray of its own.

#pragma once

#include "AlphaTest.hlsli"

// Instance masks. Keep in sync with InstanceMaskOf in Plugin.cpp
static const uint SceneRayMask = 0x7F;  // everything but the helpers
static const uint HelperRayMask = 0x80; // the helpers only

// In the instances' InstanceID, above the category. Keep in sync with NativeScene.cs
static const uint InstanceDepthMask = 1u << 8;        // a helper: a part's depth mask
static const uint InstanceBehindDepthMask = 1u << 9;  // drawn after a depth mask near it: hidden behind it
static const uint InstanceOverlay = 1u << 10;         // a helper: a layer blended over another instance
static const uint InstanceOverlaid = 1u << 11;        // has such layers

// Depth masks. A part's mouth (an intake's, a nozzle's) closed by a surface only drawn to the depth buffer, after the
// part and before the others: what pokes into the part's inside (the fuselage it's sunk in) isn't seen through the mouth.
// The same for the rays: from where one enters through the mask to where it leaves, the instances drawn after it are
// skipped. A ray that starts inside (from the duct's walls) skips them until it leaves.
static const float NoCrossing = 3.402823e38;

// The ray's first crossing into a mask (x: its front faces look out of the part) and out of one (y)
float2 DepthMaskCrossings(RaytracingAccelerationStructure scene, RayDesc ray)
{
    float2 crossings = NoCrossing;
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(scene, RAY_FLAG_FORCE_NON_OPAQUE, HelperRayMask, ray);
    while (query.Proceed())
    {
        if ((query.CandidateInstanceID() & InstanceDepthMask) == 0)
            continue;
        float t = query.CandidateTriangleRayT();
        if (query.CandidateTriangleFrontFace()) crossings.x = min(crossings.x, t);
        else crossings.y = min(crossings.y, t);
    }
    return crossings;
}

bool HiddenByDepthMask(float2 crossings, float t)
{
    return crossings.x < crossings.y ? t > crossings.x && t < crossings.y : t < crossings.y || t > crossings.x;
}

// The trace again without the instances hidden along it.
#define TRACE_WITHOUT_HIDDEN(query, scene, flags, mask, ray, crossings, glassSolid) \
    query.TraceRayInline(scene, (flags) | RAY_FLAG_FORCE_NON_OPAQUE, mask, ray); \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && \
            !((query.CandidateInstanceID() & InstanceBehindDepthMask) != 0 && HiddenByDepthMask(crossings, query.CandidateTriangleRayT())) && \
            CANDIDATE_PASSES_GLASS(query, glassSolid)) \
            query.CommitNonOpaqueTriangleHit(); \
    }

#define BEHIND_DEPTH_MASK(query) \
    (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT && (query.CommittedInstanceID() & InstanceBehindDepthMask) != 0)

// After a traced query looking for the closest hit: the one the depth masks leave. A ray starting inside a part's mouth is
// told from one that only passes through the part by what's left before the mask: nothing, or the part's own walls (then
// it was right the first time)
#define APPLY_DEPTH_MASKS(query, scene, flags, mask, ray, glassSolid) \
    if (BEHIND_DEPTH_MASK(query)) \
    { \
        const float2 crossings = DepthMaskCrossings(scene, ray); \
        if (min(crossings.x, crossings.y) < NoCrossing && HiddenByDepthMask(crossings, query.CommittedRayT())) \
        { \
            TRACE_WITHOUT_HIDDEN(query, scene, flags, mask, ray, crossings, glassSolid) \
            if (crossings.y < crossings.x && query.CommittedStatus() == COMMITTED_TRIANGLE_HIT && query.CommittedRayT() < crossings.y) \
            { \
                query.TraceRayInline(scene, flags, mask, ray); \
                while (query.Proceed()) \
                { \
                    if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && CANDIDATE_PASSES_GLASS(query, glassSolid)) \
                        query.CommitNonOpaqueTriangleHit(); \
                } \
            } \
        } \
    }

// The same for a query taking any hit (shadow rays): the hit found may not be the only one, traced again whenever a mask
// is crossed. What's left before the mask occludes the ray too, whatever it is
#define APPLY_DEPTH_MASKS_ANY_HIT(query, scene, flags, mask, ray) \
    if (BEHIND_DEPTH_MASK(query)) \
    { \
        const float2 crossings = DepthMaskCrossings(scene, ray); \
        if (min(crossings.x, crossings.y) < NoCrossing) \
        { \
            TRACE_WITHOUT_HIDDEN(query, scene, flags, mask, ray, crossings, false) \
        } \
    }
