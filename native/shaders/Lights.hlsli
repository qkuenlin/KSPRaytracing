// Point and spot lights of the scene (RaytracingCamera' GILights, KSPRT_SetGILights) lighting ray hits: Unity's
// legacy point and spot light falloff, Lambert without 1 / pi as Unity's lighting, ray traced shadows. A light's own
// part (or IVA interior) doesn't shadow it: KSP's lamps sit inside their part's mesh.
// KSP's reentry light too (AerodynamicsFX.fxLight): directional, on the craft around position only (Unity's lights the
// parts' layer, not the terrain).
// Include after the Scene declaration (t1).

#pragma once

#include "Helpers.hlsli"
#include "Surface.hlsli" // InstanceEmissive: w = minus the instance's owner

// The instances the view's light rays see (its constants' rayMask, set by the including shader's main)
static uint s_rayMask = SceneRayMask;

// The lights (KSPRT_SetGILights), world space
struct GILight
{
    float3 position;  // directional: the center of what it lights
    float range;      // directional: the radius of what it lights
    float3 color;     // color * intensity, gamma space
    float cosOuter;   // spot: cos of the cone's half angle, point: -2, directional: -3
    float3 direction; // spot, directional: its forward
    float owner;      // its part or IVA interior (NativeScene.OwnerIdOf), 0: none; its instances don't shadow it
};
StructuredBuffer<GILight> Lights : register(t8);

bool IsDirectional(GILight light)
{
    return light.cosOuter < -2.5;
}

// A light's unshadowed Lambert light on a surface point (Unity's: no 1 / pi), its legacy attenuation (about
// 1 / (1 + 25 (d / range)^2), down to 0 at the range) and spot cone. toLight: unit, distance: to the light.
float3 LightContribution(GILight light, float3 position, float3 normal, out float3 toLight, out float distance)
{
    float3 delta = light.position - position;
    distance = length(delta);
    if (IsDirectional(light))
    {
        toLight = -light.direction;
        bool lit = distance < light.range;
        distance = 2.0 * light.range; // the shadow ray's length: out of the sphere from anywhere in it
        return lit ? light.color * saturate(dot(normal, toLight)) : 0.0;
    }
    toLight = delta / max(distance, 1e-4);
    float q = distance * distance / max(light.range * light.range, 1e-6);
    if (q >= 1.0) return 0.0;
    float attenuation = saturate(5.0 * (1.0 - q)) / (1.0 + 25.0 * q);
    if (light.cosOuter > -1.5)
    {
        // Unity's default spot cookie: a soft radial gradient over the whole cone, from the center (r = 0) to its edge
        // (r = 1, r: the tangent of the angle off the axis over the cone's)
        float c = dot(-toLight, light.direction);
        if (c <= light.cosOuter) return 0.0;
        float tanAngle = sqrt(saturate(1.0 - c * c)) / c;
        float tanOuter = sqrt(saturate(1.0 - light.cosOuter * light.cosOuter)) / max(light.cosOuter, 1e-4);
        attenuation *= 1.0 - smoothstep(0.0, 1.0, tanAngle / max(tanOuter, 1e-4));
    }
    return light.color * attenuation * saturate(dot(normal, toLight));
}

// The light a surface sends towards view (unit, from the surface) per unit of a light's irradiance from toLight: Unity's
// Lambert (the albedo, no 1 / pi) plus GGX specular: GGX distribution, height correlated Smith visibility, Schlick's
// Fresnel on the specular color, roughness = (1 - smoothness)^2 as Unity's Standard. Times pi like Unity's lighting
// (the diffuse has no 1 / pi either). The specular part is capped against fireflies (mirror-like hits of small lights).
// specularOn: false = diffuse only. minRoughness: perceptual roughness (1 - smoothness) at least this.
static const float MaxSpecular = 64.0;
static const uint MaxLights = 128; // Plugin.cpp MaxGILights, GILights.Max
static const float GIMinRoughness = 0.3;      // the GI rays: sharp highlights would be fireflies

// EON diffuse (Portsmouth, Kutz and Hill 2024, "EON: A practical energy-preserving rough diffuse BRDF"): Fujii's
// Oren-Nayar plus its multiple scattering, energy preserving. Keep in sync with the Unity project's EonDiffuse.cginc.
// Unity's convention: the BRDF times pi (Lambert's is the albedo). On while s_eonDiffuse is (set by each main from its
// constants: IndirectRays' FlagEon, WorldDebugRays' EonFlag; DeferredLighting.EonDiffuse).
static bool s_eonDiffuse = false;

// The EON roughness from the GGX alpha (perceptual roughness squared): Frostbite's Oren-Nayar sigma for the alpha
// (appendix B), its qualitative Oren-Nayar A and B, and Fujii's r = B / A
float EonRoughness(float alpha)
{
    float sigma = atan(alpha) * 0.70710678;
    float s2 = sigma * sigma;
    float A = 1.0 - 0.5 * s2 / (s2 + 0.33);
    float B = 0.45 * s2 / (s2 + 0.09);
    return B / A;
}

static const float EonPi = 3.14159265;
static const float EonConstant1 = 0.5 - 2.0 / (3.0 * EonPi);           // FON's A
static const float EonConstant2 = 2.0 / 3.0 - 28.0 / (15.0 * EonPi);   // its average albedo

// Fujii Oren-Nayar's directional albedo (the paper's fit)
float EonFonAlbedo(float mu, float r)
{
    float c = 1.0 - mu;
    float gOverPi = c * (0.0571085289 + c * (0.491881867 + c * (-0.332181442 + c * 0.0714429953)));
    return (1.0 + r * gOverPi) / (1.0 + EonConstant1 * r);
}

float3 EonDiffuse(float3 albedo, float smoothness, float3 view, float3 toLight, float nDotL, float nDotV)
{
    float perceptual = 1.0 - smoothness;
    float r = EonRoughness(perceptual * perceptual);

    float s = dot(toLight, view) - nDotL * nDotV;
    float sOverT = s > 0.0 ? s / max(max(nDotL, nDotV), 1e-6) : s;
    float AF = 1.0 / (1.0 + EonConstant1 * r);
    float3 single = albedo * AF * (1.0 + r * sOverT);

    const float eps = 1e-7;
    float EFo = EonFonAlbedo(nDotV, r);
    float EFi = EonFonAlbedo(nDotL, r);
    float avgEF = AF * (1.0 + EonConstant2 * r);
    float3 albedoMs = albedo * albedo * avgEF / (1.0 - albedo * max(0.0, 1.0 - avgEF));
    float3 multiple = albedoMs * max(eps, 1.0 - EFo) * max(eps, 1.0 - EFi) / max(eps, 1.0 - avgEF);
    return max(single + multiple, 0.0);
}

float3 HitBrdf(Surface s, float3 view, float3 toLight, bool specularOn, float minRoughness)
{
    // |n.v| as Unity's BRDF (DeferredShading.shader): normals facing away from the view at grazing angles keep
    // their specular
    float nDotL = saturate(dot(s.normal, toLight));
    float nDotV = max(abs(dot(s.normal, view)), 1e-4);
    float3 result = s_eonDiffuse && nDotL > 0.0 ? EonDiffuse(s.albedo, s.smoothness, view, toLight, nDotL, nDotV) : s.albedo;
    if (specularOn && any(s.specular > 0.0))
    {
        if (nDotL <= 0.0)
            return result;

        float3 h = normalize(toLight + view);
        float nDotH = saturate(dot(s.normal, h));
        float vDotH = saturate(dot(view, h));

        float perceptual = max(1.0 - s.smoothness, minRoughness);
        float a = perceptual * perceptual;
        float a2 = a * a;

        float d = nDotH * nDotH * (a2 - 1.0) + 1.0;
        float piD = a2 / max(d * d, 1e-8); // pi * D
        float visibility = 0.5 / max(nDotL * sqrt(nDotV * nDotV * (1.0 - a2) + a2) + nDotV * sqrt(nDotL * nDotL * (1.0 - a2) + a2), 1e-6);
        float3 fresnel = s.specular + (1.0 - s.specular) * pow(1.0 - vDotH, 5.0);

        result += min(fresnel * (piD * visibility), MaxSpecular);
    }
    return result;
}

// Shadow ray towards a light, stopping short of the lamp's own fixture: part spotlights sit inside their housing,
// behind a lens facing the lit side (the last 30 cm, at most half the way, are not tested)
bool LightVisible(GILight light, float3 position, float3 normal, float3 toLight, float distance)
{
    const float owner = light.owner;
    RayDesc shadowRay;
    shadowRay.Origin = position + normal * (IsDirectional(light) ? 0.005 : max(distance * 1e-3, 0.005));
    shadowRay.Direction = toLight;
    shadowRay.TMin = 0.0;
    shadowRay.TMax = max(distance - min(0.3, distance * 0.5), 0.0);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    if (owner <= 0.0)
    {
        query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, shadowRay);
        PROCEED_WITH_ALPHA_TEST(query)
        APPLY_DEPTH_MASKS_ANY_HIT(query, Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, shadowRay)
        return query.CommittedStatus() != COMMITTED_TRIANGLE_HIT;
    }

    // Every triangle as a candidate: the owner's instances are skipped, the others alpha tested
    query.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES | RAY_FLAG_FORCE_NON_OPAQUE, s_rayMask, shadowRay);
    while (query.Proceed())
    {
        if (InstanceEmissive[query.CandidateInstanceIndex()].w == -owner)
            continue;
        if (CANDIDATE_PASSES(query))
            query.CommitNonOpaqueTriangleHit();
    }
    return query.CommittedStatus() != COMMITTED_TRIANGLE_HIT;
}

// One of the lights, picked with a probability following its unshadowed light (luminance), visibility by a shadow ray,
// divided by that probability: the light of all of them on average, shaded (HitBrdf, minRoughness) towards view
float3 SampleLights(float3 position, Surface s, float3 view, bool specularOn, float minRoughness, float u, uint count)
{
    float3 normal = s.normal;
    count = min(count, MaxLights);
    float total = 0.0;
    for (uint i = 0; i < count; i++)
    {
        float3 toLight; float distance;
        total += dot(LightContribution(Lights[i], position, normal, toLight, distance), float3(0.299, 0.587, 0.114));
    }
    if (total <= 0.0)
        return 0.0;

    float target = u * total, sum = 0.0;
    for (uint j = 0; j < count; j++)
    {
        float3 toLight; float distance;
        float3 light = LightContribution(Lights[j], position, normal, toLight, distance);
        float weight = dot(light, float3(0.299, 0.587, 0.114));
        sum += weight;
        if (weight <= 0.0 || (sum < target && j + 1 < count))
            continue;

        return LightVisible(Lights[j], position, normal, toLight, distance) ? light * HitBrdf(s, view, toLight, specularOn, minRoughness) * (total / weight) : 0.0;
    }
    return 0.0;
}

// Every light with its own shadow ray: exact, no noise (the world debug view, the glass mirrors)
float3 AllLights(float3 position, Surface s, float3 view, uint count, bool specularOn, float minRoughness)
{
    float3 normal = s.normal;
    float3 sum = 0.0;
    for (uint i = 0; i < min(count, MaxLights); i++)
    {
        float3 toLight; float distance;
        float3 light = LightContribution(Lights[i], position, normal, toLight, distance);
        if (any(light > 0.0) && LightVisible(Lights[i], position, normal, toLight, distance))
            sum += light * HitBrdf(s, view, toLight, specularOn, minRoughness);
    }
    return sum;
}
