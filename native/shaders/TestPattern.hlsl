// M1 interop test: written by the D3D12 device into a texture shared with Unity's D3D11 device.
// Animated gradient with a checkerboard, so tearing, stalls or a missing copy are easy to spot.

RWTexture2D<float4> Output : register(u0);

struct Constants
{
    float time;
    uint width;
    uint height;
    uint padding;
};

ConstantBuffer<Constants> g_Constants : register(b0); // NVRHI push constants (root constants)

[numthreads(8, 8, 1)]
void main(uint2 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float2 uv = (float2(id) + 0.5) / float2(g_Constants.width, g_Constants.height);

    float pulse = 0.5 + 0.5 * sin(g_Constants.time * 3.0);
    uint2 cell = (id + uint2(g_Constants.time * 60.0, 0)) / 64;
    float checker = ((cell.x + cell.y) & 1) ? 1.0 : 0.6;

    Output[id] = float4(uv.x * checker, uv.y * checker, pulse, 1.0);
}
