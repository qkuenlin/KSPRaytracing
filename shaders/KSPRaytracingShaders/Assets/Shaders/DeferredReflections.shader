// KSPRaytracing's deferred reflections pass, installed in place of Deferred's (KSPRaytracing/DeferredLighting.cs) while
// the ray traced GI or reflections apply to the render. Built on Unity's built-in Internal-DeferredReflections
// (Copyright (c) 2016 Unity Technologies, MIT license), which only adds the reflection probes' specular. This pass also
// adds the diffuse ambient, as Deferred's does (Deferred sets the globals below for its own pass; this one reads them so
// the two match where nothing is traced):
// - The ambient: the probe seen through a wide lobe, scaled and desaturated by Deferred's settings, never below KSP's
//   own ambient color. Where the GI is traced (useRTGIOnCurrentCamera) the GI replaces it.
// - The specular: the probe's, unless Deferred's SSR or its switches replace it on this camera. Where the reflections
//   are traced (useRTReflectionsOnCurrentCamera) they replace it.
// - IVA cameras: the probe is rendered in world space, the IVA in its own space, internalSpaceToWorld maps between.

Shader "KSPRaytracing/Internal-DeferredReflections" {
Properties {
    _SrcBlend ("", Float) = 1
    _DstBlend ("", Float) = 1
}
SubShader {

// Calculates reflection contribution from a single probe (rendered as cubes) or default reflection (rendered as full screen quad)
Pass {
    ZWrite Off
    ZTest LEqual
    Blend [_SrcBlend] [_DstBlend]
CGPROGRAM
#pragma target 3.0
#pragma vertex vert_deferred
#pragma fragment frag

#include "UnityCG.cginc"
#include "UnityDeferredLibrary.cginc"
#include "UnityStandardUtils.cginc"
#include "UnityGBuffer.cginc"
#include "UnityStandardBRDF.cginc"
#include "UnityPBSLighting.cginc"
#include "SmoothnessRemap.cginc"

sampler2D _CameraGBufferTexture0;
sampler2D _CameraGBufferTexture1;
sampler2D _CameraGBufferTexture2;

// Set by Deferred per camera
int useReflectionProbeOnCurrentCamera;      // 0: no probe on this camera, the pass adds nothing
int disableProbeReflectionsOnCurrentCamera; // 1: no probe specular
int useSSROnCurrentCamera;                  // 1: Deferred's SSR draws the specular instead
float deferredAmbientBrightness;            // the ambient's scale
float deferredAmbientTint;                  // how much of the probe's color the ambient keeps (0: grey)
float3 legacyAmbientColor;                  // KSP's ambient color
float4x4 internalSpaceToWorld;              // IVA cameras: their space to the world's, identity otherwise

// Ray traced diffuse GI from KSPRaytracing (rgb = irradiance / pi, w = 0 where not traced), replacing the ambient
// on the cameras it's traced for (set before this pass, cleared after it)
sampler2D _RTGITexture;
int useRTGIOnCurrentCamera;

// Ray traced reflections from KSPRaytracing (rgb = the radiance averaged over the pixel's GGX lobe, the probe's
// convention, w = 0 where not traced), replacing the probe's specular (Deferred's SSR is off meanwhile)
sampler2D _RTReflectionTexture;
#include "RTRange.cginc" // faded out towards the RT world's range
int useRTReflectionsOnCurrentCamera;

// Debug (RaytracingCamera.ReflectionsPassDebug): where this pass runs, red: the GI applied (its w > 0), green: the GI's
// range weight, blue: the G-buffer's albedo; added over the render
float _RTReflectionsPassDebug;

// Perceptual roughness of the probe lookup standing in for the irradiance (a wide, blurry mip)
static const float AmbientLookupRoughness = 0.55;
// Width of the switch from KSP's ambient to the probe's, in units of their magnitude
static const float AmbientFloorBlend = 0.01;

half3 distanceFromAABB(half3 p, half3 aabbMin, half3 aabbMax)
{
    return max(max(p - aabbMax, aabbMin - p), half3(0.0, 0.0, 0.0));
}

// The diffuse ambient where nothing is traced, from the probe (probeNormal in the probe's space)
float3 ProbeAmbient(float3 probeNormal, half4 probeHDR)
{
    float3 probe = Unity_GlossyEnvironment(UNITY_PASS_TEXCUBE(unity_SpecCube0), probeHDR, probeNormal, AmbientLookupRoughness);
    probe *= deferredAmbientBrightness;

    // Towards grey by the tint setting: a fully colored sky overpowers the scene's own colors
    float grey = length(probe);
    float3 ambient = grey + deferredAmbientTint * (probe - grey);

    // KSP's ambient color wherever the probe gives less (inside buildings, the night side)
    float level = length(ambient);
    float floorLevel = length(legacyAmbientColor);
    return lerp(legacyAmbientColor, ambient, saturate((level - floorLevel) / AmbientFloorBlend));
}

half4 frag (unity_v2f_deferred i) : SV_Target
{
    [branch]
    if (useReflectionProbeOnCurrentCamera == 0)
        return 0.0;

    // Stripped from UnityDeferredCalculateLightParams, refactor into function ?
    i.ray = i.ray * (_ProjectionParams.z / i.ray.z);
    float2 uv = i.uv.xy / i.uv.w;

    // read depth and reconstruct world position
    float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
    depth = Linear01Depth (depth);
    float4 viewPos = float4(i.ray * depth,1);
    float3 worldPos = mul (unity_CameraToWorld, viewPos).xyz;

    half4 gbuffer0 = tex2D (_CameraGBufferTexture0, uv);
    half4 gbuffer1 = tex2D (_CameraGBufferTexture1, uv);
    half4 gbuffer2 = tex2D (_CameraGBufferTexture2, uv);
    UnityStandardData data = UnityStandardDataFromGbuffer(gbuffer0, gbuffer1, gbuffer2);
    data.smoothness = RemapSmoothness(data.smoothness, gbuffer0.rgb, uv);

    float3 eyeVec = normalize(worldPos - _WorldSpaceCameraPos);
    half oneMinusReflectivity = 1 - SpecularStrength(data.specularColor);

    // The probe lookups in the probe's (the world's) space; the shading below stays in the camera's
    float3 probeNormal = mul((float3x3)internalSpaceToWorld, data.normalWorld);

    // Unused member don't need to be initialized
    UnityGIInput d;
    d.worldPos = mul((float3x3)internalSpaceToWorld, worldPos); // rotated only, as Deferred's pass
    d.worldViewDir = mul((float3x3)internalSpaceToWorld, -eyeVec);
    d.probeHDR[0] = unity_SpecCube0_HDR;
    d.boxMin[0].w = 1; // 1 in .w allow to disable blending in UnityGI_IndirectSpecular call since it doesn't work in Deferred

    float blendDistance = unity_SpecCube1_ProbePosition.w; // will be set to blend distance for this probe
    #ifdef UNITY_SPECCUBE_BOX_PROJECTION
    d.probePosition[0]  = unity_SpecCube0_ProbePosition;
    d.boxMin[0].xyz     = unity_SpecCube0_BoxMin - float4(blendDistance,blendDistance,blendDistance,0);
    d.boxMax[0].xyz     = unity_SpecCube0_BoxMax + float4(blendDistance,blendDistance,blendDistance,0);
    #endif

    UnityIndirect ind;
    ind.specular = 0;
    [branch]
    if (useSSROnCurrentCamera == 0 && disableProbeReflectionsOnCurrentCamera == 0)
    {
        Unity_GlossyEnvironmentData g = UnityGlossyEnvironmentSetup(data.smoothness, d.worldViewDir, probeNormal, data.specularColor);
        ind.specular = UnityGI_IndirectSpecular(d, data.occlusion, g);
    }
    ind.diffuse = ProbeAmbient(probeNormal, d.probeHDR[0]) * data.occlusion;

    [branch]
    if (useRTGIOnCurrentCamera != 0)
    {
        float4 rtgi = tex2D(_RTGITexture, uv);
        if (rtgi.w > 0.0)
            ind.diffuse = lerp(ind.diffuse, rtgi.rgb, RTRangeWeight(viewPos.z)); // already occluded by the scene
    }

    [branch]
    if (useRTReflectionsOnCurrentCamera != 0)
    {
        float4 reflection = tex2D(_RTReflectionTexture, uv);
        if (reflection.w > 0.0)
            ind.specular = lerp(ind.specular, reflection.rgb, RTRangeWeight(viewPos.z)); // already occluded by the scene
    }

    [branch]
    if (_RTReflectionsPassDebug > 0.5)
    {
        float4 rtgiDebug = tex2D(_RTGITexture, uv);
        return half4(useRTGIOnCurrentCamera != 0 && rtgiDebug.w > 0.0 ? 1.0 : 0.0, RTRangeWeight(viewPos.z), Luminance(data.diffuseColor), 1.0);
    }

    UnityLight light;
    light.color = half3(0, 0, 0);
    light.dir = half3(0, 1, 0);

    half3 rgb = UNITY_BRDF_PBS (data.diffuseColor, data.specularColor, oneMinusReflectivity, data.smoothness, data.normalWorld, -eyeVec, light, ind).rgb;

    // Calculate falloff value, so reflections on the edges of the probe would gradually blend to previous reflection.
    // Also this ensures that pixels not located in the reflection probe AABB won't
    // accidentally pick up reflections from this probe.
    half3 distance = distanceFromAABB(worldPos, unity_SpecCube0_BoxMin.xyz, unity_SpecCube0_BoxMax.xyz);
    half falloff = saturate(1.0 - length(distance)/blendDistance);

    return half4(rgb, falloff);
}

ENDCG
}

// Adds reflection buffer to the lighting buffer
Pass
{
    ZWrite Off
    ZTest Always
    Cull Off
    Blend [_SrcBlend] [_DstBlend]
    // The emission buffer's alpha marks the drawn surfaces in LDR (DeferredShading.shader's decode pass), keep it
    ColorMask RGB

    CGPROGRAM
        #pragma target 3.0
        #pragma vertex vert
        #pragma fragment frag
        #pragma multi_compile ___ UNITY_HDR_ON

        #include "UnityCG.cginc"

        sampler2D _CameraReflectionsTexture;

        struct v2f {
            float2 uv : TEXCOORD0;
            float4 pos : SV_POSITION;
        };

        v2f vert (float4 vertex : POSITION)
        {
            v2f o;
            o.pos = UnityObjectToClipPos(vertex);
            o.uv = ComputeScreenPos (o.pos).xy;
            return o;
        }

        half4 frag (v2f i) : SV_Target
        {
            half4 c = tex2D (_CameraReflectionsTexture, i.uv);
            #ifdef UNITY_HDR_ON
            return float4(c.rgb, 0.0f);
            #else
            return float4(exp2(-c.rgb), 0.0f);
            #endif

        }
    ENDCG
}

}
Fallback Off
}
