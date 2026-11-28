// M2 shadow pipeline stub (docs/D3D12Interop.md): the real inputs and output of the ray traced shadows, without the
// ray tracing. Input: world space ray origins from KSPRaytracing/ShadowInputs (w = 0 on sky). Output: shadow mask
// (1 = lit, 0 = shadowed), here a 1 m world space checkerboard, which stays fixed on surfaces when the camera moves if
// the positions are right.

Texture2D<float4> Input : register(t0);
RWTexture2D<float> Mask : register(u0);

struct Constants
{
    float3 lightDir;    // towards the light
    float maxDistance;
    uint width;
    uint height;
    uint2 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    if (input.w < 0.5)
    {
        Mask[id.xy] = 1.0;
        return;
    }

    int3 cell = int3(floor(input.xyz));
    bool odd = ((cell.x + cell.y + cell.z) & 1) != 0;
    Mask[id.xy] = odd ? 0.25 : 1.0;
}
