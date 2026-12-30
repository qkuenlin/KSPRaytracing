// Scatterer's ocean under the ray traced shadows (OceanSurface.cpp, on Unity's D3D11 device; docs: ScattererOceanSurface.cs).
// Its shader reads the sun's shadow map itself: the ocean is drawn lit everywhere (Image), and once more in shadow
// everywhere (Shadowed); each pixel takes from the two what the rays from the water (ShadowRays.hlsl) let through.

Texture2D<float4> Image : register(t0);     // the camera's, its ocean fully lit
Texture2D<float4> Shadowed : register(t1);  // the ocean fully in shadow
Texture2D<float> Mask : register(t2);       // 1 lit, 0 shadowed: a few rays per pixel, blue noise
Texture2D<float4> Positions : register(t3); // the water's (GlassInputs.shader), w = linear view depth, 0 where there's none

RWTexture2D<float4> Result : register(u0);

cbuffer Constants : register(b0)
{
    float4 Range;      // x, y: the shadows' fade out, linear view depths (y 0: none)
    float4 Unused[10];
    uint4 Size;        // width, height
};

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Size.x || id.y >= Size.y) return;
    const int2 pixel = id.xy;
    const float4 image = Image[pixel];
    const float depth = Positions[pixel].w;
    if (depth <= 0.0)
    {
        Result[pixel] = image;
        return;
    }

    // The rays' noise averaged over the water around, at about the same distance
    float lit = 0.0, weights = 0.0;
    for (int y = -2; y <= 2; y++)
        for (int x = -2; x <= 2; x++)
        {
            const int2 p = clamp(pixel + int2(x, y), 0, int2(Size.xy) - 1);
            const float other = Positions[p].w;
            if (other <= 0.0 || abs(other - depth) > depth * 0.1) continue;
            const float weight = exp(-(x * x + y * y) * 0.3);
            lit += Mask[p] * weight;
            weights += weight;
        }
    lit /= weights; // the pixel itself is always in
    if (Range.y > 0.0) lit = lerp(1.0, lit, saturate((Range.y - depth) / max(Range.y - Range.x, 1e-3)));

    // Never lighter than lit: Image is also under the clouds' shadows (EVE's, drawn on the ocean)
    const float3 dark = min(Shadowed[pixel].rgb, image.rgb);
    Result[pixel] = float4(lerp(dark, image.rgb, lit), image.a);
}
