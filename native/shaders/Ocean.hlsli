// Scatterer's ocean in the ray traced world (not in the TLAS: a planet sized projected grid, NativeScene leaves it out):
// a sphere at sea level around the body's center, hit by the rays before the seabed below it. Flat (no waves), water:
// its upwelling color as the albedo (gamma space, as the surfaces'), a 2% reflectance, nearly a mirror.
// ocean: xyz the body's center (world), w the sea level radius (0: no ocean); oceanColor: rgb.
#ifndef KSPRT_OCEAN_HLSLI
#define KSPRT_OCEAN_HLSLI

#include "Surface.hlsli"

static const float OceanReflectance = 0.02;
static const float OceanSmoothness = 0.95;

// The ray's hit on the sea level sphere before tMax, from above it only (an origin under water: none). Stable for a
// radius of hundreds of km in floats: c = altitude * (distance + radius) instead of |o - c|^2 - r^2, t = c / (-b + sqrt).
bool OceanHit(float4 ocean, float3 origin, float3 direction, float tMax, out float t)
{
    t = tMax;
    if (ocean.w <= 0.0)
        return false;
    float3 fromCenter = origin - ocean.xyz;
    float distance = length(fromCenter);
    float altitude = distance - ocean.w;
    float b = dot(fromCenter, direction);
    if (altitude <= 0.0 || b >= 0.0)
        return false;
    float c = altitude * (distance + ocean.w);
    float discriminant = b * b - c;
    if (discriminant < 0.0)
        return false;
    float hit = c / (-b + sqrt(discriminant));
    if (hit <= 0.0 || hit >= tMax)
        return false;
    t = hit;
    return true;
}

Surface OceanSurface(float4 ocean, float3 oceanColor, float3 position)
{
    Surface s;
    s.hasData = false;
    s.uv = 0.0;
    s.uv1 = 0.0;
    s.normal = normalize(position - ocean.xyz);
    s.albedo = oceanColor;
    s.alpha = 1.0;
    s.specular = OceanReflectance;
    s.smoothness = OceanSmoothness;
    s.emissive = 0.0;
    return s;
}

#endif
