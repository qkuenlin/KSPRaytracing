// Edge aware upsampling weights from the trace resolution to the render resolution (GIUpsample.hlsl, GIResolve.hlsl).
// Low resolution sample q stands for the full resolution pixel q * scale + scale / 2 (TraceSource, also in
// IndirectRays.hlsl): a full resolution pixel blends its 4 nearest samples bilinearly, each weighted down by how far its
// depth and normal are from the pixel's (both from the full resolution ray origins and guide at the sample's pixel), so
// the GI doesn't leak across edges. When every sample is rejected, the closest one is taken alone.

#ifndef UPSAMPLE_HLSLI
#define UPSAMPLE_HLSLI

static const float UpsampleDepthSharpness = 50.0; // weight e^-1 at a 2% depth difference
static const float UpsampleNormalPower = 8.0;

struct UpsampleTaps
{
    int2 texel[4];   // low resolution pixels
    float weight[4]; // normalized (sum 1), 0 for the rejected or missing ones
    bool found;      // false: no usable sample (all on sky)
};

// input: full resolution ray origins (w = linear view depth, 0 on sky), guide: full resolution world normals, low: the
// low resolution values (a sample counts where its w > 0).
UpsampleTaps UpsampleWeights(uint2 pixel, float depth, float3 normal, uint scale, uint2 lowSize, uint2 fullSize,
                             Texture2D<float4> input, Texture2D<float4> guide, RWTexture2D<float4> low)
{
    UpsampleTaps taps;
    float offset = float(scale / 2);
    float2 f = (float2(pixel) - offset) / float(scale);
    int2 base = int2(floor(f));
    float2 t = f - float2(base);
    int2 lowMax = int2(lowSize) - 1;
    int2 fullMax = int2(fullSize) - 1;

    float weightSum = 0.0;
    float bestError = 1e30;
    int bestTap = -1;

    [unroll]
    for (uint k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        int2 q = clamp(base + o, 0, lowMax);
        taps.texel[k] = q;
        taps.weight[k] = 0.0;
        if (low[q].w <= 0.0)
            continue;

        int2 source = min(q * int(scale) + int(scale / 2), fullMax);
        float sampleDepth = input[source].w;
        float4 sampleGuide = guide[source];
        if (sampleDepth <= 0.0 || dot(sampleGuide.xyz, sampleGuide.xyz) < 1e-6)
            continue;

        float depthError = abs(sampleDepth - depth) / max(depth, 1e-3);
        float normalDot = saturate(dot(normalize(sampleGuide.xyz), normal));
        float bilinear = (o.x != 0 ? t.x : 1.0 - t.x) * (o.y != 0 ? t.y : 1.0 - t.y);
        taps.weight[k] = bilinear * exp(-depthError * UpsampleDepthSharpness) * pow(normalDot, UpsampleNormalPower);
        weightSum += taps.weight[k];

        float error = depthError + (1.0 - normalDot);
        if (error < bestError)
        {
            bestError = error;
            bestTap = int(k);
        }
    }

    taps.found = bestTap >= 0;
    [unroll]
    for (uint i = 0; i < 4; i++)
        taps.weight[i] = weightSum > 1e-4 ? taps.weight[i] / weightSum : (int(i) == bestTap ? 1.0 : 0.0);
    return taps;
}

#endif
