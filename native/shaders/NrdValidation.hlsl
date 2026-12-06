// NRD's validation overlay (CommonSettings::enableValidation, ReLAX's OUT_VALIDATION: a 4x4 grid of debug views) over
// a GI or reflection output (gamma rgb, w = 1, 0 on sky), for the GI debug views to show. The overlay is at ReLAX's
// resolution (the trace resolution), stretched over the output. Both read and written as UAVs (automatic barriers are
// off, everything stays in UNORDERED_ACCESS).

RWTexture2D<float4> Output : register(u0);
RWTexture2D<unorm float4> Validation : register(u1);

struct Constants
{
    uint width;      // output
    uint height;
    uint validationWidth;
    uint validationHeight;
};

ConstantBuffer<Constants> g_Constants : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    // Not flipped: NRD sees our textures as stored (bottom row first, its matrices flip clip y), so its views of the
    // screen line up with the output as stored (the grid's first row shows at the bottom)
    uint2 source = (id.xy * uint2(g_Constants.validationWidth, g_Constants.validationHeight)) / uint2(g_Constants.width, g_Constants.height);
    float4 overlay = Validation[min(source, uint2(g_Constants.validationWidth, g_Constants.validationHeight) - 1)];
    if (overlay.a <= 0.0)
        return;

    float4 output = Output[id.xy];
    Output[id.xy] = float4(lerp(output.w > 0.0 ? output.rgb : 0.0, overlay.rgb, overlay.a), 1.0);
}
