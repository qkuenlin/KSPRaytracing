// Writes NRD SIGMA's denoised shadow into the shadow mask (1 = lit, 0 = shadowed), sky lit.
// SIGMA's output is read through a UAV: it stays in the UNORDERED_ACCESS state NRD left it in.

#include "NRD.hlsli"

Texture2D<float4> Input : register(t0);          // ray origins, w = linear view depth (0 on sky)
RWTexture2D<float> Mask : register(u0);
RWTexture2D<unorm float> SigmaOutput : register(u1);

struct Constants
{
    uint width;
    uint height;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    Mask[id.xy] = Input[id.xy].w <= 0.0 ? 1.0 : saturate(SIGMA_BackEnd_UnpackShadow(SigmaOutput[id.xy]));
}
