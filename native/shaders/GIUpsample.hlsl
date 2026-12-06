// RTGI traced below the render resolution (scale > 1, KSPRT_SetGIScale): the low resolution result up to the GI output.
// Low resolution sample i stands for the full resolution pixel i * scale + scale / 2 (TraceSource, also in
// IndirectRays.hlsl and GIResolve.hlsl): a full resolution pixel blends its 4 nearest samples bilinearly, each weighted
// down by how far its depth and normal are from the pixel's (both from the full resolution ray origins and guide at
// the sample's pixel), so the GI doesn't leak across edges. When every sample is rejected, the closest one is taken.
// Output as the low resolution values: rgb = the GI in gamma space, w = 1, 0 on sky.

Texture2D<float4> Input : register(t0); // full resolution ray origins, w = linear view depth (0 on sky)
Texture2D<float4> Guide : register(t1); // full resolution world normals, w = 0 on sky
RWTexture2D<float4> Output : register(u0); // the GI output, full resolution
RWTexture2D<float4> Low : register(u1);    // the GI at low resolution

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

static const float DepthSharpness = 50.0; // weight e^-1 at a 2% depth difference
static const float NormalPower = 8.0;

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Constants.width || id.y >= g_Constants.height)
        return;

    float4 input = Input[id.xy];
    float4 guide = Guide[id.xy];
    if (input.w <= 0.0 || guide.w <= 0.0 || dot(guide.xyz, guide.xyz) < 1e-6)
    {
        Output[id.xy] = 0.0;
        return;
    }
    float depth = input.w;
    float3 normal = normalize(guide.xyz);

    uint scale = g_Constants.scale;
    float offset = float(scale / 2);
    float2 f = (float2(id.xy) - offset) / float(scale);
    int2 base = int2(floor(f));
    float2 t = f - float2(base);

    int2 lowMax = int2(g_Constants.lowWidth, g_Constants.lowHeight) - 1;
    int2 fullMax = int2(g_Constants.width, g_Constants.height) - 1;

    float3 sum = 0.0;
    float weightSum = 0.0;
    float bestError = 1e30;
    float3 best = 0.0;
    bool found = false;

    [unroll]
    for (uint k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        int2 q = clamp(base + o, 0, lowMax);
        float4 s = Low[q];
        if (s.w <= 0.0)
            continue;

        int2 source = min(q * int(scale) + int(scale / 2), fullMax);
        float sampleDepth = Input[source].w;
        float4 sampleGuide = Guide[source];
        if (sampleDepth <= 0.0 || dot(sampleGuide.xyz, sampleGuide.xyz) < 1e-6)
            continue;

        float depthError = abs(sampleDepth - depth) / max(depth, 1e-3);
        float normalDot = saturate(dot(normalize(sampleGuide.xyz), normal));
        float bilinear = (o.x != 0 ? t.x : 1.0 - t.x) * (o.y != 0 ? t.y : 1.0 - t.y);
        float weight = bilinear * exp(-depthError * DepthSharpness) * pow(normalDot, NormalPower);

        sum += s.rgb * weight;
        weightSum += weight;

        float error = depthError + (1.0 - normalDot);
        if (error < bestError)
        {
            bestError = error;
            best = s.rgb;
            found = true;
        }
    }

    float3 result = weightSum > 1e-4 ? sum / weightSum : best;
    Output[id.xy] = found ? float4(result, 1.0) : 0.0;
}
