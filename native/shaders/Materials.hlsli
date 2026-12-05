// The ray tracing world's materials: textures (their mip chains from 512 px at most) in a bindless table, and their
// sampling at the level a ray's footprint covers.

#pragma once

#include "GeometryData.hlsli"

SamplerState AlphaSampler : register(s0);
Texture2D Textures[] : register(t0, space1);

// Keep in sync with MaterialFlags in Plugin.cpp
static const uint MaterialVertexColor = 1; // albedo times the vertex colors (PQS terrain: the planet's color map)
static const uint MaterialBlend = 2;       // two textures blended by a mask, each with its color (the KSC ground)
static const uint MaterialFirstObjectXZ = 4; // the first texture mapped on the object's XZ plane (st: per meter), not UV0
static const uint MaterialSpecularInAlbedoAlpha = 8;     // KSP's specular shaders: the mask is the main texture's alpha
static const uint MaterialMetallic = 16;                 // Unity's Standard: specular.r and the specular texture's r are metallic
static const uint MaterialSmoothnessInSpecularAlpha = 32; // smoothness times the specular texture's alpha
static const uint MaterialInstanceEmissive = 64;          // emission times the instance's color (InstanceEmissive)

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
