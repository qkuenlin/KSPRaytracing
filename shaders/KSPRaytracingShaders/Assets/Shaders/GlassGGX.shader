// Transparent glass with the ray traced passes' GGX (DeferredShading.shader, Lights.hlsli HitBrdf), in place of Unity's
// Standard (Specular setup) on the glass (the kerbals' visors) while "GGX lights" is on (GlassShading.cs swaps the
// shader, keeping the material's properties): Standard's Transparent mode (premultiplied: the highlights and the
// reflection aren't faded by the alpha). The reflection probe's specular is left out where the RT glass reflections
// replace it (_RTGlassApplied, set per camera by RaytracedShadows: GlassComposite.shader adds them after this pass).
Shader "KSPRaytracing/GlassGGX"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo", 2D) = "white" {}
        _SpecColor ("Specular", Color) = (0.2,0.2,0.2,1)
        _SpecGlossMap ("Specular", 2D) = "white" {}
        _Glossiness ("Smoothness", Range(0,1)) = 0.5
        _GlossMapScale ("Smoothness scale", Range(0,1)) = 1
        _BumpScale ("Normal scale", Float) = 1
        _BumpMap ("Normal map", 2D) = "bump" {}
        _EmissionColor ("Emission", Color) = (0,0,0)
        _EmissionMap ("Emission", 2D) = "white" {}
    }
    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        LOD 300

        CGPROGRAM
        #pragma surface surf GGXGlass alpha:premul fullforwardshadows
        // multi_compile: shader_feature variants without a material in the bundle would be stripped
        #pragma multi_compile __ _NORMALMAP
        #pragma multi_compile __ _SPECGLOSSMAP
        #pragma multi_compile __ _EMISSION
        #pragma target 3.0
        #include "UnityPBSLighting.cginc"
        #include "EonDiffuse.cginc"

        sampler2D _MainTex, _SpecGlossMap, _BumpMap, _EmissionMap;
        fixed4 _Color;
        half _Glossiness, _GlossMapScale, _BumpScale;
        half4 _EmissionColor;
        int _RTGlassApplied;

        // Keep in sync with DeferredShading.shader
        static const float MinRoughness = 0.045;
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

        float3 Brdf(float3 diffuse, float3 specular, float smoothness, float3 normal, float3 view, float3 toLight)
        {
            float nDotL = saturate(dot(normal, toLight));
            if (nDotL <= 0.0)
                return 0.0;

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
                float piD = a2 / max(d * d, 1e-8);
                float visibility = 0.5 / max(nDotL * sqrt(nDotV * nDotV * (1.0 - a2) + a2) + nDotV * sqrt(nDotL * nDotL * (1.0 - a2) + a2), 1e-6);
                float3 fresnel = specular + (1.0 - specular) * pow(1.0 - vDotH, 5.0);

                result += min(fresnel * (piD * visibility), MaxSpecular);
            }
            return result * nDotL;
        }

        struct Input
        {
            float2 uv_MainTex;
        };

        void surf(Input IN, inout SurfaceOutputStandardSpecular o)
        {
            fixed4 albedo = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = albedo.rgb;
            o.Alpha = albedo.a;
#ifdef _SPECGLOSSMAP
            fixed4 specGloss = tex2D(_SpecGlossMap, IN.uv_MainTex);
            o.Specular = specGloss.rgb;
            o.Smoothness = specGloss.a * _GlossMapScale;
#else
            o.Specular = _SpecColor.rgb;
            o.Smoothness = _Glossiness;
#endif
#ifdef _NORMALMAP
            o.Normal = UnpackScaleNormal(tex2D(_BumpMap, IN.uv_MainTex), _BumpScale);
#endif
#ifdef _EMISSION
            o.Emission = tex2D(_EmissionMap, IN.uv_MainTex).rgb * _EmissionColor.rgb;
#endif
        }

        half4 LightingGGXGlass(SurfaceOutputStandardSpecular s, float3 viewDir, UnityGI gi)
        {
            float3 normal = normalize(s.Normal);
            // Standard's energy conservation and premultiplied transparency: the diffuse fades with the alpha, the
            // specular doesn't
            half oneMinusReflectivity;
            half3 diffuse = EnergyConservationBetweenDiffuseAndSpecular(s.Albedo, s.Specular, oneMinusReflectivity);
            half alpha;
            diffuse = PreMultiplyAlpha(diffuse, s.Alpha, oneMinusReflectivity, alpha);

            float3 direct = gi.light.color * Brdf(diffuse, s.Specular, FilteredSmoothness(s.Smoothness, normal), normal, viewDir, gi.light.dir);
            float3 indirect = gi.indirect.diffuse * diffuse;
            if (_RTGlassApplied == 0)
            {
                // The probe's specular, Unity's split sum (as Standard's BRDF1)
                half perceptual = SmoothnessToPerceptualRoughness(s.Smoothness);
                half roughness = PerceptualRoughnessToRoughness(perceptual);
                half nDotV = saturate(abs(dot(normal, viewDir)));
                half grazing = saturate(s.Smoothness + (1 - oneMinusReflectivity));
                indirect += gi.indirect.specular * (1.0 / (roughness * roughness + 1.0)) * FresnelLerp(s.Specular, grazing, nDotV);
            }
            return half4(direct + indirect, alpha);
        }

        void LightingGGXGlass_GI(SurfaceOutputStandardSpecular s, UnityGIInput data, inout UnityGI gi)
        {
            LightingStandardSpecular_GI(s, data, gi);
        }
        ENDCG
    }
    FallBack "Transparent/VertexLit"
}
