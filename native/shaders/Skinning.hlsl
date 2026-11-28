// Linear blend skinning of a skinned mesh instance (M4, docs/D3D12Interop.md), into the vertex buffer its BLAS is
// refit from. Bone matrices map bind pose positions into the renderer's space without scale (computed in C#:
// rendererSpace * bone.localToWorld * bindpose), the instance transform places that space in the world.
// Blend shapes and cloth are ignored.

StructuredBuffer<float3> BindPositions : register(t0);
StructuredBuffer<uint4> BoneIndices : register(t1);
StructuredBuffer<float4> BoneWeights : register(t2);
StructuredBuffer<float4> Bones : register(t3); // 3 rows (3x4) per bone
RWStructuredBuffer<float3> Posed : register(u0);

struct Constants
{
    uint vertexCount;
    uint boneCount;
    uint2 padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

float3 Transform(uint bone, float4 position)
{
    return float3(dot(Bones[bone * 3], position), dot(Bones[bone * 3 + 1], position), dot(Bones[bone * 3 + 2], position));
}

[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint v = id.x;
    if (v >= g_Constants.vertexCount)
        return;

    float4 position = float4(BindPositions[v], 1.0);
    uint4 bones = BoneIndices[v];
    float4 weights = BoneWeights[v];

    float3 result = 0.0;
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        if (weights[i] > 0.0 && bones[i] < g_Constants.boneCount)
            result += weights[i] * Transform(bones[i], position);
    }

    Posed[v] = result;
}
