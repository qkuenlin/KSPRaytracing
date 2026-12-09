// EON diffuse (Portsmouth, Kutz and Hill 2024, "EON: A practical energy-preserving rough diffuse BRDF"): Fujii's
// Oren-Nayar plus its multiple scattering, energy preserving (a white rough surface reflects all the light, as Lambert).
// Keep in sync with native/shaders/Lights.hlsli EonDiffuse.
// In Unity's convention: the BRDF times pi, Lambert's is the albedo itself (the light's color per unit of light).

#ifndef KSPRT_EON_DIFFUSE_INCLUDED
#define KSPRT_EON_DIFFUSE_INCLUDED

// _RTEonDiffuse (DeferredLighting.EonDiffuse): 1 EON, 0 Lambert
float _RTEonDiffuse;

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

static const float EonConstant1 = 0.5 - 2.0 / (3.0 * UNITY_PI);           // FON's A
static const float EonConstant2 = 2.0 / 3.0 - 28.0 / (15.0 * UNITY_PI);   // its average albedo

// Fujii Oren-Nayar's directional albedo (the paper's fit)
float EonFonAlbedo(float mu, float r)
{
    float c = 1.0 - mu;
    float gOverPi = c * (0.0571085289 + c * (0.491881867 + c * (-0.332181442 + c * 0.0714429953)));
    return (1.0 + r * gOverPi) / (1.0 + EonConstant1 * r);
}

// albedo: the diffuse color; smoothness: 1 - perceptual roughness; nDotL, nDotV: clamped cosines
float3 EonDiffuse(float3 albedo, float smoothness, float3 normal, float3 view, float3 toLight, float nDotL, float nDotV)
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

// The diffuse term of the BRDFs below: EON or Lambert (the albedo)
float3 DiffuseTerm(float3 albedo, float smoothness, float3 normal, float3 view, float3 toLight, float nDotL, float nDotV)
{
    return _RTEonDiffuse > 0.5 ? EonDiffuse(albedo, smoothness, normal, view, toLight, nDotL, nDotV) : albedo;
}

#endif
