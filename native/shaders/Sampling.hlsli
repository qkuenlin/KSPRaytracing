// Ray direction sampling for the indirect rays (IndirectRays.hlsl): the cosine lobe (RTGI's diffuse bounce) and the GGX
// lobe (RT reflections), from two uniform random numbers u in [0, 1)^2. World space directions around a unit normal.

#ifndef SAMPLING_HLSLI
#define SAMPLING_HLSLI

static const float SamplingPi = 3.14159265;

// The R2 sequence's step (Roberts 2018): shifting a pixel's random numbers by it gives its next well spread sample
static const float2 R2Step = float2(0.7548776662, 0.5698402910);

// Orthonormal basis around n (Duff et al. 2017)
void Basis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// Cosine distributed direction around the normal (pdf = cos / pi): Malley's method, a uniform disk projected up
float3 SampleCosine(float3 normal, float2 u)
{
    float3 tangent, bitangent;
    Basis(normal, tangent, bitangent);
    float r = sqrt(u.x), phi = 2.0 * SamplingPi * u.y;
    return normalize(r * cos(phi) * tangent + r * sin(phi) * bitangent + sqrt(saturate(1.0 - u.x)) * normal);
}

// GGX visible normal, tangent space (z = normal), view direction v, alpha = roughness^2 (isotropic): Heitz's VNDF sampled
// with Dupuy and Benyoub's spherical caps, bounded as Eto and Tokuyoshi's "Bounded VNDF Sampling for Smith-GGX
// Reflections" (2023): the cap leaves out visible normals that can only reflect the view below the surface. The valid
// reflections keep the same distribution, far fewer are wasted (none head on).
float3 SampleGGXVisibleNormalBounded(float3 v, float alpha, float2 u)
{
    float3 vh = normalize(float3(alpha * v.x, alpha * v.y, v.z));
    float phi = 2.0 * SamplingPi * u.x;
    float a = saturate(alpha);
    float s = 1.0 + length(v.xy);
    float a2 = a * a, s2 = s * s;
    float k = (1.0 - a2) * s2 / (s2 + a2 * v.z * v.z);
    float b = v.z > 0.0 ? k * vh.z : vh.z;
    float z = (1.0 - u.y) * (1.0 + b) - b;
    float sinTheta = sqrt(saturate(1.0 - z * z));
    float3 nh = float3(sinTheta * cos(phi), sinTheta * sin(phi), z) + vh;
    return normalize(float3(alpha * nh.x, alpha * nh.y, max(nh.z, 1e-6)));
}

// Reflection direction from the GGX lobe of a surface seen from view (unit, towards the viewer), alpha = roughness^2.
// The directions follow the visible normals' distribution restricted to the ones above the surface: the lobe averaged
// radiance, the reflection probe's convention (Unity applies the environment BRDF afterwards). A sample still below
// the surface (grazing views) has no weight: another one is drawn along R2, so the valid ones keep the lobe's spread
// (falling back to the mirror direction made grazing surfaces look like mirrors).
float3 SampleGGXReflection(float3 view, float3 normal, float alpha, float2 u)
{
    // Shading normals facing away from the viewer (normal maps, interpolated normals): the view just above the surface
    float vn = dot(view, normal);
    if (vn <= 1e-4) view = normalize(view - normal * (vn - 1e-4));

    float3 tangent, bitangent;
    Basis(normal, tangent, bitangent);
    float3 v = float3(dot(view, tangent), dot(view, bitangent), dot(view, normal));

    float3 direction = normal;
    [loop]
    for (uint attempt = 0; attempt < 8; attempt++)
    {
        float3 h = SampleGGXVisibleNormalBounded(v, alpha, u);
        h = h.x * tangent + h.y * bitangent + h.z * normal;
        direction = reflect(-view, h);
        if (dot(direction, normal) > 1e-4) break;
        u = frac(u + R2Step);
    }

    // Still below after them all (extremely grazing): mirrored back above the surface
    float below = dot(direction, normal);
    if (below <= 1e-4) direction -= normal * (2.0 * below - 1e-3);
    return normalize(direction);
}

#endif
