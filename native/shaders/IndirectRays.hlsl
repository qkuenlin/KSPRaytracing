// Indirect rays from each pixel of the G-buffer, compiled as one of (CMakeLists.txt's permutations):
//   DIFFUSE  RTGI: one bounce of diffuse indirect light, one cosine distributed ray around the pixel's normal. Output:
//            rgb = the ray's radiance (its average over the pixels is the irradiance / pi, Unity's ambient convention:
//            the pixel's diffuse indirect light is its albedo times this), denoised by ReLAX diffuse.
//   SPECULAR RT reflections: the ray sampled from the GGX lobe of the pixel's view direction and roughness (Guide w =
//            1 + smoothness) instead: rgb = the radiance averaged over the lobe (the reflection probe's convention, the
//            composite applies the environment BRDF), denoised by ReLAX specular. Water (WaterSurfaceAt,
//            AlphaTest.hlsli): fully smooth, whatever the G-buffer says.
//   MIRROR   Glass mirror reflections (the helmets' visors, the IVA windows: transparent, not in the G-buffer): Input and
//            Guide are Unity's glass G-buffer (RaytracingCamera' glass pass: world positions, w = 1 on glass; normals
//            facing the camera), one exact mirror ray per pixel at the render resolution, every light summed (no
//            noise), never denoised: rgb = the mirrored radiance, w = 1 on glass. The composite applies the Fresnel.
//   DEBUG    (with DIFFUSE or SPECULAR) the diagnostic views (RaytracingCamera.GIDebugMode, Mode*) and the invalid values in
//            magenta; without it the mode is ignored: always the result.
// A hit is lit by the sun (ray traced shadow) plus its own emission, one of the point and spot lights (picked by its
// unshadowed contribution, ray traced shadow) and the environment's prefiltered levels (diffuse and specular, no
// occlusion); a miss takes the environment (the reflection probe as a lat-long map,
// KSPRaytracing/WorldDebug pass 1). Output: w = 1, 0 on sky. A new random pattern every frame.
// Denoised (FlagDenoise): Output's color is left alone, the radiance goes to NRD ReLAX's or ReBLUR's (FlagReblur) inputs
// instead, in linear (KSP's values are gamma space: averaging them there would darken the sparse bright hits),
// GIResolve.hlsl writes Output afterwards. Output's w tells it which pixels were traced: 1, 2 on the water (SPECULAR),
// 0 on sky.
// Split (PASS_TRACE then PASS_SHADE, with DIFFUSE or SPECULAR): the same rays and lighting in two dispatches, the
// trace pass's hits through the hit record (HitA to HitC). With the screen trace (ssFlags): PASS_SCREEN marches each
// ray in the depth buffer first and queues the ones it can't settle, PASS_ARGS makes the trace pass's indirect
// dispatch, PASS_TRACE ray traces the queued rays only.
// Below the render resolution (scale > 1): one ray per scale x scale block, from the block's center pixel
// (TraceSource), everything written at the trace resolution, GIUpsample.hlsl brings it to the render resolution.
// Checkerboard (checkerboard, denoised only): one pixel of each horizontal pair traced per frame (CheckerPixel), the
// denoiser's inputs packed into its left half (NRD's checkerboardMode), NRD reconstructs the others.

#if defined(DIFFUSE) + defined(SPECULAR) + defined(MIRROR) != 1
#error IndirectRays.hlsl: define one of DIFFUSE, SPECULAR or MIRROR
#endif
#if (defined(PASS_SCREEN) || defined(PASS_ARGS) || defined(PASS_TRACE) || defined(PASS_SHADE)) && (defined(MIRROR) || defined(DEBUG))
#error IndirectRays.hlsl: the split passes are for DIFFUSE and SPECULAR, without DEBUG
#endif
#ifndef DEBUG
#define DEBUG 0
#endif

#include "AlphaTest.hlsli"
#include "Surface.hlsli"
#include "NRD.hlsli"
#include "Sampling.hlsli"

Texture2D<float4> Input : register(t0);         // the shadow pass's ray origins (RayInputs pass 0), w = 0 on sky
RaytracingAccelerationStructure Scene : register(t1);
#include "Lights.hlsli"
#include "Ocean.hlsli"
Texture2D<float4> Guide : register(t4);         // world normals (RayInputs pass 1), w = 1 + smoothness, 0 on sky
Texture2D<float2> BlueNoise : register(t5);     // 64x64 tile, two independent channels
Texture2D<float4> Environment : register(t7);   // lat-long, u = atan2(x, z), v = asin(y) (bottom row first), with the
                                                // hits' prefiltered tiles (GIDebug.shader pass 1's layout)

RWTexture2D<float4> Output : register(u0);
RWTexture2D<float4> RelaxIn0 : register(u1);    // IN_DIFF/SPEC_RADIANCE_HITDIST, or IN_DIFF/SPEC_SH0 (FlagSh): ReLAX or ReBLUR
RWTexture2D<float4> RelaxIn1 : register(u2);    // IN_DIFF/SPEC_SH1 (FlagSh)
#ifdef PASS_SCREEN
// The screen trace's hits take their surface from the G-buffer: its albedo (GBuffer0) and specular (GBuffer1, rgb)
Texture2D<float4> ScreenAlbedo : register(t9);
Texture2D<float4> ScreenSpecular : register(t10);
#endif
RWTexture2D<float4> HitA : register(u3);        // the split pipeline's hit record (PASS_TRACE, PASS_SHADE)
RWTexture2D<uint4> HitB : register(u4);
RWTexture2D<uint4> HitC : register(u5);
#if defined(PASS_SCREEN) || defined(PASS_ARGS) || defined(PASS_TRACE)
// The rays the screen trace gave up on (PASS_SCREEN appends, PASS_TRACE traces them): x = the pixel (x | y << 16),
// y = the distance to start from (asuint); their count; the trace pass's indirect dispatch arguments (PASS_ARGS)
RWStructuredBuffer<uint2> Queue : register(u6);
RWStructuredBuffer<uint> Counter : register(u7);
RWStructuredBuffer<uint> Args : register(u8);
static const uint QueueGroupsX = 1024; // the trace pass's groups per row (dispatch dimensions are limited to 65535)
#endif

struct Constants
{
    float3 lightDir;    // towards the sun
    float maxDistance;  // indirect rays
    float3 sunColor;    // the sun light's color * intensity
    float shadowMaxDistance;
    uint width;
    uint height;
    uint frame;         // varies the random pattern
    uint mode;          // RaytracingCamera.GIDebugMode (DEBUG)
    uint flags;         // Flag*
    uint lightCount;
    uint scale;         // render pixels per traced pixel, per axis (1: full resolution)
    uint rayMask;       // the instances the view's rays see (0: all)
    float3 cameraPos;   // world space (SPECULAR's view direction)
    float missAmbient;  // added to the misses' environment (gamma space, grey): never pitch black in space or at night
    float4 ocean;       // Ocean.hlsli: the body's center, the sea level radius (0: no ocean)
    float4 oceanColor;  // rgb: the water's albedo
    row_major float4x4 viewProj; // the camera's projection * world to camera (Unity's GL convention): the screen trace
    float ssMaxDistance; // the screen trace's reach along the ray (meters)
    uint ssSteps;        // its samples along the ray
    float ssThickness;   // a hit: at most this fraction of the depth behind the depth buffer
    uint ssFlags;        // Ss*: PASS_TRACE's screen space trace (0: off)
    uint checkerboard;   // 0: every pixel; else 1 | (the traced column's parity on even rows) << 1 (CheckerPixel)
    uint3 padding3;
};

static const uint FlagDenoise = 1; // ReLAX inputs instead of Output
static const uint FlagSh = 2;      // ReLAX SH inputs (with FlagDenoise; diffuse or specular, the same packing)
static const uint FlagSpecular = 4; // specular highlights at the hits (HitBrdf)
static const uint FlagEon = 8;      // EON diffuse at the hits (HitBrdf, s_eonDiffuse)
static const uint FlagReblur = 16; // ReBLUR's packing instead of ReLAX's (with FlagDenoise)
static const uint FlagHitDistance = 32; // without FlagDenoise, full resolution: RelaxIn0 gets the ray's direction and w = its
                                        // hit distance (DLSS Ray Reconstruction's guide, RayReconstructionInputs.hlsl)
static const float MissDistance = 10000.0; // the sky's, there: its reflection moves as something far away

static const uint SsEnabled = 1;   // ssFlags: screen space trace before the ray tracing (PASS_TRACE)
static const uint SsEmission = 2;  // its hits' emission from a short ray at the hit (the G-buffer has none)

// The split passes' diagnostic (RaytracingCamera.GIDebugMode.ScreenTrace, any permutation): what each pixel's ray hit
static const uint ModeScreenTrace = 10;

// ReBLUR's hit distance normalization: keep in sync with Denoiser.h's ReblurHitDist* (ReblurSettings::hitDistanceParameters)
static const float3 ReblurHitDistParams = float3(3.0, 0.1, 20.0);

#if DEBUG
// Diagnostics (RaytracingCamera.GIDebugMode): what the result is made of
static const uint ModeResult = 0;
static const uint ModeHits = 1;        // hit: green, darker with distance (1 km black); miss: blue
static const uint ModeHitAlbedo = 2;   // albedo of the surface hit, black on miss
static const uint ModeHitSun = 3;      // the sun and lights on the surface hit, black on miss
static const uint ModeHitEmission = 4; // emission of the surface hit, black on miss
static const uint ModeEnvironment = 5; // the environment along the ray on miss, black on hit
static const uint ModeNormal = 6;      // the G-buffer normal (guide) the rays are sampled around
static const uint ModeRoughness = 9;   // perceptual roughness, 1 - the smoothness above (the GGX lobe's)
static const uint ModeSmoothness = 7;  // the smoothness the reflection rays' lobe comes from (guide w - 1, water 1)
static const uint ModeHitAmbient = 8;  // the sky and reflection probe on the surface hit, black on miss
#endif

ConstantBuffer<Constants> g_Constants : register(b0);

// Checkerboard (denoised only, NRD's checkerboardMode): half the pixels traced each frame, one per horizontal pair,
// alternating between rows and frames. The dispatch covers the pairs (a cell: x = the pair), the noisy inputs and the
// hit record are packed per cell (NRD: the left half), the rest (Input, Output, the noise) per pixel.
uint2 CheckerPixel(uint2 cell)
{
    if ((g_Constants.checkerboard & 1) == 0)
        return cell;
    return uint2(cell.x * 2 + ((cell.y ^ (g_Constants.checkerboard >> 1)) & 1), cell.y);
}
uint2 Cell(uint2 pixel)
{
    return (g_Constants.checkerboard & 1) != 0 ? uint2(pixel.x >> 1, pixel.y) : pixel;
}

static bool s_water = false;     // the pixel is on the water (SPECULAR, ModeSmoothness), for Write
static float s_viewZ = 0.0;      // the pixel's linear view depth, for Write (ReBLUR's hit distance normalization)
static float s_roughness = 1.0;  // the pixel's perceptual roughness (DIFFUSE: 1), for Write (the same) and the hit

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

// What a ray that hits nothing brings back: the environment plus the miss ambient (KSPRT_SetMissAmbient)
float3 MissRadiance(float3 direction)
{
    return SampleEnvironment(direction) + g_Constants.missAmbient;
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

// The traced pixel's source in the render resolution inputs: its block's center (GIUpsample.hlsl's convention)
uint2 TraceSource(uint2 id)
{
    uint2 inputSize;
    Input.GetDimensions(inputSize.x, inputSize.y);
    return min(id * g_Constants.scale + g_Constants.scale / 2, inputSize - 1);
}

void Write(uint2 pixel, float3 radiance, float hitDist, float3 direction, bool valid)
{
    if ((g_Constants.flags & FlagDenoise) == 0)
    {
#if DEBUG
        // Invalid values (NaN, infinite, negative) in magenta
        if (any(!isfinite(radiance)) || any(radiance < 0.0))
            radiance = float3(1.0, 0.0, 1.0);
#endif
        Output[pixel] = valid ? float4(radiance, 1.0) : 0.0;
        if (g_Constants.flags & FlagHitDistance)
            RelaxIn0[pixel] = valid ? float4(direction, hitDist >= g_Constants.maxDistance ? max(hitDist, MissDistance) : hitDist) : 0.0;
        return;
    }

    // The traced pixels (and the water) for GIResolve.hlsl (the color is left as it was: shown if the denoiser fails)
    Output[pixel] = float4(Output[pixel].rgb, valid ? (s_water ? 2.0 : 1.0) : 0.0);
    if (g_Constants.checkerboard & 1)
    {
        // The pair's other pixel (not traced this frame, NRD fills it in): its sky test, the water flag of this one
        uint2 other = uint2(pixel.x ^ 1, pixel.y);
        if (other.x < g_Constants.width)
        {
            uint2 source = TraceSource(other);
            float4 guide = Guide[source];
            bool otherValid = Input[source].w > 0.0 && guide.w > 0.0 && dot(guide.xyz, guide.xyz) >= 1e-6;
            Output[other] = float4(Output[other].rgb, otherValid ? (s_water ? 2.0 : 1.0) : 0.0);
        }
    }

    // Sky pixels: ignored by the denoiser (view depth beyond its range)
    float3 linearRadiance = valid ? pow(max(radiance, 0.0), 2.2) : 0.0;
    const bool sh = (g_Constants.flags & FlagSh) != 0;
    float4 sh1 = 0.0;
    if (g_Constants.flags & FlagReblur)
    {
        float normHitDist = valid ? REBLUR_FrontEnd_GetNormHitDist(hitDist, s_viewZ, ReblurHitDistParams, s_roughness) : 0.0;
        RelaxIn0[Cell(pixel)] = sh ? REBLUR_FrontEnd_PackSh(linearRadiance, normHitDist, direction, sh1, true)
                             : REBLUR_FrontEnd_PackRadianceAndNormHitDist(linearRadiance, normHitDist, true);
    }
    else
    {
        RelaxIn0[Cell(pixel)] = sh ? RELAX_FrontEnd_PackSh(linearRadiance, hitDist, direction, sh1, true)
                             : RELAX_FrontEnd_PackRadianceAndHitDist(linearRadiance, hitDist, true);
    }
    if (sh) RelaxIn1[Cell(pixel)] = sh1;
}

// The pixel's smoothness: the G-buffer's, 1 on the water (its G-buffer smoothness is the one below it; sets s_water)
float Smoothness(float3 surface, float4 guide)
{
    float3 toSurface = surface - g_Constants.cameraPos;
    float distance = length(toSurface);
    s_water = distance > 1e-4 && WaterSurfaceAt(Scene, g_Constants.cameraPos, toSurface / distance, distance);
    return s_water ? 1.0 : saturate(guide.w - 1.0);
}

// The pixel's blue noise shifted along the R2 sequence by frame (reflections: another part of the tile, so they don't
// follow the GI's pattern). The sequence loops over 32 frames, about ReLAX's history (NRD's recommendation).
float2 PixelNoise(uint2 id)
{
#ifdef SPECULAR
    uint2 noisePixel = id + uint2(32, 17);
#else
    uint2 noisePixel = id;
#endif
    return frac(BlueNoise[noisePixel & 63] + R2Step * (float)(g_Constants.frame & 31));
}


// The light a hit sends back along the ray: the sun (ray traced shadow) plus its emission, one of the lights and the
// environment's prefiltered levels. origin, direction: the ray's; t: the hit's distance; u: the pixel's noise.
float3 ShadeHit(Surface surface, float3 origin, float3 direction, float t, float2 u)
{
    // The hit's roughness at least the pixel's (SPECULAR: a rough surface's reflection doesn't need, and shouldn't show,
    // sharper highlights than its own lobe), and at least GIMinRoughness (fireflies)
#if defined(SPECULAR) || defined(MIRROR)
    const float minRoughness = max(GIMinRoughness, s_roughness);
#else
    const float minRoughness = GIMinRoughness;
#endif
    const bool specularOn = (g_Constants.flags & FlagSpecular) != 0;
#if DEBUG
    const uint mode = g_Constants.mode;
#endif

    float3 sun = 0.0;
    float nDotL = dot(surface.normal, g_Constants.lightDir);
    if (nDotL > 0.0 && any(g_Constants.sunColor > 0.0))
    {
        // Sun visibility from the hit, pulled back along the ray and off the surface
        RayDesc shadowRay;
        shadowRay.Origin = origin + direction * (t - max(t * 1e-4, 0.005)) + surface.normal * max(t * 1e-4, 0.005);
        shadowRay.Direction = g_Constants.lightDir;
        shadowRay.TMin = 0.0;
        shadowRay.TMax = g_Constants.shadowMaxDistance;

        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> shadowQuery;
        shadowQuery.TraceRayInline(Scene, RAY_FLAG_CULL_BACK_FACING_TRIANGLES, s_rayMask, shadowRay); // as ShadowRays
        PROCEED_WITH_ALPHA_TEST(shadowQuery)
        if (shadowQuery.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
            sun = g_Constants.sunColor * nDotL * HitBrdf(surface, -direction, g_Constants.lightDir, specularOn, minRoughness);
    }

    // The lights: another random number for the pick (the pixel's blue noise along another R2 offset)
    float3 lights = 0.0;
#if DEBUG
    if (g_Constants.lightCount > 0 && (mode == ModeResult || mode == ModeHitSun))
#else
    if (g_Constants.lightCount > 0)
#endif
    {
        float3 hit = origin + direction * (t - max(t * 1e-4, 0.005));
#ifdef MIRROR
        lights = AllLights(hit, surface, -direction, g_Constants.lightCount, specularOn, minRoughness); // not denoised: exact
#else
        float pick = frac(u.x * 0.6180339887 + u.y + 0.3141592);
        lights = SampleLights(hit, surface, -direction, specularOn, minRoughness, pick, g_Constants.lightCount);
#endif
    }

    // The sky and reflection probe at the hit (the environment's prefiltered tiles, no occlusion): its diffuse along
    // the normal (the roughest level: about the cosine lobe), and with the specular highlights its reflection, at
    // the hit's roughness, times the environment BRDF (Unity's split sum)
    float3 ambient = surface.albedo * SampleEnvironmentTile(surface.normal, EnvironmentLevel(1.0));
    if (specularOn && any(surface.specular > 0.0))
    {
        float perceptual = max(1.0 - surface.smoothness, minRoughness);
        float nDotV = saturate(dot(surface.normal, -direction));
        ambient += EnvironmentBrdf(surface.specular, perceptual, nDotV) *
                   SampleEnvironmentTile(reflect(direction, surface.normal), EnvironmentLevel(perceptual));
    }

#if DEBUG
    return mode == ModeHitAlbedo ? surface.albedo : mode == ModeHitSun ? sun + lights : mode == ModeHitEmission ? surface.emissive
         : mode == ModeHitAmbient ? ambient : sun + lights + surface.emissive + ambient;
#else
    return sun + lights + surface.emissive + ambient;
#endif
}

// The split pipeline (PASS_TRACE then PASS_SHADE, RaytracingCamera.SplitIndirect): the trace pass stores what it found
// per traced pixel in the hit record, the shade pass lights it. HitA: the ray's direction, w = the hit's distance
// (HitMiss: missed, HitNone: nothing traced, the pixel already written). HitB, HitC: the hit's surface, halves.
static const float HitMiss = -1.0;
static const float HitNone = -2.0;

uint PackHalves(float a, float b)
{
    return f32tof16(clamp(a, -65000.0, 65000.0)) | (f32tof16(clamp(b, -65000.0, 65000.0)) << 16);
}
float2 UnpackHalves(uint v)
{
    return float2(f16tof32(v & 0xFFFF), f16tof32(v >> 16));
}

#if defined(PASS_SCREEN) || defined(PASS_TRACE) || defined(PASS_SHADE)
// The pixel's own state (s_roughness, s_water) goes with the record: the shade pass doesn't redo the water test
// source: HitSource*, for ModeScreenTrace
static const uint HitSourceRay = 0;      // ray traced, no screen trace
static const uint HitSourceScreen = 1;   // the screen trace's hit
static const uint HitSourceFallback = 2; // ray traced after the screen trace gave up

void StoreHit(uint2 pixel, float3 direction, float t, Surface s, uint source)
{
    HitA[Cell(pixel)] = float4(direction, t);
    float pixelInfo = s_roughness + (s_water ? 2.0 : 0.0);
    HitB[Cell(pixel)] = uint4(PackHalves(s.normal.x, s.normal.y), PackHalves(s.normal.z, s.smoothness),
                        PackHalves(s.albedo.r, s.albedo.g), PackHalves(s.albedo.b, pixelInfo));
    HitC[Cell(pixel)] = uint4(PackHalves(s.specular.r, s.specular.g), PackHalves(s.specular.b, s.emissive.r),
                        PackHalves(s.emissive.g, s.emissive.b), source);
}

Surface LoadHit(uint2 pixel)
{
    uint4 b = HitB[Cell(pixel)];
    uint4 c = HitC[Cell(pixel)];
    float2 b0 = UnpackHalves(b.x), b1 = UnpackHalves(b.y), b2 = UnpackHalves(b.z), b3 = UnpackHalves(b.w);
    float2 c0 = UnpackHalves(c.x), c1 = UnpackHalves(c.y), c2 = UnpackHalves(c.z);
    Surface s;
    s.hasData = false;
    s.uv = 0.0;
    s.uv1 = 0.0;
    s.normal = normalize(float3(b0, b1.x));
    s.smoothness = b1.y;
    s.albedo = float3(b2, b3.x);
    s.alpha = 1.0;
    s.specular = float3(c0, c1.x);
    s.emissive = float3(c1.y, c2);
    s_water = b3.y >= 1.5;
    s_roughness = b3.y - (s_water ? 2.0 : 0.0);
    return s;
}
#endif

#ifdef PASS_ARGS
// The trace pass's indirect dispatch: 64 queued rays per group, QueueGroupsX groups per row
[numthreads(1, 1, 1)]
void main()
{
    uint groups = (Counter[0] + 63) / 64;
    Args[0] = min(groups, QueueGroupsX);
    Args[1] = (groups + QueueGroupsX - 1) / QueueGroupsX;
    Args[2] = 1;
}
#elif defined(PASS_SHADE)
// Lights the trace pass's hits (and the environment of its misses), writes the result as the fused pass does
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    s_rayMask = g_Constants.rayMask != 0 ? g_Constants.rayMask : 0xFF;
    s_eonDiffuse = (g_Constants.flags & FlagEon) != 0;
    const uint2 pixel = CheckerPixel(id.xy);
    if (pixel.x >= g_Constants.width || pixel.y >= g_Constants.height)
        return;

    float4 a = HitA[Cell(pixel)];
    if (a.w < HitMiss - 0.5)
        return; // sky: written by the trace pass

    float4 input = Input[TraceSource(pixel)];
    s_viewZ = input.w;
    float3 direction = a.xyz;
    float3 radiance;
    float hitDist;
    if (g_Constants.mode == ModeScreenTrace)
    {
        // Screen hit: green, ray traced after the screen trace: orange, ray traced alone: red, missed: blue (darker
        // after the screen trace)
        uint source = HitC[Cell(pixel)].w;
        float3 color = a.w < 0.0 ? (source == HitSourceFallback ? float3(0.0, 0.0, 0.5) : float3(0.0, 0.3, 1.0))
                     : source == HitSourceScreen ? float3(0.1, 1.0, 0.1) : source == HitSourceFallback ? float3(1.0, 0.5, 0.0) : float3(1.0, 0.0, 0.0);
        s_water = false;
        s_roughness = 1.0;
        Write(pixel, color, max(a.w, 0.0), direction, true);
        return;
    }
    if (a.w < 0.0)
    {
        // The pixel's state without a surface: the record's B still holds it
        float2 info = UnpackHalves(HitB[Cell(pixel)].w);
        s_water = info.y >= 1.5;
        s_roughness = info.y - (s_water ? 2.0 : 0.0);
        radiance = MissRadiance(direction);
        hitDist = g_Constants.maxDistance;
    }
    else
    {
        Surface surface = LoadHit(pixel);
        radiance = ShadeHit(surface, input.xyz, direction, a.w, PixelNoise(pixel));
        hitDist = a.w;
    }
    Write(pixel, radiance, hitDist, direction, true);
}
#else

#ifdef PASS_SCREEN
// The screen trace's results
static const uint ScreenHit = 1;      // hitPixel, hitT: a surface in the depth buffer
static const uint ScreenFallback = 2; // nothing found for sure: ray trace from tStart on

// The ray's distance at a fraction u of its screen segment (perspective correct: 1 / w is linear on screen)
float ScreenT(float u, float length, float w0, float w1)
{
    return length * (u / w1) / ((1.0 - u) / w0 + u / w1);
}

// Marches the ray in the depth buffer (Input, w = the linear view depth, 0 on sky and the masked pixels), conservative:
// the first time it is behind the depth buffer it's a hit if within the thickness (the depth there plus thickness),
// otherwise (behind something: unknown beyond), on sky, off screen or out of steps it gives up, the ray tracing
// starting from the last point known to be in front of the depth buffer, less a margin. Denser samples near the origin
// (squared), a binary search for the crossing.
uint ScreenTrace(float3 origin, float3 direction, float3 originNormal, float jitter, out uint2 hitPixel, out float hitT, out float tStart)
{
    hitPixel = 0;
    hitT = 0.0;
    tStart = 0.0;

    float2 size;
    Input.GetDimensions(size.x, size.y);
    float4 c0 = mul(g_Constants.viewProj, float4(origin, 1.0));
    float4 cd = mul(g_Constants.viewProj, float4(direction, 0.0));
    if (c0.w <= 1e-3)
        return ScreenFallback;

    // Along the ray up to the reach, staying in front of the camera
    float length = g_Constants.ssMaxDistance;
    const float nearW = max(c0.w * 0.05, 0.05);
    if (cd.w < 0.0)
        length = min(length, (c0.w - nearW) / -cd.w);
    if (length <= 0.0)
        return ScreenFallback;
    float4 c1 = c0 + cd * length;
    float w0 = c0.w, w1 = c1.w;
    float2 s0 = (c0.xy / w0 * 0.5 + 0.5) * size;
    float2 s1 = (c1.xy / w1 * 0.5 + 0.5) * size;
    float2 ds = s1 - s0;

    // The screen segment clipped to the screen (pixel centers)
    float uMax = 1.0;
    if (ds.x > 1e-6) uMax = min(uMax, (size.x - 0.5 - s0.x) / ds.x); else if (ds.x < -1e-6) uMax = min(uMax, (0.5 - s0.x) / ds.x);
    if (ds.y > 1e-6) uMax = min(uMax, (size.y - 0.5 - s0.y) / ds.y); else if (ds.y < -1e-6) uMax = min(uMax, (0.5 - s0.y) / ds.y);
    uMax = saturate(uMax);
    const float screenLength = sqrt(dot(ds, ds));
    if (screenLength * uMax < 1.5)
        return ScreenFallback; // the ray stays in its own pixel

    const uint steps = clamp(min(g_Constants.ssSteps, (uint)ceil(screenLength * uMax)), 1u, 128u);
    float safeU = 0.0;
    for (uint i = 0; i < steps; i++)
    {
        float f = (i + jitter) / steps;
        float u = uMax * f * f;
        if (screenLength * u < 1.0)
            continue; // its own pixel
        float t = ScreenT(u, length, w0, w1);
        float sceneDepth = Input[uint2(s0 + ds * u)].w;
        if (sceneDepth <= 0.0)
            break; // sky or masked: unknown
        if (w0 + cd.w * t <= sceneDepth)
        {
            safeU = u; // in front
            continue;
        }

        // Behind: the crossing between the last point in front and here
        float lo = safeU, hi = u;
        [unroll]
        for (uint k = 0; k < 5; k++)
        {
            float mid = 0.5 * (lo + hi);
            float midDepth = Input[uint2(s0 + ds * mid)].w;
            if (midDepth > 0.0 && w0 + cd.w * ScreenT(mid, length, w0, w1) <= midDepth)
                lo = mid;
            else
                hi = mid;
        }
        safeU = lo;
        uint2 pixel = uint2(s0 + ds * hi);
        float4 surface = Input[pixel];
        float behind = w0 + cd.w * ScreenT(hi, length, w0, w1) - surface.w;
        float d = dot(surface.xyz - origin, direction);
        float3 hitNormal = Guide[pixel].xyz;
        // A hit: within the thickness, ahead along the ray, facing it, above the origin's own surface (not the origin's
        // plane seen at a grazing angle)
        if (surface.w > 0.0 && behind <= max(0.03, surface.w * g_Constants.ssThickness) && d > 0.0 &&
            dot(hitNormal, direction) < 0.0 && dot(surface.xyz - origin, originNormal) > 0.005 + 0.01 * d)
        {
            hitPixel = pixel;
            hitT = d;
            return ScreenHit;
        }
        break;
    }

    // From the last point in front, less a margin
    float safeT = safeU > 0.0 ? ScreenT(safeU, length, w0, w1) : 0.0;
    tStart = max(0.0, safeT * 0.95 - 0.05);
    return ScreenFallback;
}

// A screen hit's surface: the G-buffer's, the emission from a short ray at the hit (SsEmission; the G-buffer has none)
Surface ScreenSurface(uint2 pixel, float3 origin, float3 direction, float t, float coneAngle)
{
    float4 guide = Guide[pixel];
    Surface s;
    s.hasData = false;
    s.uv = 0.0;
    s.uv1 = 0.0;
    s.normal = normalize(guide.xyz);
    s.smoothness = saturate(guide.w - 1.0);
    s.albedo = ScreenAlbedo[pixel].rgb;
    s.alpha = 1.0;
    s.specular = ScreenSpecular[pixel].rgb;
    s.emissive = 0.0;
    if (g_Constants.ssFlags & SsEmission)
    {
        float margin = max(0.05, t * (g_Constants.ssThickness + 0.01));
        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = direction;
        ray.TMin = max(0.0, t - margin);
        ray.TMax = t + margin;
        RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
        query.TraceRayInline(Scene, RAY_FLAG_NONE, s_rayMask, ray);
        PROCEED_WITH_ALPHA_TEST_SOLID_GLASS(query)
        if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float hitT = query.CommittedRayT();
            Surface hit = GetSurface(query.CommittedInstanceIndex(), query.CommittedInstanceContributionToHitGroupIndex(), query.CommittedGeometryIndex(),
                                     query.CommittedPrimitiveIndex(), query.CommittedTriangleBarycentrics(),
                                     (float3x3)query.CommittedWorldToObject3x4(), direction,
                                     query.CommittedObjectRayOrigin() + query.CommittedObjectRayDirection() * hitT,
                                     hitT * coneAngle);
            s.emissive = hit.emissive;
        }
    }
    return s;
}
#endif

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupID, uint groupIndex : SV_GroupIndex)
{
    s_rayMask = g_Constants.rayMask != 0 ? g_Constants.rayMask : 0xFF;
    s_eonDiffuse = (g_Constants.flags & FlagEon) != 0;

    // The pixel: the dispatch's (CheckerPixel), or with the screen trace on, the trace pass's queued ray (and where it starts)
    uint2 pixel = CheckerPixel(id.xy);
#ifdef PASS_TRACE
    const bool queued = (g_Constants.ssFlags & SsEnabled) != 0;
    float tStart = 0.0;
    if (queued)
    {
        uint index = (group.y * QueueGroupsX + group.x) * 64 + groupIndex;
        if (index >= Counter[0])
            return;
        uint2 entry = Queue[index];
        pixel = uint2(entry.x & 0xFFFF, entry.x >> 16);
        tStart = asfloat(entry.y);
    }
    else
#endif
    if (pixel.x >= g_Constants.width || pixel.y >= g_Constants.height)
        return;

    uint2 source = TraceSource(pixel);
    float4 input = Input[source];
    float4 guide = Guide[source];
    if (input.w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Write(pixel, 0.0, 0.0, float3(0.0, 0.0, 1.0), false);
#if defined(PASS_SCREEN) || defined(PASS_TRACE)
        HitA[Cell(pixel)] = float4(0.0, 0.0, 1.0, HitNone);
#endif
        return;
    }
    float3 normal = normalize(guide.xyz);
    s_viewZ = input.w;

#if DEBUG
    const uint mode = g_Constants.mode;
    if (mode == ModeNormal)
    {
        Write(pixel, normal * 0.5 + 0.5, g_Constants.maxDistance, normal, true);
        return;
    }
    if (mode == ModeSmoothness || mode == ModeRoughness)
    {
        float smoothness = Smoothness(input.xyz, guide);
        Write(pixel, (mode == ModeRoughness ? 1.0 - smoothness : smoothness).xxx, g_Constants.maxDistance, normal, true);
        return;
    }
#endif

    float2 u = PixelNoise(pixel);
    float3 direction, origin;
    float coneAngle;
#ifdef PASS_TRACE
    if (queued)
    {
        // The screen pass's ray and pixel state (HitA, HitB w)
        direction = HitA[Cell(pixel)].xyz;
        float info = UnpackHalves(HitB[Cell(pixel)].w).y;
        s_water = info >= 1.5;
        s_roughness = info - (s_water ? 2.0 : 0.0);
        origin = input.xyz;
#ifdef SPECULAR
        coneAngle = clamp(max(s_roughness * s_roughness, 0.002), 0.002, 0.035);
#else
        coneAngle = 0.035;
#endif
    }
    else
#endif
    {
#if defined(SPECULAR)
        // GGX lobe (Sampling.hlsli): Unity's roughness from the smoothness, around the view's reflection
        float perceptualRoughness = 1.0 - Smoothness(input.xyz, guide);
        s_roughness = perceptualRoughness;
        float alpha = max(perceptualRoughness * perceptualRoughness, 0.002);
        direction = SampleGGXReflection(normalize(g_Constants.cameraPos - input.xyz), normal, alpha, u);
        coneAngle = clamp(alpha, 0.002, 0.035);
        origin = input.xyz;
#elif defined(MIRROR)
        // The exact mirror direction (the normal faces the camera), from just off the glass (it isn't in the scene)
        s_roughness = 0.0;
        float3 toGlass = input.xyz - g_Constants.cameraPos;
        direction = reflect(normalize(toGlass), normal);
        coneAngle = 0.002;
        origin = input.xyz + normal * max(length(toGlass) * 1e-4, 0.001);
#else
        direction = SampleCosine(normal, u);
        coneAngle = 0.035; // the texture level of a wide ray: diffuse bounces don't need detail (about a 2 degree cone)
        origin = input.xyz;
#endif
    }

    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = 0.0;
    ray.TMax = g_Constants.maxDistance;

#ifdef PASS_SCREEN
    // The screen trace: its hit is lit as a ray traced one; otherwise the ray goes to the trace pass's queue, starting
    // where the screen trace gave up (the ocean isn't in the depth buffer: tested along the whole ray either way)
    {
        uint2 hitPixel;
        float screenT, rayStart;
        float oceanBefore;
        uint screen = ScreenTrace(origin, direction, normal, frac(u.x * 7.31 + u.y), hitPixel, screenT, rayStart);
        if (screen == ScreenHit && !OceanHit(g_Constants.ocean, origin, direction, screenT, oceanBefore))
        {
            StoreHit(pixel, direction, screenT, ScreenSurface(hitPixel, origin, direction, screenT, coneAngle), HitSourceScreen);
            return;
        }
        if (screen == ScreenHit)
            rayStart = 0.0;

        // The ray and the pixel's state for the trace pass, then the queue (one atomic per wave)
        HitA[Cell(pixel)] = float4(direction, HitMiss);
        HitB[Cell(pixel)] = uint4(0, 0, 0, PackHalves(0.0, s_roughness + (s_water ? 2.0 : 0.0)));
        uint count = WaveActiveCountBits(true);
        uint base = 0;
        if (WaveIsFirstLane())
            InterlockedAdd(Counter[0], count, base);
        base = WaveReadLaneFirst(base);
        Queue[base + WavePrefixCountBits(true)] = uint2(pixel.x | (pixel.y << 16), asuint(rayStart));
        return;
    }
#endif
#ifdef PASS_TRACE
    ray.TMin = tStart;
    const uint hitSource = queued ? HitSourceFallback : HitSourceRay;
#endif

    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(Scene, RAY_FLAG_NONE, s_rayMask, ray);
    PROCEED_WITH_ALPHA_TEST_SOLID_GLASS(query)
    // Terrain one sided (AlphaTest.hlsli): past its back faces, a few at most (overlapping quads)
    for (uint pass = 0; pass < 3 && COMMITTED_TERRAIN_BACK_FACE(query); pass++)
    {
        ray.TMin = query.CommittedRayT() + 0.001;
        query.TraceRayInline(Scene, RAY_FLAG_NONE, s_rayMask, ray);
        PROCEED_WITH_ALPHA_TEST_SOLID_GLASS(query)
    }

    const bool sceneHit = query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    float oceanT;
    const bool oceanHit = OceanHit(g_Constants.ocean, ray.Origin, direction, sceneHit ? query.CommittedRayT() : g_Constants.maxDistance, oceanT);
    float hitDist = oceanHit ? oceanT : sceneHit ? query.CommittedRayT() : g_Constants.maxDistance;

#ifdef PASS_TRACE
    if (!sceneHit && !oceanHit)
    {
        // No surface: B keeps the pixel's state for the shade pass
        HitA[Cell(pixel)] = float4(direction, HitMiss);
        HitB[Cell(pixel)] = uint4(0, 0, 0, PackHalves(0.0, s_roughness + (s_water ? 2.0 : 0.0)));
        HitC[Cell(pixel)] = uint4(0, 0, 0, hitSource);
        return;
    }
#endif

    float3 radiance;
    if (!sceneHit && !oceanHit)
    {
#if DEBUG
        radiance = mode == ModeHits ? float3(0.0, 0.0, 1.0) : (mode == ModeResult || mode == ModeEnvironment) ? MissRadiance(direction) : 0.0;
#else
        radiance = MissRadiance(direction);
#endif
    }
#if DEBUG
    else if (mode == ModeHits || mode == ModeEnvironment)
    {
        radiance = mode == ModeHits ? float3(0.0, saturate(1.0 - log10(max(hitDist, 1.0)) / 3.0), 0.0) : 0.0;
    }
#endif
    else
    {
        float t = hitDist;
        Surface surface;
        if (oceanHit)
            surface = OceanSurface(g_Constants.ocean, g_Constants.oceanColor.rgb, ray.Origin + direction * t);
        else
            surface = GetSurface(query.CommittedInstanceIndex(), query.CommittedInstanceContributionToHitGroupIndex(), query.CommittedGeometryIndex(),
                                 query.CommittedPrimitiveIndex(), query.CommittedTriangleBarycentrics(),
                                 (float3x3)query.CommittedWorldToObject3x4(), direction,
                                 query.CommittedObjectRayOrigin() + query.CommittedObjectRayDirection() * t,
                                 t * coneAngle);
#ifdef PASS_TRACE
        StoreHit(pixel, direction, t, surface, hitSource);
        return;
#else
        radiance = ShadeHit(surface, ray.Origin, direction, t, u);
#endif
    }

    Write(pixel, radiance, hitDist, direction, true);
}
#endif
