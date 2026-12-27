// The light a ray's hit sends back along it, the same for the GI and reflection rays (IndirectRays.hlsl) and the RT world
// view's Lit mode (WorldDebugRays.hlsl): the sun with its ray traced shadow, the point and spot lights, and the sky and
// reflection probe. Include after Lights.hlsli (Scene, AlphaSampler).
#ifndef HIT_LIGHTING_HLSLI
#define HIT_LIGHTING_HLSLI

Texture2D<float4> Environment : register(t7);   // lat-long, u = atan2(x, z), v = asin(y) (bottom row first), with the
                                                // hits' prefiltered tiles (GIDebug.shader pass 1's layout)

static const float Pi = 3.14159265;

// The environment's layout (GIDebug.shader pass 1, WorldDebug.shader): the rays' lat-long map over v in [0, 8/9), then
// 8 tiles over [8/9, 1), each 1/8 of the width: tile k = a probe's mip k (Unity's prefiltered roughness levels)
static const float EnvironmentSharp = 8.0 / 9.0;
static const uint EnvironmentTiles = 8;

float2 LatLong(float3 direction)
{
    return float2(atan2(direction.x, direction.z) / (2.0 * Pi) + 0.5, asin(clamp(direction.y, -1.0, 1.0)) / Pi + 0.5);
}

// The rays' map along direction (the misses)
float3 SampleEnvironment(float3 direction)
{
    float2 size;
    Environment.GetDimensions(size.x, size.y);
    float2 uv = LatLong(direction);
    uv.y = min(uv.y * EnvironmentSharp, EnvironmentSharp - 0.5 / size.y); // no bleeding from the tiles
    return Environment.SampleLevel(AlphaSampler, uv, 0).rgb;
}

// The prefiltered environment along direction at a level (0 to EnvironmentTiles - 1, fractional: two tiles blended),
// each tile sampled half a texel inside its edges
float3 SampleEnvironmentTile(float3 direction, float level)
{
    float2 size;
    Environment.GetDimensions(size.x, size.y);
    float2 tileSize = float2(size.x / EnvironmentTiles, size.y * (1.0 - EnvironmentSharp));
    float2 texel = clamp(LatLong(direction) * tileSize, 0.5, tileSize - 0.5);
    level = clamp(level, 0.0, EnvironmentTiles - 1.0);
    float tile = floor(level);
    float next = min(tile + 1.0, EnvironmentTiles - 1.0);
    float y = (size.y * EnvironmentSharp + texel.y) / size.y;
    float3 a = Environment.SampleLevel(AlphaSampler, float2((tile * tileSize.x + texel.x) / size.x, y), 0).rgb;
    float3 b = Environment.SampleLevel(AlphaSampler, float2((next * tileSize.x + texel.x) / size.x, y), 0).rgb;
    return lerp(a, b, level - tile);
}

// Unity's roughness to its prefiltered levels (perceptualRoughnessToMipmapLevel, UNITY_SPECCUBE_LOD_STEPS 6)
float EnvironmentLevel(float perceptualRoughness)
{
    return perceptualRoughness * (1.7 - 0.7 * perceptualRoughness) * 6.0;
}

// The split sum's environment BRDF, analytic (Karis, "Physically Based Shading on Mobile")
float3 EnvironmentBrdf(float3 specular, float perceptualRoughness, float nDotV)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = perceptualRoughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * nDotV)) * r.x + r.y;
    float2 ab = float2(-1.04, 1.04) * a004 + r.zw;
    return specular * ab.x + ab.y;
}

struct HitLightInputs
{
    float3 lightDir;         // towards the sun
    float3 sunColor;         // its color * intensity
    float shadowMaxDistance;
    uint lightCount;         // point, spot and reentry lights (Lights.hlsli)
    bool allLights;          // each of them, exact; else one picked at random (pick), all of them on average
    float pick;
    bool specularOn;         // specular highlights and reflections at the hit
    float minRoughness;
};

struct HitLight
{
    float3 sun;
    float3 lights;
    float3 ambient; // the sky and the reflection probe
};

// Sun visibility from the hit, pulled back along the ray and off the surface
bool HitSunVisible(Surface surface, float3 origin, float3 direction, float t, float3 lightDir, float shadowMaxDistance)
{
    RayDesc shadowRay;
    shadowRay.Origin = origin + direction * (t - max(t * 1e-4, 0.005)) + surface.normal * max(t * 1e-4, 0.005);
    shadowRay.Direction = lightDir;
    shadowRay.TMin = 0.0;
    shadowRay.TMax = shadowMaxDistance;

    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> shadowQuery;
    shadowQuery.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, shadowRay); // as ShadowRays
    PROCEED_WITH_ALPHA_TEST(shadowQuery)
    APPLY_DEPTH_MASKS_ANY_HIT(shadowQuery, Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, shadowRay)
    return shadowQuery.CommittedStatus() != COMMITTED_TRIANGLE_HIT;
}

// The hit at origin + direction * t
HitLight LightHit(Surface surface, float3 origin, float3 direction, float t, HitLightInputs inputs)
{
    HitLight light;

    light.sun = 0.0;
    float nDotL = dot(surface.normal, inputs.lightDir);
    if (nDotL > 0.0 && any(inputs.sunColor > 0.0) &&
        HitSunVisible(surface, origin, direction, t, inputs.lightDir, inputs.shadowMaxDistance))
        light.sun = inputs.sunColor * nDotL * HitBrdf(surface, -direction, inputs.lightDir, inputs.specularOn, inputs.minRoughness);

    light.lights = 0.0;
    if (inputs.lightCount > 0)
    {
        float3 hit = origin + direction * (t - max(t * 1e-4, 0.005));
        if (inputs.allLights)
            light.lights = AllLights(hit, surface, -direction, inputs.lightCount, inputs.specularOn, inputs.minRoughness);
        else
            light.lights = SampleLights(hit, surface, -direction, inputs.specularOn, inputs.minRoughness, inputs.pick, inputs.lightCount);
    }

    // The sky and reflection probe at the hit (the environment's prefiltered tiles, no occlusion): its diffuse along
    // the normal (the roughest level: about the cosine lobe), and with the specular highlights its reflection, at
    // the hit's roughness, times the environment BRDF (Unity's split sum)
    light.ambient = surface.albedo * SampleEnvironmentTile(surface.normal, EnvironmentLevel(1.0));
    if (inputs.specularOn && any(surface.specular > 0.0))
    {
        float perceptual = max(1.0 - surface.smoothness, inputs.minRoughness);
        float nDotV = saturate(dot(surface.normal, -direction));
        light.ambient += EnvironmentBrdf(surface.specular, perceptual, nDotV) *
                         SampleEnvironmentTile(reflect(direction, surface.normal), EnvironmentLevel(perceptual));
    }
    return light;
}

#endif
