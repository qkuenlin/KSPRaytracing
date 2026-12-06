// One bounce of diffuse indirect light (first RTGI step, shown by the world debug view's GI mode): from each pixel of the
// G-buffer, one cosine distributed ray around its normal. A hit is lit by the sun (ray traced shadow) plus its own
// emission and one of the point and spot lights (picked by its unshadowed contribution, ray traced shadow); a miss takes the environment (the reflection probe as a lat-long map, KSPRaytracing/WorldDebug pass 1).
// Output: rgb = the ray's radiance (its average over the pixels is the irradiance / pi, Unity's ambient convention: the
// pixel's diffuse indirect light is its albedo times this), w = 1, 0 on sky. A new random pattern every frame.
// Denoised (FlagDenoise): Output is left alone, the radiance goes to NRD ReLAX's inputs instead, in linear (KSP's values
// are gamma space: averaging them there would darken the sparse bright hits), GIResolve.hlsl writes Output afterwards.
// Reflections (FlagReflection): the same, with the ray sampled from the GGX lobe of the pixel's view direction and
// roughness (Guide w = 1 + smoothness) instead of the cosine lobe: rgb = the radiance averaged over the lobe (the
// reflection probe's convention, the composite applies the environment BRDF), denoised by ReLAX specular.
// Water (WaterSurfaceAt, AlphaTest.hlsli): fully smooth, whatever the G-buffer says. The smoothness used is passed to
// GIResolve.hlsl in Output's w when denoised (1 + smoothness, 0 on sky; the resolve overwrites it).
// Below the render resolution (scale > 1): one ray per scale x scale block, from the block's center pixel
// (TraceSource), everything written at the trace resolution, GIUpsample.hlsl brings it to the render resolution.

#include "AlphaTest.hlsli"
#include "Surface.hlsli"
#include "NRD.hlsli"
#include "Sampling.hlsli"

Texture2D<float4> Input : register(t0);         // the shadow pass's ray origins (ShadowInputs pass 0), w = 0 on sky
RaytracingAccelerationStructure Scene : register(t1);
#include "Lights.hlsli"
Texture2D<float4> Guide : register(t4);         // world normals (ShadowInputs pass 1), w = 0 on sky
Texture2D<float2> BlueNoise : register(t5);     // 64x64 tile, two independent channels
Texture2D<float4> Environment : register(t7);   // lat-long, u = atan2(x, z), v = asin(y) (bottom row first)

RWTexture2D<float4> Output : register(u0);
RWTexture2D<float4> RelaxIn0 : register(u1);    // IN_DIFF/SPEC_RADIANCE_HITDIST, or IN_DIFF/SPEC_SH0 (FlagSh)
RWTexture2D<float4> RelaxIn1 : register(u2);    // IN_DIFF/SPEC_SH1 (FlagSh)

struct Constants
{
    float3 lightDir;    // towards the sun
    float maxDistance;  // indirect rays
    float3 sunColor;    // the sun light's color * intensity
    float shadowMaxDistance;
    uint width;
    uint height;
    uint frame;         // varies the random pattern
    uint mode;          // RaytracedShadows.GIDebugMode
    uint flags;         // Flag*
    uint lightCount;
    uint scale;         // render pixels per traced pixel, per axis (1: full resolution)
    uint padding;
    float3 cameraPos;   // world space (FlagReflection's view direction)
    float padding2;
};

static const uint FlagDenoise = 1; // ReLAX inputs instead of Output
static const uint FlagSh = 2;      // ReLAX SH inputs (with FlagDenoise; diffuse or specular, the same packing)
static const uint FlagSpecular = 4; // specular highlights at the hits (HitBrdf)
static const uint FlagReflection = 8; // GGX lobe around the view's reflection instead of the cosine lobe

// Diagnostics (RaytracedShadows.GIDebugMode): what the result is made of
static const uint ModeResult = 0;
static const uint ModeHits = 1;        // hit: green, darker with distance (1 km black); miss: blue
static const uint ModeHitAlbedo = 2;   // albedo of the surface hit, black on miss
static const uint ModeHitSun = 3;      // the sun and lights on the surface hit, black on miss
static const uint ModeHitEmission = 4; // emission of the surface hit, black on miss
static const uint ModeEnvironment = 5; // the environment along the ray on miss, black on hit
static const uint ModeNormal = 6;      // the G-buffer normal (guide) the rays are sampled around
static const uint ModeSmoothness = 7;  // the smoothness the reflection rays' lobe comes from (guide w - 1, water 1)

ConstantBuffer<Constants> g_Constants : register(b0);

static float s_smoothness = 0.0; // the pixel's, for Write

static const float Pi = 3.14159265;

// Keep in sync with WorldDebug.shader pass 1
float3 SampleEnvironment(float3 direction)
{
    float2 uv = float2(atan2(direction.x, direction.z) / (2.0 * Pi) + 0.5, asin(clamp(direction.y, -1.0, 1.0)) / Pi + 0.5);
    return Environment.SampleLevel(AlphaSampler, uv, 0).rgb;
}

void Write(uint2 pixel, float3 radiance, float hitDist, float3 direction, bool valid)
{
    if ((g_Constants.flags & FlagDenoise) == 0)
    {
        // Invalid values (NaN, infinite, negative) in magenta
        if (any(!isfinite(radiance)) || any(radiance < 0.0))
            radiance = float3(1.0, 0.0, 1.0);
        Output[pixel] = valid ? float4(radiance, 1.0) : 0.0;
        return;
    }

    // The smoothness for GIResolve.hlsl (the color is left as it was: shown if the denoiser fails)
    Output[pixel] = float4(Output[pixel].rgb, valid ? 1.0 + s_smoothness : 0.0);

    // Sky pixels: ignored by ReLAX (view depth beyond its range)
    float3 linearRadiance = valid ? pow(max(radiance, 0.0), 2.2) : 0.0;
    if (g_Constants.flags & FlagSh)
    {
        float4 sh1;
        RelaxIn0[pixel] = RELAX_FrontEnd_PackSh(linearRadiance, hitDist, direction, sh1, true);
        RelaxIn1[pixel] = sh1;
    }
    else
    {
        RelaxIn0[pixel] = RELAX_FrontEnd_PackRadianceAndHitDist(linearRadiance, hitDist, true);
    }
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    // The traced pixel's source in the render resolution inputs: its block's center (GIUpsample.hlsl's convention)
    uint2 inputSize;
    Input.GetDimensions(inputSize.x, inputSize.y);
    uint2 source = min(id.xy * g_Constants.scale + g_Constants.scale / 2, inputSize - 1);
    float4 input = Input[source];
    float4 guide = Guide[source];
    if (input.w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Write(id.xy, 0.0, 0.0, float3(0.0, 0.0, 1.0), false);
        return;
    }
    float3 normal = normalize(guide.xyz);
    uint mode = g_Constants.mode;
    const bool reflection = (g_Constants.flags & FlagReflection) != 0;
    s_smoothness = saturate(guide.w - 1.0);
    if (reflection || mode == ModeSmoothness)
    {
        float3 toSurface = input.xyz - g_Constants.cameraPos;
        float distance = length(toSurface);
        if (distance > 1e-4 && WaterSurfaceAt(Scene, g_Constants.cameraPos, toSurface / distance, distance))
            s_smoothness = 1.0;
    }
    if (mode == ModeNormal)
    {
        Write(id.xy, normal * 0.5 + 0.5, g_Constants.maxDistance, normal, true);
        return;
    }
    if (mode == ModeSmoothness)
    {
        Write(id.xy, s_smoothness.xxx, g_Constants.maxDistance, normal, true);
        return;
    }

    // The pixel's blue noise shifted along the R2 sequence by frame (reflections: another part of the tile, so they
    // don't follow the GI's pattern). The sequence loops over 32 frames, about ReLAX's history (NRD's recommendation).
    uint2 noisePixel = reflection ? id.xy + uint2(32, 17) : id.xy;
    float2 u = frac(BlueNoise[noisePixel & 63] + R2Step * (float)(g_Constants.frame & 31));
    float3 direction;
    float coneAngle = 0.035; // the texture level of a wide ray: diffuse bounces don't need detail (about a 2 degree cone)
    if (reflection)
    {
        // GGX lobe (Sampling.hlsli): Unity's roughness from the smoothness, around the view's reflection
        float perceptualRoughness = 1.0 - s_smoothness;
        float alpha = max(perceptualRoughness * perceptualRoughness, 0.002);
        direction = SampleGGXReflection(normalize(g_Constants.cameraPos - input.xyz), normal, alpha, u);
        coneAngle = clamp(alpha, 0.002, 0.035);
    }
    else
    {
        direction = SampleCosine(normal, u);
    }

    RayDesc ray;
    ray.Origin = input.xyz;
    ray.Direction = direction;
    ray.TMin = 0.0;
    ray.TMax = g_Constants.maxDistance;

    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, 0xFF, ray);
    PROCEED_WITH_ALPHA_TEST(query)

    float3 radiance;
    float hitDist = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? query.CommittedRayT() : g_Constants.maxDistance;
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
    {
        radiance = mode == ModeHits ? float3(0.0, 0.0, 1.0) : (mode == ModeResult || mode == ModeEnvironment) ? SampleEnvironment(direction) : 0.0;
    }
    else if (mode == ModeHits || mode == ModeEnvironment)
    {
        radiance = mode == ModeHits ? float3(0.0, saturate(1.0 - log10(max(query.CommittedRayT(), 1.0)) / 3.0), 0.0) : 0.0;
    }
    else
    {
        float t = query.CommittedRayT();
        Surface surface = GetSurface(query.CommittedInstanceIndex(), query.CommittedInstanceContributionToHitGroupIndex(), query.CommittedGeometryIndex(),
                                     query.CommittedPrimitiveIndex(), query.CommittedTriangleBarycentrics(),
                                     (float3x3)query.CommittedWorldToObject3x4(), direction,
                                     query.CommittedObjectRayOrigin() + query.CommittedObjectRayDirection() * t,
                                     t * coneAngle);

        float3 sun = 0.0;
        float nDotL = dot(surface.normal, g_Constants.lightDir);
        if (nDotL > 0.0 && any(g_Constants.sunColor > 0.0))
        {
            // Sun visibility from the hit, pulled back along the ray and off the surface
            RayDesc shadowRay;
            shadowRay.Origin = ray.Origin + direction * (t - max(t * 1e-4, 0.005)) + surface.normal * max(t * 1e-4, 0.005);
            shadowRay.Direction = g_Constants.lightDir;
            shadowRay.TMin = 0.0;
            shadowRay.TMax = g_Constants.shadowMaxDistance;

            RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> shadowQuery;
            shadowQuery.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, 0xFF, shadowRay); // as ShadowRays
            PROCEED_WITH_ALPHA_TEST(shadowQuery)
            if (shadowQuery.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
                sun = g_Constants.sunColor * nDotL * HitBrdf(surface, -direction, g_Constants.lightDir, (g_Constants.flags & FlagSpecular) != 0, GIMinRoughness);
        }

        // The lights: another random number for the pick (the pixel's blue noise along another R2 offset)
        float3 lights = 0.0;
        if (g_Constants.lightCount > 0 && (mode == ModeResult || mode == ModeHitSun))
        {
            float pick = frac(u.x * 0.6180339887 + u.y + 0.3141592);
            float3 hit = ray.Origin + direction * (t - max(t * 1e-4, 0.005));
            lights = SampleLights(hit, surface, -direction, (g_Constants.flags & FlagSpecular) != 0, pick, g_Constants.lightCount);
        }

        radiance = mode == ModeHitAlbedo ? surface.albedo : mode == ModeHitSun ? sun + lights : mode == ModeHitEmission ? surface.emissive : sun + lights + surface.emissive;
    }

    Write(id.xy, radiance, hitDist, direction, true);
}
