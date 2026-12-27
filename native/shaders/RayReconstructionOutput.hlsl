// DLSS Ray Reconstruction's output (linear) back to the image KSP draws: display referred, gamma space
// (RayReconstruction.cpp, the inverse of RayReconstructionInputs.hlsl's)

Texture2D<float4> Linear : register(t0);
RWTexture2D<float4> Output : register(u0);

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
    float3 color = Linear[id.xy].rgb;
    Output[id.xy] = float4(all(isfinite(color)) ? pow(saturate(color), 1.0 / 2.2) : 0.0, 1.0);
}
