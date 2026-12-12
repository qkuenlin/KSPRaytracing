// Our deferred lighting pass (DeferredLighting.cs installs it over Deferred/Internal-DeferredShading while "GGX lights"
// or "EON diffuse" is on; EON alone: Unity's BRDF for the specular, _RTGGXLights 0). Built on Unity's built-in
// Internal-DeferredShading (Copyright (c) 2016 Unity Technologies, MIT license), its BRDF replaced by the one the ray
// traced passes shade with (native/shaders/Lights.hlsli HitBrdf): Lambert diffuse plus GGX with
// Smith's height correlated visibility and Schlick's Fresnel, in the same (gamma) space, without Unity's gamma space
// approximation (the square root of the specular term) or its lower tier BRDFs. The sun, the point and spot lights and
// the RT reflections then follow one shading model. The diffuse: Lambert, or EON (EonDiffuse.cginc, _RTEonDiffuse).
Shader "KSPRaytracing/Internal-DeferredShading" {
Properties {
    _LightTexture0 ("", any) = "" {}
    _LightTextureB0 ("", 2D) = "" {}
    _ShadowMapTexture ("", any) = "" {}
    _SrcBlend ("", Float) = 1
    _DstBlend ("", Float) = 1
}
SubShader {

// Pass 1: Lighting pass
//  LDR case - Lighting encoded into a subtractive ARGB8 buffer
//  HDR case - Lighting additively blended into floating point buffer
Pass {
    ZWrite Off
    Blend [_SrcBlend] [_DstBlend]

    // The emission buffer's alpha marks the drawn surfaces in LDR (the decode pass below), keep it
    ColorMask RGB

CGPROGRAM
#pragma target 3.0
#pragma vertex vert_deferred
#pragma fragment frag
#pragma multi_compile_lightpass
#pragma multi_compile ___ UNITY_HDR_ON

#pragma exclude_renderers nomrt

#include "UnityCG.cginc"
#include "UnityDeferredLibrary.cginc"
#include "UnityPBSLighting.cginc"
#include "UnityStandardUtils.cginc"
#include "UnityStandardBRDF.cginc"
#include "UnityGBuffer.cginc"
#include "SmoothnessRemap.cginc"
#include "EonDiffuse.cginc"

sampler2D _CameraGBufferTexture0;
sampler2D _CameraGBufferTexture1;
sampler2D _CameraGBufferTexture2;
float _RTGGXLights; // 1: the rays' GGX, 0: Unity's BRDF's specular (Deferred's pass) with the EON diffuse

// Keep in sync with Lights.hlsli
static const float MinRoughness = 0.045; // perceptual: the debug view's (alpha 0.002), keeps the sharpest highlights finite
static const float MaxSpecular = 64.0;

// Specular anti-aliasing (Kaplanyan and Tokuyoshi, "Improved geometric specular antialiasing", as HDRP): the normal's
// variation over the pixel (its screen space derivatives) widens the GGX lobe, alpha^2 + min(2 variance, 0.2^2). Smooth
// normal mapped surfaces (the tarmac with a high roughness curve) otherwise sparkle: their highlight is narrower than a
// pixel. Flat surfaces keep their sharp highlights. Out of any branch (derivatives).
float FilteredSmoothness(float smoothness, float3 normal)
{
    float3 dndx = ddx(normal), dndy = ddy(normal);
    float variance = 0.25 * (dot(dndx, dndx) + dot(dndy, dndy));
    float perceptual = 1.0 - smoothness;
    float a = perceptual * perceptual;
    float filtered = sqrt(saturate(a * a + min(2.0 * variance, 0.04)));
    return 1.0 - sqrt(filtered);
}

// Lights.hlsli HitBrdf, times n.l: the light's color per unit of light
float3 Brdf(float3 diffuse, float3 specular, float smoothness, float3 normal, float3 view, float3 toLight)
{
    float nDotL = saturate(dot(normal, toLight));
    if (nDotL <= 0.0)
        return 0.0;

    // |n.v| (as Unity's BRDF): normal maps and smoothed normals face away from the camera at grazing angles (distant
    // terrain), clamping to 0 there dropped their specular in patches following the view
    float nDotV = max(abs(dot(normal, view)), 1e-4);
    float3 result = DiffuseTerm(diffuse, smoothness, normal, view, toLight, nDotL, nDotV);
    if (any(specular > 0.0))
    {
        float3 h = normalize(toLight + view);
        float nDotH = saturate(dot(normal, h));
        float vDotH = saturate(dot(view, h));

        float perceptual = max(1.0 - smoothness, MinRoughness);
        float a = perceptual * perceptual;
        float a2 = a * a;

        float d = nDotH * nDotH * (a2 - 1.0) + 1.0;
        float piD = a2 / max(d * d, 1e-8); // pi * D
        float visibility = 0.5 / max(nDotL * sqrt(nDotV * nDotV * (1.0 - a2) + a2) + nDotV * sqrt(nDotL * nDotL * (1.0 - a2) + a2), 1e-6);
        float3 fresnel = specular + (1.0 - specular) * pow(1.0 - vDotH, 5.0);

        result += min(fresnel * (piD * visibility), MaxSpecular);
    }
    return result * nDotL;
}

half4 CalculateLight (unity_v2f_deferred i)
{
    float3 wpos;
    float2 uv;
    float atten, fadeDist;
    float3 lightDir;

    #if defined(DIRECTIONAL)
        // The sun's shadows never fade with distance (Unity's shadow distance): the shadow mask also carries the ray
        // traced shadows and Deferred's cloud shadows and eclipses, to the horizon. A fade center out of reach.
        unity_ShadowFadeCenterAndType = float4(1e10, 1e10, 1e10, -1);
    #endif

    UnityDeferredCalculateLightParams (i, wpos, uv, lightDir, atten, fadeDist);

    // unpack Gbuffer
    half4 gbuffer0 = tex2D (_CameraGBufferTexture0, uv);
    half4 gbuffer1 = tex2D (_CameraGBufferTexture1, uv);
    half4 gbuffer2 = tex2D (_CameraGBufferTexture2, uv);
    UnityStandardData data = UnityStandardDataFromGbuffer(gbuffer0, gbuffer1, gbuffer2);

    float3 view = normalize(_WorldSpaceCameraPos - wpos);
    float3 normal = normalize(data.normalWorld);
    float smoothness = FilteredSmoothness(RemapSmoothness(data.smoothness, gbuffer0.rgb, uv), normal);
    float3 rgb;
    if (_RTGGXLights > 0.5)
    {
        rgb = _LightColor.rgb * atten * Brdf(data.diffuseColor, data.specularColor, smoothness, normal, view, lightDir);
    }
    else
    {
        // Unity's BRDF (UNITY_BRDF_PBS, the G-buffer's own smoothness) for the specular alone (no diffuse color, no
        // ambient), plus the EON diffuse (the rays' roughness: the remapped smoothness)
        UnityLight light;
        UNITY_INITIALIZE_OUTPUT(UnityLight, light);
        light.dir = lightDir;
        light.color = _LightColor.rgb * atten;
        UnityIndirect ind;
        UNITY_INITIALIZE_OUTPUT(UnityIndirect, ind);
        ind.diffuse = 0;
        ind.specular = 0;
        half oneMinusReflectivity = 1 - SpecularStrength(data.specularColor.rgb);
        rgb = UNITY_BRDF_PBS(0, data.specularColor, oneMinusReflectivity, data.smoothness, data.normalWorld, view, light, ind).rgb;
        float nDotL = saturate(dot(normal, lightDir));
        float nDotV = max(abs(dot(normal, view)), 1e-4);
        if (nDotL > 0.0)
            rgb += light.color * nDotL * DiffuseTerm(data.diffuseColor, smoothness, normal, view, lightDir, nDotL, nDotV);
    }

    return any(!isfinite(rgb)) ? 0.0 : half4(rgb, 1.0);
}

#ifdef UNITY_HDR_ON
half4
#else
fixed4
#endif
frag (unity_v2f_deferred i) : SV_Target
{
    half4 c = CalculateLight(i);
    #ifdef UNITY_HDR_ON
    return c;
    #else
    return exp2(-c);
    #endif
}

ENDCG
}


// Pass 2: Final decode pass.
// Used only with HDR off, to decode the logarithmic buffer into the main RT
Pass {
    ZTest Always Cull Off ZWrite Off

    Stencil {
        ref [_StencilNonBackground]
        readmask [_StencilNonBackground]
        // Normally just comp would be sufficient, but there's a bug and only front face stencil state is set (case 583207)
        compback equal
        compfront equal
    }


CGPROGRAM
#pragma target 3.0
#pragma vertex vert
#pragma fragment frag
#pragma exclude_renderers nomrt

#include "UnityCG.cginc"

sampler2D _LightBuffer;
struct v2f {
    float4 vertex : SV_POSITION;
    float2 texcoord : TEXCOORD0;
};

v2f vert (float4 vertex : POSITION, float2 texcoord : TEXCOORD0)
{
    v2f o;
    o.vertex = UnityObjectToClipPos(vertex);
    o.texcoord = texcoord.xy;
#ifdef UNITY_SINGLE_PASS_STEREO
    o.texcoord = TransformStereoScreenSpaceTex(o.texcoord, 1.0f);
#endif
    return o;
}

fixed4 frag (v2f i) : SV_Target
{
    // LDR: the stencil's background bit can't tell the IVA windows' depth masks (they write it too) from the drawn
    // surfaces, the emission buffer's alpha does (0 where only a depth mask was drawn): those pixels are left alone
    half4 light = tex2D(_LightBuffer, i.texcoord);
    clip(light.a - 0.5 / 255.0);
    return fixed4(-log2(light.rgb), 0.0);
}
ENDCG
}

}
Fallback Off
}
