// The image KSP draws (display referred, gamma space) to linear, for the upscalers that want it so (XessUpscaler.cpp). Their
// output goes back through RayReconstructionOutput.hlsl

Texture2D<float4> Color : register(t0);
RWTexture2D<float4> Linear : register(u0);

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
    Linear[id.xy] = float4(pow(saturate(Color[id.xy].rgb), 2.2), 1.0);
}
