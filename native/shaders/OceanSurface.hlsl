// The ocean surface of a Scatterer that doesn't give its own (0.0878, the last public one: no ocean G-buffer, which came
// with its support of Deferred's SSR), made as the newer ones': the device depth (0, far, without water) and the waves'
// world normal and slope variance (GlassInputs.shader reads them). D3D11 (cs_5_0, fxc), on Unity's device: OceanSurface.cpp.
//
// Scatterer draws a grid projected on the sea level sphere, moved by its waves' FFT maps: a point u of the plane tangent
// under the camera (meters) goes up by the heights and sideways by the displacements D(u) (maps 3 and 4), and is shaded
// with the slopes at u (maps 1 and 2). Its depth is known (its copy of the depth, the ocean drawn in it): the position of
// each pixel, then the u that was moved there, by iterating u = position - D(u).

Texture2D<float> OceanDepth : register(t0); // the scene's device depth with the ocean drawn in it
Texture2D<float> SceneDepth : register(t1); // without it, copied the same way: equal where there's no water
Texture2D<float4> Map1 : register(t2);      // slopes of the 4 grids, two per map
Texture2D<float4> Map2 : register(t3);
Texture2D<float4> Map3 : register(t4);      // sideways displacements
Texture2D<float4> Map4 : register(t5);
Texture3D<float> Variance : register(t6);   // the slope variance below the pixel's size
RWTexture2D<float> OutDepth : register(u0);
RWTexture2D<float4> OutNormal : register(u1); // xy normal * 0.5 + 0.5, z slope variance, w 1 when z > 0
SamplerState Waves : register(s0);  // repeat, as the maps' own (trilinear, anisotropic)
SamplerState Clamped : register(s1);

// OceanSurface.h's Frame
cbuffer Constants : register(b0)
{
    float4 Projection;  // m00, m11, m02, m12 (the camera's, OpenGL convention)
    float4 Camera;      // near, far, height above the sea level, the sea level's radius
    float4 ToOceanX;    // rows of camera to ocean space (x, y in the tangent plane, z up), w: the plane's offset (x, y)
    float4 ToOceanY;
    float4 ToOceanZ;    // w: the grid's cell in pixels
    float4 ToWorldX;    // rows of ocean space to world
    float4 ToWorldY;
    float4 ToWorldZ;
    float4 GridSizes;   // the 4 grids, meters
    float4 Choppyness;  // their displacements' strength
    float4 Sizes;       // the maps' texels, the variance's scale
    uint4 Size;         // the textures' width, height
};

static const int Iterations = 6;

float3 ViewRay(float2 pixel)
{
    // Unity's render textures on D3D11: the first row is the bottom of the image
    float2 ndc = pixel / float2(Size.xy) * 2.0 - 1.0;
    float3 ray = float3((ndc + Projection.zw) / Projection.xy, -1.0); // to the depth 1
    return float3(dot(ToOceanX.xyz, ray), dot(ToOceanY.xyz, ray), dot(ToOceanZ.xyz, ray));
}

float4 Lods(float2 dx, float2 dy)
{
    float texel = Sizes.x * ToOceanZ.w;
    float size = max(max(dot(dx, dx), dot(dy, dy)), 1e-20) * texel * texel;
    return 0.5 * log2(size / (GridSizes * GridSizes));
}

float2 Displacement(float2 u, float4 lods)
{
    return Choppyness.x * Map3.SampleLevel(Waves, u / GridSizes.x, lods.x).xy
         + Choppyness.y * Map3.SampleLevel(Waves, u / GridSizes.y, lods.y).zw
         + Choppyness.z * Map4.SampleLevel(Waves, u / GridSizes.z, lods.z).xy
         + Choppyness.w * Map4.SampleLevel(Waves, u / GridSizes.w, lods.w).zw;
}

float2 Slopes(float2 u, float2 dx, float2 dy)
{
    return Map1.SampleGrad(Waves, u / GridSizes.x, dx / GridSizes.x, dy / GridSizes.x).xy
         + Map1.SampleGrad(Waves, u / GridSizes.y, dx / GridSizes.y, dy / GridSizes.y).zw
         + Map2.SampleGrad(Waves, u / GridSizes.z, dx / GridSizes.z, dy / GridSizes.z).xy
         + Map2.SampleGrad(Waves, u / GridSizes.w, dx / GridSizes.w, dy / GridSizes.w).zw;
}

// The slopes' variance the pixel doesn't resolve (Bruneton, Neyret, Holzschuch 2010), from its footprint in the plane
float SlopeVariance(float2 dx, float2 dy)
{
    float a = dot(dx, dx);
    float b = dot(dx, dy);
    float c = dot(dy, dy);
    float3 at = float3(pow(max(a, 1e-20) / 10.0, 0.25), 0.5 + 0.5 * b / sqrt(max(a * c, 1e-20)), pow(max(c, 1e-20) / 10.0, 0.25));
    return max(Variance.SampleLevel(Clamped, at, 0.0) * Sizes.y, 2e-5);
}

[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (any(id >= Size.xy))
        return;

    float depth = OceanDepth[id];
    if (depth <= SceneDepth[id]) // reversed: the water is in front of the scene
    {
        OutDepth[id] = 0.0;
        OutNormal[id] = 0.0;
        return;
    }

    float eyeDepth = Camera.x * Camera.y / (Camera.x + depth * (Camera.y - Camera.x));
    float2 pixel = id + 0.5;
    float3 ray = ViewRay(pixel);
    float3 relative = ray * eyeDepth; // from the camera, ocean axes
    float3 position = float3(relative.xy, relative.z + Camera.z);

    // The pixel's footprint in the plane: its neighbors' rays on the plane tangent to the sphere there
    float3 up = normalize(float3(position.xy, position.z + Camera.w));
    float facing = dot(ray, up);
    facing = facing < 0.0 ? min(facing, -1e-5) : max(facing, 1e-5);
    float distance = facing * eyeDepth;
    float3 rayX = ViewRay(pixel + float2(1.0, 0.0)), rayY = ViewRay(pixel + float2(0.0, 1.0));
    float facingX = dot(rayX, up), facingY = dot(rayY, up);
    // Past the horizon of that plane, the other side's neighbor
    if (facingX * facing <= 0.0 || abs(facingX) < abs(facing) * 0.5) { rayX = 2.0 * ray - rayX; facingX = dot(rayX, up); }
    if (facingY * facing <= 0.0 || abs(facingY) < abs(facing) * 0.5) { rayY = 2.0 * ray - rayY; facingY = dot(rayY, up); }
    float2 dx = rayX.xy * (distance / facingX) - relative.xy;
    float2 dy = rayY.xy * (distance / facingY) - relative.xy;

    float4 lods = Lods(dx, dy);
    float2 offset = float2(ToOceanX.w, ToOceanY.w);
    float2 moved = position.xy + offset;
    float2 u = moved;
    for (int i = 0; i < Iterations; i++)
    {
        // Scatterer fades the waves out within 4 m of the camera, at their place in the plane
        float3 still = float3(u - offset, Camera.z);
        u = moved - saturate(length(still) * 0.25) * Displacement(u, lods);
    }

    float2 slopes = Slopes(u, dx, dy) - position.xy / (Camera.w + position.z); // the sphere's curvature
    float3 normal = normalize(float3(-slopes, 1.0));
    float3 world = normalize(float3(dot(ToWorldX.xyz, normal), dot(ToWorldY.xyz, normal), dot(ToWorldZ.xyz, normal)));

    OutDepth[id] = depth;
    OutNormal[id] = float4(world.xy * 0.5 + 0.5, saturate(SlopeVariance(dx, dy)), world.z > 0.0 ? 1.0 : 0.0);
}
