// RT glass reflections over the image (RaytracedShadows.RecordGlass, after the transparent pass): the mirrored radiance
// (IndirectRays.hlsl MIRROR, w = 1 on glass; traced at RaytracedShadows.GlassResolution, upsampled here) times Schlick's Fresnel from the glass G-buffer's normal and view, added.
// The water (Scatterer's ocean, normal w = 2 + its slope variance) replaces that share of Scatterer's ocean instead (its
// shading already holds a reflected sky): Bruneton's mean Fresnel over the waves' slopes (as Scatterer's ocean, from
// the view's angle to the sea level's up), the output's alpha (Blend One OneMinusSrcAlpha); the glass is added (alpha 0).
Shader "KSPRaytracing/GlassComposite"
{
    SubShader
    {
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            Blend One OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _RTGlassOutput;
            sampler2D _RTGlassPositions;
            sampler2D _RTGlassNormals;
            float4 _RTGlassCameraPos;   // ray tracing world
            float _RTGlassReflectance;  // at normal incidence
            float _RTWaterReflectance;
            float4 _RTOceanPlanetCenter; // the ocean's body (world)
            #include "RTRange.cginc" // faded out towards the RT world's range

            // Bruneton, "Real-time realistic ocean lighting using seamless transitions from geometry to BRDF": the
            // Fresnel factor averaged over the slopes' distribution (as Scatterer's ocean)
            float MeanFresnel(float cosThetaV, float sigmaV)
            {
                return pow(1.0 - cosThetaV, 5.0 * exp(-2.69 * sigmaV)) / (1.0 + 22.7 * pow(sigmaV, 1.5));
            }

            float4 frag(v2f_img i) : SV_Target
            {
                // Bilinear (traced at a lower resolution: RaytracedShadows.GlassResolution), weighted by the glass'
                // coverage (w = 1 traced on glass, 0 elsewhere): the edges keep the glass' own radiance
                float4 reflection = tex2D(_RTGlassOutput, i.uv);
                float4 normal = tex2D(_RTGlassNormals, i.uv);
                if (reflection.w <= 1e-3 || normal.w <= 0.0)
                    return 0.0;
                reflection.rgb /= reflection.w;

                float4 positionDepth = tex2D(_RTGlassPositions, i.uv); // w: eye depth
                float3 position = positionDepth.xyz;
                float range = RTRangeWeight(positionDepth.w);
                if (range <= 0.0)
                    return 0.0;
                float3 view = normalize(_RTGlassCameraPos.xyz - position);
                if (normal.w > 1.5)
                {
                    float3 up = normalize(position - _RTOceanPlanetCenter.xyz);
                    float sigmaV = sqrt(max(normal.w - 2.0, 0.0));
                    float mean = MeanFresnel(abs(dot(view, up)), sigmaV); // from under the water too (its underside)
                    float water = saturate(_RTWaterReflectance + (1.0 - _RTWaterReflectance) * mean);
                    water *= range;
                    return float4(max(reflection.rgb, 0.0) * water, water);
                }
                float nDotV = saturate(dot(normalize(normal.xyz), view));
                float fresnel = _RTGlassReflectance + (1.0 - _RTGlassReflectance) * pow(1.0 - nDotV, 5.0);
                return float4(max(reflection.rgb, 0.0) * fresnel * range, 0.0);
            }
            ENDCG
        }
    }
}
