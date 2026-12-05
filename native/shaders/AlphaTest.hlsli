// The ray tracing world's surfaces: alpha testing of ray hits on alpha cut materials (leaves, grass, cutout parts), and
// the vertex data and materials of the hits (GetSurface).
//
// Instances with alpha cut materials are not forced opaque: their triangles come out of RayQuery.Proceed() as
// non-opaque candidates, PassesAlphaTest decides whether the texture is opaque at the hit.
//
// Per geometry info: InstanceContributionToHitGroupIndex of the instance + geometry index in its BLAS (info 0: the
// instances without vertex data). The vertex data of a mesh is stored per triangle in one shared pool, so a hit needs
// no index lookup. Per triangle, what the mesh has (dataLayout), in this order: the 3 corners' UV0 (half2, 3 uints),
// their UV1 (3 uints), then 16 bit values two per uint: their normals (oct16, always) and colors (RGB565).
// Textures (their mip chains from 512 px at most) are in a bindless table.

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
    float2 padding;
};

static const uint NoSlot = 0xFFFFFFFF;

StructuredBuffer<GeometryInfo> Geometries : register(t2);
Buffer<uint> VertexData : register(t3);
SamplerState AlphaSampler : register(s0);
Texture2D Textures[] : register(t0, space1);

// Keep in sync with VertexDataLayout in Plugin.cpp
static const uint VertexHasUv0 = 1;
static const uint VertexHasUv1 = 2;
static const uint VertexHasColors = 4;

// Where a triangle's attributes are in VertexData
struct TriangleData
{
    uint attributes; // VertexHas*
    uint uv0;        // first of 3 uints each, valid when present
    uint uv1;
    uint shorts;     // normals (3 x 16 bits), then colors (3 x 16 bits)
};

TriangleData LocateTriangle(uint dataStart, uint dataLayout, uint primitive)
{
    TriangleData t;
    t.attributes = dataLayout >> 8;
    t.uv0 = dataStart + primitive * (dataLayout & 0xFF);
    t.uv1 = t.uv0 + ((t.attributes & VertexHasUv0) ? 3 : 0);
    t.shorts = t.uv1 + ((t.attributes & VertexHasUv1) ? 3 : 0);
    return t;
}

// The k-th 16 bit value of a triangle (0-2: normals, 3-5: colors)
uint TriangleShort(TriangleData t, uint k)
{
    return (VertexData[t.shorts + k / 2] >> ((k & 1) * 16)) & 0xFFFF;
}

// Keep in sync with MaterialFlags in Plugin.cpp
static const uint MaterialVertexColor = 1; // albedo times the vertex colors (PQS terrain: the planet's color map)
static const uint MaterialBlend = 2;       // two textures blended by a mask, each with its color (the KSC ground)
static const uint MaterialFirstObjectXZ = 4; // the first texture mapped on the object's XZ plane (st: per meter), not UV0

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

// The mip level that covers a footprint (object space meters across) with one texel: uvPerMeter and the material's UV
// scale give the texels per meter
float TextureLevel(uint slot, float2 uvScale, float uvPerMeter, float footprint)
{
    uint width, height, levels;
    Textures[NonUniformResourceIndex(slot)].GetDimensions(0, width, height, levels);
    float texels = footprint * uvPerMeter * max(abs(uvScale.x) * width, abs(uvScale.y) * height);
    return clamp(log2(max(texels, 1e-8)), 0.0, levels - 1.0);
}

float4 SampleMaterial(uint slot, float2 uv, float4 st, float uvPerMeter, float footprint)
{
    return Textures[NonUniformResourceIndex(slot)].SampleLevel(AlphaSampler, uv * st.xy + st.zw, TextureLevel(slot, st.xy, uvPerMeter, footprint));
}

bool PassesAlphaTest(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];
    if (g.alphaSlot == NoSlot || g.dataStart == NoSlot)
        return true;
    TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, primitive);
    if (!(t.attributes & VertexHasUv0))
        return true;

    float2 uv = InterpolateUv(t.uv0, barycentrics);
    uv = uv * g.st.xy + g.st.zw;

    float4 texel = Textures[NonUniformResourceIndex(g.alphaSlot)].SampleLevel(AlphaSampler, uv, 0);
    if (g.cutoff < 0.0)
        return max(texel.r, max(texel.g, texel.b)) < -g.cutoff; // lit window panes let the light through
    return texel.a >= g.cutoff;
}

// Commits the candidates that pass the alpha test until the query is done
#define PROCEED_WITH_ALPHA_TEST(query) \
    while (query.Proceed()) \
    { \
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE && \
            PassesAlphaTest(query.CandidateInstanceContributionToHitGroupIndex(), query.CandidateGeometryIndex(), \
                            query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics())) \
            query.CommitNonOpaqueTriangleHit(); \
    }

struct Surface
{
    bool hasData;    // vertex data: uv and the smooth normal (without: the normal faces the ray, the albedo is the color)
    float2 uv;       // the mesh's UV0 (before the material's tiling), 0 without
    float2 uv1;      // its UV1 when stored (masks), otherwise UV0
    float3 normal;   // world space, unit, on the side the ray came from
    float3 albedo;   // main texture * color, as Unity's textures hold them (gamma space)
    float alpha;
};

// A hit's surface. worldToObject: (float3x3) of its WorldToObject3x4(); normals transform by its transpose (correct
// with non-uniform scales). objectPosition: the hit in object space (planar mapped materials). footprint: the ray's
// width at the hit in world meters, across the ray (its cone: spread angle times distance), for the texture levels;
// 0 = the most detailed.
Surface GetSurface(uint contribution, uint geometryIndex, uint primitive, float2 barycentrics, float3x3 worldToObject, float3 rayDirection,
                   float3 objectPosition, float footprint)
{
    GeometryInfo g = Geometries[contribution + geometryIndex];

    Surface s;
    s.hasData = g.dataStart != NoSlot;
    s.uv = 0.0;
    s.uv1 = 0.0;
    s.normal = -rayDirection;
    float4 albedo = g.color;

    if (s.hasData)
    {
        TriangleData t = LocateTriangle(g.dataStart, g.dataLayout, primitive);
        float w0 = 1.0 - barycentrics.x - barycentrics.y;
        if (t.attributes & VertexHasUv0)
            s.uv = InterpolateUv(t.uv0, barycentrics);
        s.uv1 = (t.attributes & VertexHasUv1) ? InterpolateUv(t.uv1, barycentrics) : s.uv;

        float3 objectNormal = DecodeOct16(TriangleShort(t, 0)) * w0 + DecodeOct16(TriangleShort(t, 1)) * barycentrics.x +
                              DecodeOct16(TriangleShort(t, 2)) * barycentrics.y;
        float3 normal = mul(objectNormal, worldToObject);
        normal = any(normal != 0.0) ? normalize(normal) : -rayDirection;
        s.normal = dot(normal, rayDirection) > 0.0 ? -normal : normal; // back faces: seen from behind

        // On the surface (stretched where the ray grazes it, at most 4x), in object space meters
        footprint *= length(worldToObject[0]) / max(abs(dot(s.normal, rayDirection)), 0.25);

        if (g.flags & MaterialBlend)
        {
            float4 first = g.color, second = g.color2;
            bool planar = (g.flags & MaterialFirstObjectXZ) != 0;
            float uv1Density = (t.attributes & VertexHasUv1) ? g.uvDensity.y : g.uvDensity.x;
            if (g.albedoSlot != NoSlot)
                first *= SampleMaterial(g.albedoSlot, planar ? objectPosition.xz : s.uv, g.st, planar ? 1.0 : g.uvDensity.x, footprint);
            if (g.albedo2Slot != NoSlot)
                second *= SampleMaterial(g.albedo2Slot, s.uv, g.st2, g.uvDensity.x, footprint);
            float mask = g.maskSlot != NoSlot ? SampleMaterial(g.maskSlot, s.uv1, g.maskSt, uv1Density, footprint).r : 0.0;
            albedo = lerp(first, second, mask);
        }
        else if (g.albedoSlot != NoSlot)
        {
            albedo *= SampleMaterial(g.albedoSlot, s.uv, g.st, g.uvDensity.x, footprint);
        }

        if ((g.flags & MaterialVertexColor) && (t.attributes & VertexHasColors))
        {
            albedo.rgb *= UnpackRgb565(TriangleShort(t, 3)) * w0 + UnpackRgb565(TriangleShort(t, 4)) * barycentrics.x +
                          UnpackRgb565(TriangleShort(t, 5)) * barycentrics.y;
        }
    }

    s.albedo = albedo.rgb;
    s.alpha = albedo.a;
    return s;
}
