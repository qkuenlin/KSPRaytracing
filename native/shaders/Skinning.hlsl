// Linear blend skinning of a skinned mesh instance (M4, docs/D3D12Interop.md), into the vertex buffer its BLAS is
// refit from. Bone matrices map bind pose positions into the renderer's space without scale (computed in C#:
// rendererSpace * bone.localToWorld * bindpose), the instance transform places that space in the world.
// Blend shapes and cloth are ignored.
//
// The same dispatch skins the normals into the instance's own slice of the vertex data pool (per triangle, see
// GeometryData.hlsli), which GetSurface reads for its hits: thread i skins vertex i's position and triangle i's
// corner normals (rotated by the bones' 3x3, normalized). Instances with motion (VertexHasMotion) also get their
// corners' motion since the previous pose (previous minus current position in the renderer's space, half3 each), which
// the denoiser guides add to their hits (Guides.hlsl).

StructuredBuffer<float3> BindPositions : register(t0);
StructuredBuffer<uint4> BoneIndices : register(t1);
StructuredBuffer<float4> BoneWeights : register(t2);
StructuredBuffer<float4> Bones : register(t3); // 3 rows (3x4) per bone
StructuredBuffer<float3> BindNormals : register(t4);
StructuredBuffer<uint> Indices : register(t5);   // absolute, the BLAS geometries back to back
StructuredBuffer<float4> PrevBones : register(t6); // the previous pose's, as Bones
RWStructuredBuffer<float3> Posed : register(u0);
RWBuffer<uint> VertexData : register(u1);        // the vertex data pool

struct Constants
{
    uint vertexCount;
    uint boneCount;
    uint triangleCount; // 0: no vertex data
    uint dataStart;     // the instance's slice of the pool (its first triangle)
    uint stride;        // uints per triangle
    uint normalsOffset; // first uint of the 16 bit values in a triangle (normals, then colors)
    uint motionOffset;  // first uint of the corners' motion in a triangle, 0: none
    uint padding;
};

ConstantBuffer<Constants> g_Constants : register(b0);

float3 Transform(uint bone, float4 position)
{
    return float3(dot(Bones[bone * 3], position), dot(Bones[bone * 3 + 1], position), dot(Bones[bone * 3 + 2], position));
}

float3 PrevTransform(uint bone, float4 position)
{
    return float3(dot(PrevBones[bone * 3], position), dot(PrevBones[bone * 3 + 1], position), dot(PrevBones[bone * 3 + 2], position));
}

// The vertex's position in the previous pose minus the current one
float3 SkinMotion(uint v)
{
    float4 position = float4(BindPositions[v], 1.0);
    uint4 bones = BoneIndices[v];
    float4 weights = BoneWeights[v];

    float3 result = 0.0;
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        if (weights[i] > 0.0 && bones[i] < g_Constants.boneCount)
            result += weights[i] * (PrevTransform(bones[i], position) - Transform(bones[i], position));
    }
    return all(isfinite(result)) ? result : 0.0;
}

float3 SkinNormal(uint v)
{
    float4 normal = float4(BindNormals[v], 0.0);
    uint4 bones = BoneIndices[v];
    float4 weights = BoneWeights[v];

    float3 result = 0.0;
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        if (weights[i] > 0.0 && bones[i] < g_Constants.boneCount)
            result += weights[i] * Transform(bones[i], normal);
    }
    float l = dot(result, result);
    return l > 1e-20 ? result * rsqrt(l) : normal.xyz;
}

// Octahedral unit vector in 2 x snorm8 (x in the low byte), as EncodeOct16 in Plugin.cpp (DecodeOct16 in GeometryData.hlsli)
uint EncodeOct16(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-20);
    float2 e = n.xy;
    if (n.z < 0.0)
        e = (1.0 - abs(e.yx)) * float2(e.x >= 0.0 ? 1.0 : -1.0, e.y >= 0.0 ? 1.0 : -1.0);
    int2 q = int2(round(clamp(e, -1.0, 1.0) * 127.0));
    return uint(q.x & 0xFF) | (uint(q.y & 0xFF) << 8);
}

[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint v = id.x;
    if (v < g_Constants.vertexCount)
    {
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

    uint t = id.x;
    if (t < g_Constants.triangleCount)
    {
        uint n0 = EncodeOct16(SkinNormal(Indices[t * 3]));
        uint n1 = EncodeOct16(SkinNormal(Indices[t * 3 + 1]));
        uint n2 = EncodeOct16(SkinNormal(Indices[t * 3 + 2]));

        uint at = g_Constants.dataStart + t * g_Constants.stride + g_Constants.normalsOffset;
        VertexData[at] = n0 | (n1 << 16);
        VertexData[at + 1] = n2 | (VertexData[at + 1] & 0xFFFF0000); // the first color stays (0 without colors)

        if (g_Constants.motionOffset != 0)
        {
            uint motionAt = g_Constants.dataStart + t * g_Constants.stride + g_Constants.motionOffset;
            [unroll]
            for (uint k = 0; k < 3; k++)
            {
                float3 motion = SkinMotion(Indices[t * 3 + k]);
                VertexData[motionAt + k * 2] = f32tof16(motion.x) | (f32tof16(motion.y) << 16);
                VertexData[motionAt + k * 2 + 1] = f32tof16(motion.z);
            }
        }
    }
}
