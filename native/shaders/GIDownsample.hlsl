// RTGI traced below the render resolution (scale > 1): NRD ReLAX's guides at the trace resolution, from the full
// resolution guides (Guides.hlsl) at each low resolution sample's pixel (i * scale + scale / 2, as GIUpsample.hlsl).
// Motion is in uv units, the same at every resolution. Everything is read and written as UAVs (the guides stay in
// UNORDERED_ACCESS between the passes).

RWTexture2D<float> ViewZ : register(u0);
RWTexture2D<unorm float4> NormalRoughness : register(u1);
RWTexture2D<float4> Motion : register(u2);
RWTexture2D<float> LowViewZ : register(u3);
RWTexture2D<unorm float4> LowNormalRoughness : register(u4);
RWTexture2D<float4> LowMotion : register(u5);

struct Constants
{
    uint width;     // full resolution
    uint height;
    uint lowWidth;
    uint lowHeight;
    uint scale;
    uint3 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.lowWidth || id.y >= g_Constants.lowHeight)
        return;

    uint2 source = min(id.xy * g_Constants.scale + g_Constants.scale / 2, uint2(g_Constants.width, g_Constants.height) - 1);
    LowViewZ[id.xy] = ViewZ[source];
    LowNormalRoughness[id.xy] = NormalRoughness[source];
    LowMotion[id.xy] = Motion[source];
}
