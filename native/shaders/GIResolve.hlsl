// Writes NRD ReLAX's or ReBLUR's denoised GI into the GI output at the render resolution (the format IndirectRays.hlsl writes when
// not denoised): rgb = radiance back in gamma space (as KSP renders), w = 1, 0 on sky.
// Traced below the render resolution (scale > 1): ReLAX's outputs are upsampled first (edge aware, Upsample.hlsli, as
// GIUpsample.hlsl), then resolved per render pixel, so the spherical gaussians meet each pixel's own normal, view and
// roughness rather than its traced pixel's.
// Radiance: as is. Diffuse SH: the denoised spherical gaussian resolved against the pixel's normal (recovers
// the normal map's detail the blur lost). Specular SH (the reflections): resolved against the pixel's normal, view
// direction and roughness (its G-buffer smoothness, 1 on the water: IndirectRays.hlsl leaves a water flag in Low's w),
// with NRD_SG_ResolveSpecular or ResolveSpecularSG below (Constants.specularResolve).
// ReLAX's outputs are read through UAVs: they stay in the UNORDERED_ACCESS state NRD left them in.

// Compiled as DIFFUSE (the RTGI) or SPECULAR (the reflections), CMakeLists.txt's permutations.
#if !defined(DIFFUSE) == !defined(SPECULAR)
#error GIResolve.hlsl: define one of DIFFUSE or SPECULAR
#endif

#include "NRD.hlsli"
#include "Upsample.hlsli"

Texture2D<float4> Input : register(t0); // full resolution ray origins, w = linear view depth (0 on sky)
Texture2D<float4> Guide : register(t1); // full resolution world normals, w = 1 + smoothness (0 on sky)
RWTexture2D<float4> Output : register(u0);    // the GI output, full resolution
RWTexture2D<float4> RelaxOut0 : register(u1); // OUT_DIFF/SPEC_RADIANCE_HITDIST or OUT_DIFF/SPEC_SH0, trace resolution
RWTexture2D<float4> RelaxOut1 : register(u2); // OUT_DIFF/SPEC_SH1
RWTexture2D<float4> Low : register(u3);       // IndirectRays.hlsl's output at the trace resolution (the GI output
                                              // itself at scale 1): w > 0 where traced, SPECULAR: 2 on the water

struct Constants
{
    uint width;       // full resolution
    uint height;
    uint lowWidth;    // trace resolution
    uint lowHeight;
    uint sh;          // 1: ReLAX SH (diffuse or specular, as compiled)
    uint scale;       // render pixels per traced pixel (IndirectRays.hlsl)
    uint reblur;      // 1: ReBLUR's outputs, 0: ReLAX's
    uint specularResolve; // SPECULAR SH: 0 NRD_SG_ResolveSpecular, 1 ResolveSpecularSG's SG warp, 2 its ASG warp
    float3 cameraPos; // world space (specular SH's view direction)
    float specularStrength; // ResolveSpecularSG: 0 the denoised radiance as is, 1 the SG resolve's whole effect
};

ConstantBuffer<Constants> g_Constants : register(b0);

#ifdef SPECULAR
// The denoised reflections as a spherical gaussian light, resolved against the pixel's GGX lobe as an SG warped toward
// the view (MJP, "SG Series Part 4: Specular Lighting From an SG Light Source"):
// - The light: NRD's packed SH holds the luminance c0 and c1, the luminance weighted mean direction of the rays; |c1| /
//   c0 is their mean cosine around it, the sharpness of the SG with that mean cosine (Banerjee et al.'s vMF fit) is the
//   light's lobe.
// - The NDF: GGX as an SG around the normal (sharpness 2 / alpha^2, alpha the perceptual roughness squared), warped to
//   the reflected view direction: as an SG (sharpness / (4 N.V), round), or as an anisotropic SG (asg: sharpness / (8
//   N.V^2) across the plane of incidence, / 8 along it, the ASG paper's convention: the lobe stretched as GGX's is at
//   grazing angles), convolved with the light SG as the article's ConvolveASG_SG.
// - The output stays in the probe's convention (the radiance averaged over the pixel's lobe, DeferredReflections.shader
//   applies Fresnel and Unity's split sum): the article's Fresnel, visibility and cosine factors are left out, and the
//   product of the two SGs is normalized by its value with the lobe aimed straight at the light: c0 where the pixel's lobe
//   points where the light came from, less as it turns away (more so the sharper both are), c0 for a diffuse light.
// The resolved luminance Y back to a color, kept between the denoised value and NRD's floor (c0 / pi): with little
// history (camera motion, disocclusions) |c1| / c0 is near 1 whatever the light, the axis a few rays' direction, and the
// resolve would read a sharp light off to the side. specularStrength scales the effect.
// Faded out on smooth surfaces as on the water: their denoised value is the mirror reflection already, and their narrow
// lobe turns the denoised axis' wobble (pixel to pixel, at the denoiser's scale) into blotches.
float3 Settle(float Y, NRD_SG sg, float roughness)
{
    float c0 = max(sg.c0, 0.0);
    float strength = saturate(g_Constants.specularStrength) * smoothstep(0.01, 0.06, roughness);
    Y = lerp(c0, max(Y, c0 / NRD_PI), strength);
    return _NRD_YCoCgToLinear_Corrected(Y, sg.c0, sg.chroma);
}

float3 ResolveSpecularSG(NRD_SG sg, float3 N, float3 V, float roughness, bool asg)
{
    float c0 = max(sg.c0, 0.0);
    float c1 = length(sg.c1);
    if (c0 <= 1e-4 || c1 <= 1e-4)
        return _NRD_YCoCgToLinear(float3(c0, sg.chroma));
    float3 lightAxis = sg.c1 / c1;
    // At most 0.99 (sharpness ~100, a lobe of ~6 degrees): the denoised axis isn't much more precise than that, a sharper
    // light read its error as a light off to the side
    float meanCos = min(c1 / c0, 0.99);
    float lightSharpness = meanCos * (3.0 - meanCos * meanCos) / (1.0 - meanCos * meanCos);

    float alpha = max(roughness * roughness, 0.01); // finite for mirrors and the water
    float nDotV = max(dot(N, V), 1e-4);
    float3 lobeAxis = reflect(-V, N);
    float ndfSharpness = 2.0 / (alpha * alpha);
    float lobeSharpness = ndfSharpness / (4.0 * nDotV);

    if (asg)
    {
        // The ASG's basis: z the warped axis, x across the plane of incidence (any perpendicular looking straight down,
        // where both sharpnesses are the same)
        float3 x = cross(N, lobeAxis);
        x = dot(x, x) > 1e-4 ? normalize(x) : normalize(abs(lobeAxis.y) < 0.9 ? cross(float3(0, 1, 0), lobeAxis) : cross(float3(1, 0, 0), lobeAxis));
        float3 y = cross(lobeAxis, x);
        float sharpnessX = ndfSharpness / (8.0 * nDotV * nDotV);
        float sharpnessY = ndfSharpness / 8.0;
        // ConvolveASG_SG: nu = the SG's sharpness / 2 (the ASG paper's convention), each sharpness nu l / (nu + l), the
        // amplitude cancels against the aligned case's (the value at the axis)
        float nu = 0.5 * lightSharpness;
        float convolvedX = nu * sharpnessX / max(nu + sharpnessX, 1e-4);
        float convolvedY = nu * sharpnessY / max(nu + sharpnessY, 1e-4);
        float lx = dot(lightAxis, x), ly = dot(lightAxis, y);
        // (Without the ASG's smooth term, its clamped cosine around z: the rays all come from above the surface, and
        // it darkened the reflections too much, even with Settle's floor)
        return Settle(c0 * saturate(exp(-convolvedX * lx * lx - convolvedY * ly * ly)), sg, roughness);
    }

    // Integral of the product of two SGs over the integral with their axes aligned: exp(d - s) (1 - exp(-2d)) / d over
    // (1 - exp(-2s)) / s, d = |l1 a1 + l2 a2|, s = l1 + l2 (the amplitudes cancel)
    // (d - s as 2 l1 l2 (cos - 1) / (d + s): no cancellation when both are sharp, mirrors and the water reach 1e7)
    float s = lightSharpness + lobeSharpness;
    float d = length(lightSharpness * lightAxis + lobeSharpness * lobeAxis);
    float dMinusS = 2.0 * lightSharpness * lobeSharpness * (dot(lightAxis, lobeAxis) - 1.0) / max(d + s, 1e-6);
    float product = exp(dMinusS) * (d < 1e-3 ? 2.0 - 2.0 * d : (1.0 - exp(-2.0 * d)) / d);
    float aligned = s < 1e-3 ? 2.0 - 2.0 * s : (1.0 - exp(-2.0 * s)) / s;
    return Settle(c0 * saturate(product / aligned), sg, roughness);
}
#endif

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    float4 guide = Guide[id.xy];
    if (input.w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Output[id.xy] = 0.0;
        return;
    }
    float3 normal = normalize(guide.xyz);

    // ReLAX's outputs at this pixel: its own at full resolution (Low is the output itself: only this pixel is read),
    // the edge aware blend of its nearest traced pixels below. The packed values are linear in the radiance and SH.
    UpsampleTaps taps;
    if (g_Constants.scale <= 1)
    {
        taps.texel[0] = int2(id.xy);
        taps.weight[0] = 1.0;
        taps.found = Low[id.xy].w > 0.0;
        [unroll]
        for (uint i = 1; i < 4; i++) { taps.texel[i] = int2(id.xy); taps.weight[i] = 0.0; }
    }
    else
    {
        taps = UpsampleWeights(id.xy, input.w, normal, g_Constants.scale,
                               uint2(g_Constants.lowWidth, g_Constants.lowHeight), uint2(g_Constants.width, g_Constants.height),
                               Input, Guide, Low);
    }
    if (!taps.found)
    {
        Output[id.xy] = 0.0;
        return;
    }

    float4 out0 = 0.0, out1 = 0.0;
    float water = 0.0;
    [unroll]
    for (uint k = 0; k < 4; k++)
    {
        if (taps.weight[k] <= 0.0) continue;
        out0 += RelaxOut0[taps.texel[k]] * taps.weight[k];
        if (g_Constants.sh != 0) out1 += RelaxOut1[taps.texel[k]] * taps.weight[k];
        water += (Low[taps.texel[k]].w > 1.5 ? 1.0 : 0.0) * taps.weight[k];
    }

    float3 radiance;
    if (g_Constants.sh != 0)
    {
        NRD_SG sg;
        if (g_Constants.reblur != 0) sg = REBLUR_BackEnd_UnpackSh(out0, out1.xyz);
        else sg = RELAX_BackEnd_UnpackSh(out0, out1.xyz);
#ifdef SPECULAR
        float3 view = normalize(g_Constants.cameraPos - input.xyz);
        float smoothness = water > 0.5 ? 1.0 : saturate(guide.w - 1.0);
        float roughness = 1.0 - smoothness; // NRD's linear roughness: Unity's perceptual roughness
        // The water is a mirror: its rays are the exact reflection, the SG resolve has nothing to add (and with a lobe
        // that sharp, any noise in the light's axis would read as a light off to the side)
        radiance = g_Constants.specularResolve != 0 && water <= 0.5 ? ResolveSpecularSG(sg, normal, view, roughness, g_Constants.specularResolve == 2)
                                                    : NRD_SG_ResolveSpecular(sg, normal, view, roughness);
#else
        radiance = NRD_SG_ResolveDiffuse(sg, normal, normal, 1.0);
#endif
    }
    else
    {
        radiance = g_Constants.reblur != 0 ? REBLUR_BackEnd_UnpackRadianceAndNormHitDist(out0).rgb : RELAX_BackEnd_UnpackRadiance(out0).rgb;
    }

    radiance = all(isfinite(radiance)) ? max(radiance, 0.0) : 0.0;
    Output[id.xy] = float4(pow(radiance, 1.0 / 2.2), 1.0);
}
