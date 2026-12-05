// The surface of a ray hit in the ray tracing world: its interpolated vertex data (UVs, smooth normal, colors) and its
// material's albedo.

#pragma once

#include "Materials.hlsli"

// Per TLAS instance: the emitted color of its MaterialInstanceEmissive submeshes (lights switched or faded at runtime:
// cockpit and cabin lights, lamps, the KSC's lights at night)
StructuredBuffer<float4> InstanceEmissive : register(t6);

struct Surface
{
    bool hasData;    // vertex data: uv and the smooth normal (without: the normal faces the ray, the albedo is the color)
    float2 uv;       // the mesh's UV0 (before the material's tiling), 0 without
    float2 uv1;      // its UV1 when stored (masks), otherwise UV0
    float3 normal;   // world space, unit, on the side the ray came from
    float3 albedo;   // main texture * color, as Unity's textures hold them (gamma space); metals: their diffuse part
    float alpha;
    float3 specular; // specular color (reflectance at normal incidence for metals), 0 = diffuse only
    float smoothness; // 0 rough - 1 mirror
    float3 emissive; // emitted color (gamma space, as the material's)
};

// A hit's surface. instance: its TLAS instance index. worldToObject: (float3x3) of its WorldToObject3x4(); normals transform by its transpose (correct
// with non-uniform scales). objectPosition: the hit in object space (planar mapped materials). footprint: the ray's
// width at the hit in world meters, across the ray (its cone: spread angle times distance), for the texture levels;
// 0 = the most detailed.
Surface GetSurface(uint instance, uint contribution, uint geometryIndex, uint primitive, float2 barycentrics, float3x3 worldToObject,
                   float3 rayDirection, float3 objectPosition, float footprint)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];

    Surface s;
    s.hasData = g.dataStart != NoSlot;
    s.uv = 0.0;
    s.uv1 = 0.0;
    s.normal = -rayDirection;
    float4 albedo = g.color;
    float3 specular = g.specular.rgb;
    float smoothness = g.specular.a;
    float3 emissive = g.emissive.rgb;
    if (g.flags & MaterialInstanceEmissive)
        emissive *= InstanceEmissive[instance].rgb;
    float metallic = 0.0;

    if (s.hasData)
    {
        TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, primitive);
        float w0 = 1.0 - barycentrics.x - barycentrics.y;
        if (t.attributes & VertexHasUv0)
            s.uv = InterpolateUv(t.uv0, barycentrics);
        s.uv1 = (t.attributes & VertexHasUv1) ? InterpolateUv(t.uv1, barycentrics) : s.uv;

        float3 objectNormal = DecodeOct16(TriangleShort(t, 0)) * w0 + DecodeOct16(TriangleShort(t, 1)) * barycentrics.x +
                              DecodeOct16(TriangleShort(t, 2)) * barycentrics.y;
        float3 normal = mul(objectNormal, worldToObject);
        normal = any(normal != 0.0) ? normalize(normal) : -rayDirection;
        s.normal = dot(normal, rayDirection) > 0.0 ? -normal : normal; // back faces: seen from behind

        // On the surface (stretched where the ray grazes it, at most 4x), in object space meters
        footprint *= length(worldToObject[0]) / max(abs(dot(s.normal, rayDirection)), 0.25);

        if (g.flags & MaterialBlend)
        {
            float4 first = g.color, second = g.color2;
            bool planar = (g.flags & MaterialFirstObjectXZ) != 0;
            float uv1Density = (t.attributes & VertexHasUv1) ? g.uvDensity.y : g.uvDensity.x;
            if (g.albedoSlot != NoSlot)
                first *= SampleMaterial(g.albedoSlot, planar ? objectPosition.xz : s.uv, g.st, planar ? 1.0 : g.uvDensity.x, footprint);
            if (g.albedo2Slot != NoSlot)
                second *= SampleMaterial(g.albedo2Slot, s.uv, g.st2, g.uvDensity.x, footprint);
            float mask = g.maskSlot != NoSlot ? SampleMaterial(g.maskSlot, s.uv1, g.maskSt, uv1Density, footprint).r : 0.0;
            albedo = lerp(first, second, mask);
        }
        else if (g.albedoSlot != NoSlot)
        {
            float4 texel = SampleMaterial(g.albedoSlot, s.uv, g.st, g.uvDensity.x, footprint);
            albedo *= texel;
            if (g.flags & MaterialSpecularInAlbedoAlpha)
                specular *= texel.a;
        }

        float4 specularTexel = g.specularSlot != NoSlot ? SampleMaterial(g.specularSlot, s.uv, g.specularSt, g.uvDensity.x, footprint) : 1.0;
        if (g.flags & MaterialMetallic)
            metallic = saturate(specular.r * specularTexel.r);
        else
            specular *= specularTexel.rgb;
        if (g.flags & MaterialSmoothnessInSpecularAlpha)
            smoothness *= specularTexel.a;

        if (g.emissiveSlot != NoSlot)
            emissive *= SampleMaterial(g.emissiveSlot, s.uv, g.emissiveSt, g.uvDensity.x, footprint).rgb;

        if ((g.flags & MaterialVertexColor) && (t.attributes & VertexHasColors))
        {
            albedo.rgb *= UnpackRgb565(TriangleShort(t, 3)) * w0 + UnpackRgb565(TriangleShort(t, 4)) * barycentrics.x +
                          UnpackRgb565(TriangleShort(t, 5)) * barycentrics.y;
        }
    }

    if (g.flags & MaterialMetallic)
    {
        // Unity's Standard: metals reflect their albedo, dielectrics about 4% (in gamma space, as Unity's unity_ColorSpaceDielectricSpec)
        specular = lerp(0.220916301, albedo.rgb, metallic);
        albedo.rgb *= 1.0 - metallic;
    }

    s.albedo = albedo.rgb;
    s.alpha = albedo.a;
    s.specular = specular;
    s.smoothness = saturate(smoothness);
    s.emissive = emissive;
    return s;
}
