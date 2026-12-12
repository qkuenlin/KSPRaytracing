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

// Parallax Continued's terrain (Custom/Parallax, MaterialParallaxTerrain; NativeScene.SetParallaxTerrain): its texture
// sets, low (albedo slot), mid (albedo2), high (mask) and steep (specular), mapped on the planet relative world position
// at st.x per meter, each mixed with the vertex color by its channel of the influence map (emissive slot, INFLUENCE_MAPPING:
// lerp(vertex color * (luminance + 0.5), texture, influence)), blended by altitude (st2: low-mid start and end, mid-high
// start and end; maskSt.w: Parallax's PARALLAX_* blend, NativeScene.ParallaxBlendKeywords) then towards steep by the slope
// (maskSt: power, contrast, midpoint). Parallax's displacement based blending (ADVANCED_BLENDING) and distance scales are
// left out. planet: the body's center in object space and its radius (InstanceEmissive, NativeScene.InstancePlanetOf),
// w <= 0 unknown: the mid texture, mapped on the object position.
float3 ParallaxLayer(uint slot, float3 position, float3 w, float perMeter, float footprint, float3 vertexColor, float influence)
{
    if (slot == NoSlot)
        return 0.5;
    float3 color = SampleTriplanar(slot, position, w, perMeter, footprint).rgb;
    float luminance = dot(color, float3(0.21, 0.72, 0.07)) + 0.5;
    return lerp(vertexColor * luminance, color, influence);
}

float3 ParallaxTerrainAlbedo(GeometryInfo g, float4 planet, float3 objectPosition, float3x3 worldToObject, float3 worldNormal,
                             float footprint, float3 vertexColor)
{
    // World axes and meters (a uniform scale s: worldToObject is R^T / s, so mul(v, it) is R v / s)
    float scale2 = 1.0 / max(dot(worldToObject[0], worldToObject[0]), 1e-12);
    footprint *= sqrt(scale2);
    bool hasPlanet = planet.w > 0.0;
    float3 position = mul(hasPlanet ? objectPosition - planet.xyz : objectPosition, worldToObject) * scale2;
    float distance = length(position);
    float altitude = hasPlanet ? distance - planet.w : g.st2.y;
    float3 up = hasPlanet && distance > 0.0 ? position / distance : worldNormal;

    // Parallax's GetSlope: 1 steep
    float slope = pow(abs(dot(up, worldNormal)), g.maskSt.x);
    float steep = 1.0 - saturate((slope - g.maskSt.z) * g.maskSt.y + g.maskSt.z);

    // Its altitude blend (GetPercentageAltitudeBetween, BLEND_TEXTURES)
    float lowMidRange = g.st2.y - g.st2.x, midHighRange = g.st2.w - g.st2.z;
    float lowMid = saturate((altitude - g.st2.x) / (abs(lowMidRange) > 1e-4 ? lowMidRange : 1e-4));
    float midHigh = saturate((altitude - g.st2.z) / (abs(midHighRange) > 1e-4 ? midHighRange : 1e-4));
    uint mode = (uint)g.maskSt.w;
    float3 weights; // low, mid, high
    if (mode == 0)
        weights = altitude / (g.st2.z + g.st2.y) < 0.5 ? float3(1.0 - lowMid, lowMid, 0.0) : float3(0.0, 1.0 - midHigh, midHigh);
    else if (mode == 1)
        weights = float3(1.0 - lowMid, lowMid, 0.0);
    else if (mode == 2)
        weights = float3(0.0, 1.0 - midHigh, midHigh);
    else
        weights = float3(mode == 3, mode == 4, mode == 5);
    if (!hasPlanet)
        weights = float3(0.0, 1.0, 0.0), steep = 0.0;

    // The projections (Parallax's biplanar weights are sharp: the faint third one is left out)
    float3 w = pow(abs(worldNormal), 8.0);
    w = select(w >= max(w.x, max(w.y, w.z)) * 0.05, w, 0.0);
    w /= max(w.x + w.y + w.z, 1e-8);

    float perMeter = g.st.x;
    float4 influence = g.emissiveSlot != NoSlot ? SampleTriplanar(g.emissiveSlot, position, w, perMeter, footprint) : 1.0;
    float3 altitudeColor = 0.0;
    [branch] if (weights.x > 0.0) altitudeColor += weights.x * ParallaxLayer(g.albedoSlot, position, w, perMeter, footprint, vertexColor, influence.r);
    [branch] if (weights.y > 0.0) altitudeColor += weights.y * ParallaxLayer(g.albedo2Slot, position, w, perMeter, footprint, vertexColor, influence.g);
    [branch] if (weights.z > 0.0) altitudeColor += weights.z * ParallaxLayer(g.maskSlot, position, w, perMeter, footprint, vertexColor, influence.b);
    float3 steepColor = 0.0;
    [branch] if (steep > 0.0) steepColor = ParallaxLayer(g.specularSlot, position, w, perMeter, footprint, vertexColor, influence.a);
    return lerp(altitudeColor, steepColor, steep);
}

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

        float3 vertexColor = 1.0;
        if ((g.flags & (MaterialVertexColor | MaterialParallaxTerrain)) && (t.attributes & VertexHasColors))
            vertexColor = UnpackRgb565(TriangleShort(t, 3)) * w0 + UnpackRgb565(TriangleShort(t, 4)) * barycentrics.x +
                          UnpackRgb565(TriangleShort(t, 5)) * barycentrics.y;

        if (g.flags & MaterialParallaxTerrain)
        {
            // Its texture slots are Parallax's: no specular or emissive textures
            albedo.rgb = ParallaxTerrainAlbedo(g, InstanceEmissive[instance], objectPosition, worldToObject, s.normal, footprint, vertexColor);
        }
        else
        {
            if (g.flags & MaterialBlend)
            {
                float4 first = g.color, second = g.color2;
                bool planar = (g.flags & MaterialFirstObjectXZ) != 0;
                float uv1Density = (t.attributes & VertexHasUv1) ? g.uvDensity.y : g.uvDensity.x;
                if (g.albedoSlot != NoSlot)
                {
                    float2 uv = planar ? objectPosition.xz : s.uv;
                    float density = planar ? 1.0 : g.uvDensity.x;
                    float4 texel = SampleMaterial(g.albedoSlot, uv, g.st, density, footprint);
                    if ((g.flags & MaterialParallaxInfluence) && g.emissiveSlot != NoSlot)
                    {
                        // Parallax's INFLUENCE_MAPPING: towards its _TerrainColor (the instance's, NativeScene's
                        // InstanceTerrainColorOf, times the material's) times the texture's luminance + 0.5 where the
                        // influence map's channel (emissiveSt) is low
                        float influence = dot(SampleMaterial(g.emissiveSlot, uv, g.st, density, footprint), g.emissiveSt);
                        float luminance = dot(texel.rgb, float3(0.21, 0.72, 0.07)) + 0.5;
                        float3 terrainColor = g.color.rgb * InstanceEmissive[instance].rgb;
                        first.rgb = lerp(terrainColor * luminance, texel.rgb, influence);
                    }
                    else
                        first *= texel;
                }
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

            if (g.emissiveSlot != NoSlot && !(g.flags & MaterialParallaxInfluence))
                emissive *= SampleMaterial(g.emissiveSlot, s.uv, g.emissiveSt, g.uvDensity.x, footprint).rgb;

            if (g.flags & MaterialVertexColor)
                albedo.rgb *= vertexColor;
            // Parallax's scatters: times their terrain color (coloredByTerrain, white otherwise)
            if (g.flags & MaterialTerrainTint)
                albedo.rgb *= InstanceEmissive[instance].rgb;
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
