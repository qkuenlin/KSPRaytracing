// DLSS Ray Reconstruction's inputs (RayReconstruction.cpp), at the render resolution, right before the upscale:
//   OutColor             the noisy image in linear (the 3D cameras' final image is display referred, in KSP's gamma space;
//                        the noise has to be averaged in linear)
//   OutDiffuseAlbedo     the G-buffer's albedo, linear
//   OutSpecularAlbedo    the G-buffer's specular through the environment BRDF (NVIDIA's guide, 4.2.1), linear
//   OutNormalRoughness   world normal, w = linear roughness (Unity's perceptual roughness)
//   OutDepth             linear view depth: the cameras' projections differ (the IVA's near plane), the depth textures' too
//   OutHitDistance       the reflection rays' hit distance (IndirectRays.hlsl, FlagHitDistance), 0 where there is none
// The IVA camera's surfaces are over the main camera's, as in the image. Both views' normals are in the world's space.
// Pixels nothing was traced for (the sky, beyond the RT world's range, the ocean's surface over the G-buffer's sea floor)
// have no noise: NVIDIA's guide's values for the sky (3.4), but the image itself as the albedo. With a constant one the
// stars are taken for noise and blurred away, more or less with the history (a still camera, after a reset); as the
// surface's own color they are kept. A cloud over them has noise, though (its raymarching's), which would be kept as well:
// there the albedo is the image without its fine grain, a spark standing out of it still its own.
//   OutBeforeLayers      the noisy image without the transparent objects over it (clouds, plumes, particles: they have no
//                        depth, motion or material of their own): the image where there are none
// The water (Scatterer's ocean) is given its waves' normals, and the image in two: its own color, under its atmosphere, as
// the diffuse albedo, and the light it reflects as the specular one. That light is exact, without noise, and has all of the
// waves' detail: with only the reflectance as the specular albedo, or an albedo smoothed as under a cloud (its atmosphere is
// over all of the water), the waves are taken for noise and blurred.
// The transparent objects are told from the main camera's HDR image before and after them; the one before them is given as it is.
// With ViewRaw the color is that image too, before the image effects (exposure, tones, bloom: made after, from the output).
// Without, it has gone through them: the two differ by what they do.

Texture2D<float4> Color : register(t0);
Texture2D<float> Depth : register(t1);           // Unity's, reversed (1 near), the ocean's surface included

// The views: 0 the main camera, 1 the IVA camera
Texture2D<float4> Inputs[2] : register(t2);      // ray origins, w = linear view depth (0 where nothing is traced)
Texture2D<float4> Guides[2] : register(t4);      // world normal, w = 1 + smoothness
Texture2D<float4> Albedos[2] : register(t6);     // GBuffer0
Texture2D<float4> Speculars[2] : register(t8);   // GBuffer1
Texture2D<float4> BeforeLayers : register(t10);  // with ViewLayers
Texture2D<float4> AfterLayers : register(t11);
Texture2D<float4> WaterNormals : register(t12);  // with ViewWater: world normal, w > 1.5 where there's water
Texture2D<float4> WaterReflections : register(t13); // with ViewWaterReflections: what they added to BeforeLayers' image

RWTexture2D<float4> OutColor : register(u0);
RWTexture2D<float4> OutDiffuseAlbedo : register(u1);
RWTexture2D<float4> OutSpecularAlbedo : register(u2);
RWTexture2D<float4> OutNormalRoughness : register(u3);
RWTexture2D<float> OutDepth : register(u4);
RWTexture2D<float> OutHitDistance : register(u5);
RWTexture2D<float4> Rays[2] : register(u6);      // the reflection rays: direction, w = hit distance (read only)
RWTexture2D<float4> OutBeforeLayers : register(u8);

struct Constants
{
    float3 cameraPos0;
    uint flags0;        // View*
    float3 cameraPos1;
    uint flags1;
    uint width;
    uint height;
    float cameraNear;   // the main camera's
    float cameraFar;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const uint ViewValid = 1;
static const uint ViewRays = 2; // its reflections were traced
static const uint ViewLayers = 4; // the main camera's: BeforeLayers and AfterLayers are there
static const uint ViewRaw = 8; // the main camera's: Color is before its image effects, HDR
static const uint ViewWater = 16; // the main camera's: WaterNormals is there
static const uint ViewWaterReflections = 32; // and WaterReflections
static const float WaterRoughness = 0.05;

// NVIDIA's guide, 4.2.1 (Ray Tracing Gems, chapter 32)
float3 EnvBRDFApprox2(float3 specular, float alpha, float nDotV)
{
    nDotV = abs(nDotV);
    float4 X = float4(1.0, nDotV, nDotV * nDotV, nDotV * nDotV * nDotV);
    float4 Y = float4(1.0, alpha, alpha * alpha, alpha * alpha * alpha);
    const float2x2 M1 = float2x2(0.99044, -1.28514, 1.29678, -0.755907);
    const float3x3 M2 = float3x3(1.0, 2.92338, 59.4188, 20.3225, -27.0302, 222.592, 121.563, 626.13, 316.627);
    const float2x2 M3 = float2x2(0.0365463, 3.32707, 9.0632, -9.04756);
    const float3x3 M4 = float3x3(1.0, 3.59685, -1.36772, 9.04401, -16.3174, 9.22949, 5.56589, 19.7886, -20.2123);
    float bias = dot(mul(M1, X.xy), Y.xy) * rcp(dot(mul(M2, X.xyw), Y.xyw));
    float scale = dot(mul(M3, X.xy), Y.xy) * rcp(dot(mul(M4, X.xzw), Y.xyw));
    bias *= saturate(specular.g * 50.0); // no reflectance at all
    return mad(specular, max(0.0, scale), max(0.0, bias));
}

float3 ToLinear(float3 color) { return pow(saturate(color), 2.2); }
// The image's, beyond white when it is raw (within the textures' range)
float3 ColorToLinear(float3 color)
{
    if (!all(isfinite(color))) return 0.0;
    return pow(clamp(color, 0.0, (g_Constants.flags0 & ViewRaw) != 0 ? 64.0 : 1.0), 2.2);
}

// The image without its fine grain: the mean, in linear, of the pixels around close to this one
float3 WithoutGrain(int2 pixel)
{
    const int Radius = 2;
    const float Closeness = 60.0; // 1 / (2 sigma^2), of colors in gamma space
    const float3 center = saturate(Color[pixel].rgb);
    const int2 last = int2(g_Constants.width, g_Constants.height) - 1;
    float3 sum = 0.0;
    float weights = 0.0;
    for (int y = -Radius; y <= Radius; y++)
        for (int x = -Radius; x <= Radius; x++)
        {
            const float3 color = saturate(Color[clamp(pixel + int2(x, y), 0, last)].rgb);
            const float3 difference = color - center;
            const float weight = exp(-dot(difference, difference) * Closeness);
            sum += pow(color, 2.2) * weight;
            weights += weight;
        }
    return sum / weights;
}

// The image, in gamma space, as the pixels around explain it from the one without transparent objects (a line fitted
// through them, a guided filter): the detail under a haze is kept, what the layers add of their own (a cloud's noise) is
// averaged. slope: what is left of the image under them
float3 FromBefore(int2 pixel, out float3 slope)
{
    const int Radius = 2;
    const int2 last = int2(g_Constants.width, g_Constants.height) - 1;
    float3 meanX = 0.0, meanY = 0.0, meanXX = 0.0, meanXY = 0.0;
    for (int y = -Radius; y <= Radius; y++)
        for (int x = -Radius; x <= Radius; x++)
        {
            const int2 p = clamp(pixel + int2(x, y), 0, last);
            const float3 before = saturate(BeforeLayers[p].rgb), image = saturate(Color[p].rgb);
            meanX += before;
            meanY += image;
            meanXX += before * before;
            meanXY += before * image;
        }
    const float n = 1.0 / ((2 * Radius + 1) * (2 * Radius + 1));
    meanX *= n;
    meanY *= n;
    const float3 variance = max(meanXX * n - meanX * meanX, 0.0);
    slope = clamp((meanXY * n - meanX * meanY + 1e-6) / (variance + 1e-6), 0.0, 4.0); // 1 where it's flat
    return meanY + slope * (saturate(BeforeLayers[pixel].rgb) - meanX);
}

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;
    const uint2 pixel = id.xy;

    const float3 image = Color[pixel].rgb;
    OutColor[pixel] = float4(ColorToLinear(image), 1.0);

    // The view whose surface is in the image here
    const float n = g_Constants.cameraNear, f = g_Constants.cameraFar;
    const float depth = n * f / (n + saturate(Depth[pixel]) * (f - n));
    uint view = 1;
    float4 input = (g_Constants.flags1 & ViewValid) != 0 ? Inputs[1][pixel] : 0.0;
    bool traced = input.w > 0.0;
    if (!traced)
    {
        view = 0;
        input = (g_Constants.flags0 & ViewValid) != 0 ? Inputs[0][pixel] : 0.0;
        // Something drawn well in front of the surface traced: the ocean over its floor
        traced = input.w > 0.0 && depth > input.w * 0.98 - 0.05;
    }

    // Exactly the image where nothing transparent was drawn, and in the cockpit (not in the main camera's)
    bool layered = false;
    float3 before = image;
    if (view == 0 && (g_Constants.flags0 & ViewLayers) != 0)
    {
        const float3 under = max(BeforeLayers[pixel].rgb, 0.0), over = max(AfterLayers[pixel].rgb, 0.0);
        layered = any(under != over) && all(isfinite(under)) && all(isfinite(over));
        if (layered) before = under;
    }
    OutBeforeLayers[pixel] = float4(ColorToLinear(before), 1.0);

    const float4 water = view == 0 && (g_Constants.flags0 & ViewWater) != 0 ? WaterNormals[pixel] : 0.0;
    if (water.w > 1.5)
    {
        float3 slope = 1.0;
        const float3 whole = layered ? FromBefore(pixel, slope) : saturate(image);
        float3 reflected = 0.0; // of whole
        if ((g_Constants.flags0 & ViewWaterReflections) != 0)
        {
            const float3 share = saturate(WaterReflections[pixel].rgb / max(before, 1e-4)); // before: beyond white too
            reflected = slope * saturate(before) * share;
        }
        const float3 diffuse = ToLinear(whole - reflected);
        OutDiffuseAlbedo[pixel] = float4(diffuse, 1.0);
        OutSpecularAlbedo[pixel] = float4(max(ToLinear(whole) - diffuse, 0.0), 1.0);
        OutNormalRoughness[pixel] = float4(normalize(water.xyz), WaterRoughness);
        OutDepth[pixel] = depth;
        OutHitDistance[pixel] = 65504.0;
        return;
    }

    float4 guide = 0.0;
    if (traced)
    {
        guide = view == 1 ? Guides[1][pixel] : Guides[0][pixel];
        const float lengthSq = dot(guide.xyz, guide.xyz);
        traced = guide.w > 0.0 && lengthSq > 1e-8 && isfinite(lengthSq);
    }
    if (!traced)
    {
        OutDiffuseAlbedo[pixel] = float4(layered ? WithoutGrain(pixel) : ToLinear(image), 1.0);
        OutSpecularAlbedo[pixel] = 0.0;
        OutNormalRoughness[pixel] = 0.0;
        OutDepth[pixel] = depth;
        OutHitDistance[pixel] = 65504.0; // FP16's largest
        return;
    }

    const float3 normal = normalize(guide.xyz);
    const float roughness = saturate(2.0 - guide.w);
    const float3 cameraPos = view == 1 ? g_Constants.cameraPos1 : g_Constants.cameraPos0;
    const float3 toCamera = normalize(cameraPos - input.xyz);
    const float3 albedo = view == 1 ? Albedos[1][pixel].rgb : Albedos[0][pixel].rgb;
    const float3 specular = view == 1 ? Speculars[1][pixel].rgb : Speculars[0][pixel].rgb;
    const uint flags = view == 1 ? g_Constants.flags1 : g_Constants.flags0;
    const float hitDistance = (flags & ViewRays) == 0 ? 0.0 : view == 1 ? Rays[1][pixel].w : Rays[0][pixel].w;

    OutDiffuseAlbedo[pixel] = float4(ToLinear(albedo), 1.0);
    OutSpecularAlbedo[pixel] = float4(EnvBRDFApprox2(ToLinear(specular), roughness * roughness, dot(normal, toCamera)), 1.0);
    OutNormalRoughness[pixel] = float4(normal, roughness);
    OutDepth[pixel] = input.w;
    OutHitDistance[pixel] = isfinite(hitDistance) ? max(hitDistance, 0.0) : 0.0;
}
