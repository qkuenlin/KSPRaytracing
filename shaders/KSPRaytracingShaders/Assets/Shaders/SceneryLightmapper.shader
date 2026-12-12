// Deferred stand-in for KSP's KSP/Scenery/Emissive/Lightmapper (and its _Specular variant), the VAB's and the SPH's
// interiors, while the ray traced GI is applied there (SceneryLightmapper.cs swaps the shader, the materials keep their
// properties). KSP's shader is forward only (Deferred has no replacement): those interiors wrote no G-buffer, so the
// RT passes read a cleared normal and the GI and reflections couldn't be applied to them.
// - Unity's baked lightmaps (non-directional) as KSP's, scaled by _RTSceneryLightmapKept (RaytracingCamera: the GI
//   lights them instead, the baked light isn't counted twice; 1 where the GI isn't applied), whole where it's brighter
//   than _RTSceneryLightmapSources (the windows and the lamps baked in: light sources the RT world lacks).
// - Specular from the legacy Blinn-Phong properties (LegacySpecular below): _SpecColor and _Shininess when the material
//   has them, else a rough dielectric.
// - Emission: _Illum (its own emissive texture: the window panes, the lamps) * _EmissiveColor * _Emission, day and night,
//   as KSP's; _Emissive * _EmissiveColor for Deferred's scenery shaders.
// - Also stands in for Deferred's KSP/Scenery/* replacements on the lightmapped renderers (the VAB's props): Deferred's
//   bundle strips Unity's lightmap variants, so those lost their G-buffer pass; _BumpMap as theirs.
// - Unity's ambient zeroed in the G-buffer pass, as Deferred's replacements: the reflections pass adds the ambient (or
//   the RT GI).
Shader "KSPRaytracing/SceneryLightmapper"
{
    Properties
    {
        _Color ("Main Color", Color) = (1, 1, 1, 1)
        _MainTex ("Base (RGB)", 2D) = "white" {}
        _Illum ("Illumin", 2D) = "black" {}
        _Emissive ("Emissive Map", 2D) = "black" {}
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _EmissiveColor ("Emissive Color", Color) = (0, 0, 0, 1)
        _Emission ("Emission", Range(0, 8)) = 1
        _SpecColor ("Specular Color", Color) = (0, 0, 0, 0)
        _Shininess ("Shininess", Range(0.01, 1)) = 0.078125
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }

        Stencil
        {
            Ref 3 // Deferred's scenery
            Comp Always
            Pass Replace
        }

        CGPROGRAM
        #pragma surface surf SceneryLightmapper exclude_path:prepass nometa
        #pragma target 3.0
        #include "UnityPBSLighting.cginc"

        sampler2D _MainTex, _Illum, _Emissive, _BumpMap;
        fixed4 _Color, _EmissiveColor;
        half _Shininess;
        float _Emission;
        float _RTSceneryLightmapKept;
        float _RTSceneryLightmapSources; // kept whole above this (decoded), over the next half: the baked windows and lamps

        struct Input
        {
            float2 uv_MainTex;
            float2 uv_BumpMap;
            float2 uv_Emissive;
        };

        // Legacy Blinn-Phong to the specular workflow. Unity's legacy shaders raise n.h to _Shininess * 128; that exponent
        // maps to a GGX roughness by Walter et al. ("Microfacet models for refraction", 2007): alpha = sqrt(2 / (n + 2)).
        // The specular map (the albedo's alpha) scales the smoothness. The legacy specular color is an unnormalized
        // lobe's peak; over the hemisphere a normalized one integrates to pi times less.
        void LegacySpecular(float legacyShininess, float specularMap, float3 legacySpecularColor, out float smoothness, out float3 specular)
        {
            float exponent = max(legacyShininess, 0.0) * 128.0;
            float alpha = sqrt(2.0 / (exponent + 2.0));
            smoothness = saturate(1.0 - sqrt(alpha)) * specularMap;
            specular = saturate(legacySpecularColor) / UNITY_PI;
        }

        // No legacy specular: a rough dielectric (F0 0.04, as Unity's Standard shader's non-metals)
        static const float DefaultSmoothness = 0.3;
        static const float DefaultSpecular = 0.04;

        void surf(Input i, inout SurfaceOutputStandardSpecular o)
        {
            fixed4 color = tex2D(_MainTex, i.uv_MainTex) * _Color;
            o.Albedo = color.rgb;
            o.Occlusion = 1.0;
            o.Normal = UnpackNormal(tex2D(_BumpMap, i.uv_BumpMap));

            if (max(_SpecColor.r, max(_SpecColor.g, _SpecColor.b)) > 0.0)
            {
                LegacySpecular(_Shininess, color.a, _SpecColor.rgb, o.Smoothness, o.Specular);
            }
            else
            {
                o.Smoothness = DefaultSmoothness * color.a;
                o.Specular = DefaultSpecular;
            }

            o.Emission = (tex2D(_Illum, i.uv_MainTex).rgb * _Emission + tex2D(_Emissive, i.uv_Emissive).rgb) * _EmissiveColor.rgb;

#if UNITY_PASS_DEFERRED
            unity_SHAr = 0.0.xxxx;
            unity_SHAg = 0.0.xxxx;
            unity_SHAb = 0.0.xxxx;
#endif
        }

        // StandardSpecular, the lightmap (the indirect diffuse) scaled
        inline half4 LightingSceneryLightmapper(SurfaceOutputStandardSpecular s, half3 viewDir, UnityGI gi)
        {
            return LightingStandardSpecular(s, viewDir, gi);
        }

        inline half4 LightingSceneryLightmapper_Deferred(SurfaceOutputStandardSpecular s, half3 viewDir, UnityGI gi,
                                                         out half4 outGBuffer0, out half4 outGBuffer1, out half4 outGBuffer2)
        {
            return LightingStandardSpecular_Deferred(s, viewDir, gi, outGBuffer0, outGBuffer1, outGBuffer2);
        }

        inline void LightingSceneryLightmapper_GI(SurfaceOutputStandardSpecular s, UnityGIInput data, inout UnityGI gi)
        {
            LightingStandardSpecular_GI(s, data, gi);
#if defined(LIGHTMAP_ON)
            // The light sources baked in (the windows, the lamps: brighter than the light they cast) kept whole
            float source = smoothstep(_RTSceneryLightmapSources, _RTSceneryLightmapSources + 0.5, Luminance(gi.indirect.diffuse));
            gi.indirect.diffuse *= lerp(saturate(_RTSceneryLightmapKept), 1.0, source);
#endif
        }
        ENDCG
    }
    Fallback "Legacy Shaders/Self-Illumin/VertexLit"
}
