// The motion for the upscalers that need it (UncoveredMotion.cpp), off the screen where something nearer has just moved
// away: their history there is of what left, not of what is seen now, and off the screen there is none. They find most of
// those pixels on their own, but keep copies of a craft over the dark of space.
//
// Found with the previous frame's depth, following the motion. Nothing moving, nothing uncovered: an edge the jitter comes
// and goes over keeps its history, its antialiasing needs it.

Texture2D<float> Depth : register(t0);      // Unity's, reversed: 1 near, 0 far (near / view depth)
Texture2D<float2> Motion : register(t1);    // UV, current minus previous
Texture2D<float4> Previous : register(t2);  // the last frame's Current
RWTexture2D<float2> Output : register(u0);  // as Motion
RWTexture2D<float4> Current : register(u1); // the motion in pixels, the depth's fourth root (a half's precision, far away)

struct Constants
{
    int width;
    int height;
    float2 motionScale; // UV to pixels, current to previous
    uint hasPrevious;
};

ConstantBuffer<Constants> g_Constants : register(b0);

static const float Nearer = 1.03;   // than the depth here, to be another surface
static const float Apart = 0.35;    // pixels between the two motions
static const int Reach = 2;         // pixels: the upscalers' history mixes as far
static const float OffScreen = 4.0; // UV

float Unpack(float depth)
{
    depth *= depth;
    return depth * depth;
}

[numthreads(8, 8, 1)]
void main(int3 id : SV_DispatchThreadID)
{
    const int2 size = int2(g_Constants.width, g_Constants.height);
    if (any(id.xy >= size))
        return;

    const float depth = Depth[id.xy];
    const float2 motion = Motion[id.xy] * g_Constants.motionScale;
    Current[id.xy] = float4(motion, sqrt(sqrt(max(depth, 0.0))), 0.0);
    Output[id.xy] = Motion[id.xy];

    const int2 before = int2(floor(float2(id.xy) + 0.5 + motion));
    if (g_Constants.hasPrevious == 0 || any(before < 0) || any(before >= size))
        return;

    // The nearest there was around the same place
    int2 offset;
    float3 nearest = 0.0;
    for (offset.y = -Reach; offset.y <= Reach; offset.y++)
        for (offset.x = -Reach; offset.x <= Reach; offset.x++)
        {
            const float3 previous = Previous[clamp(before + offset, 0, size - 1)].xyz;
            if (previous.z > nearest.z) nearest = previous;
        }
    nearest.z = Unpack(nearest.z);
    if (nearest.z <= depth * Nearer + 1e-7 || length(nearest.xy - motion) < Apart)
        return;

    // Still around: an edge, left to the upscaler until it's past
    const float edge = max(nearest.z / Nearer, depth * Nearer);
    for (offset.y = -1; offset.y <= 1; offset.y++)
        for (offset.x = -1; offset.x <= 1; offset.x++)
            if (Depth[clamp(id.xy + offset, 0, size - 1)] > edge)
                return;

    Output[id.xy] = OffScreen;
}
