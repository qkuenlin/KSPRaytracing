// The ray tracing world's geometry data: the geometry infos and the per triangle vertex data of the hits.
//
// Per geometry info: InstanceContributionToHitGroupIndex of the instance + geometry index in its BLAS (info 0: the
// instances without vertex data). The vertex data of a mesh is stored per triangle in one shared pool, so a hit needs
// no index lookup. Per triangle, what the mesh has (dataLayout), in this order: the 3 corners' UV0 (half2, 3 uints),
// their UV1 (3 uints), then 16 bit values two per uint: their normals (oct16, always) and colors (RGB565), then
// (skinned instances) their motion since the previous pose (half3 in 2 uints each, Skinning.hlsl).
// See StoreVertexData and GeometryInfo in Plugin.cpp.

#pragma once

// Keep in sync with GeometryInfo in Plugin.cpp
struct GeometryInfo
{
    uint dataStart;     // vertex data of this geometry's first triangle in VertexData, 0xFFFFFFFF = none
    uint alphaSlot;     // alpha test texture, 0xFFFFFFFF = opaque
    float cutoff;       // < 0: glass mask (an emissive map), opaque where its brightness is below -cutoff
    uint albedoSlot;    // the material's main texture, 0xFFFFFFFF = none (color only)
    float4 st;          // UV scale (xy) and offset (zw), the material's _MainTex_ST
    float4 color;       // the material's _Color
    uint flags;         // Material* below
    uint albedo2Slot;   // MaterialBlend: the second texture, 0xFFFFFFFF = none (color2 only)
    uint maskSlot;      // MaterialBlend: lerp(first, second, mask.r) on UV1, 0xFFFFFFFF = none (the first only)
    uint dataLayout;    // stride per triangle in uints (low 8 bits), VertexHas* << 8
    float4 st2;
    float4 color2;
    float4 maskSt;
    float2 uvDensity;   // UV0 and UV1 units per object space meter, over the geometry (texture levels)
    uint specularSlot;  // 0xFFFFFFFF = none (specular alone)
    uint emissiveSlot;  // 0xFFFFFFFF = none (emissive alone)
    float4 specularSt;
    float4 emissiveSt;
    float4 specular;    // rgb: specular color (MaterialMetallic: r = metallic), a: smoothness (0 rough - 1 mirror)
    float4 emissive;    // rgb: emitted color, times the emissive texture
};

static const uint NoSlot = 0xFFFFFFFF;

StructuredBuffer<GeometryInfo> Geometries : register(t2);
Buffer<uint> VertexData : register(t3);

// Keep in sync with VertexDataLayout in Plugin.cpp
static const uint VertexHasUv0 = 1;
static const uint VertexHasUv1 = 2;
static const uint VertexHasColors = 4;
static const uint VertexHasMotion = 8;

// Where a triangle's attributes are in VertexData
struct TriangleData
{
    uint attributes; // VertexHas*
    uint uv0;        // first of 3 uints each, valid when present
    uint uv1;
    uint shorts;     // normals (3 x 16 bits), then colors (3 x 16 bits)
    uint motion;     // first of 6 uints, valid when present
};

TriangleData LocateTriangle(uint dataStart, uint dataLayout, uint primitive)
{
    TriangleData t;
    t.attributes = dataLayout >> 8;
    t.uv0 = dataStart + primitive * (dataLayout & 0xFF);
    t.uv1 = t.uv0 + ((t.attributes & VertexHasUv0) ? 3 : 0);
    t.shorts = t.uv1 + ((t.attributes & VertexHasUv1) ? 3 : 0);
    t.motion = t.shorts + ((t.attributes & VertexHasColors) ? 3 : 2);
    return t;
}

// The k-th 16 bit value of a triangle (0-2: normals, 3-5: colors)
uint TriangleShort(TriangleData t, uint k)
{
    return (VertexData[t.shorts + k / 2] >> ((k & 1) * 16)) & 0xFFFF;
}

float2 UnpackHalf2(uint packed)
{
    return float2(f16tof32(packed), f16tof32(packed >> 16));
}

// Octahedral unit vector from 2 x snorm8 (x in the low byte), see EncodeOct16 in Plugin.cpp
float3 DecodeOct16(uint packed)
{
    float2 e = max(float2(int(packed << 24) >> 24, int(packed << 16) >> 24) / 127.0, -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

float3 UnpackRgb565(uint c)
{
    return float3((c >> 11) & 31, (c >> 5) & 63, c & 31) / float3(31.0, 63.0, 31.0);
}

float2 InterpolateUv(uint corner, float2 barycentrics)
{
    float2 uv0 = UnpackHalf2(VertexData[corner]);
    float2 uv1 = UnpackHalf2(VertexData[corner + 1]);
    float2 uv2 = UnpackHalf2(VertexData[corner + 2]);
    return uv0 * (1.0 - barycentrics.x - barycentrics.y) + uv1 * barycentrics.x + uv2 * barycentrics.y;
}
