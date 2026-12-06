// GI debug view (RaytracedShadows.GIDebugView, native mode).
// Pass 0: displays the output of IndirectRays.hlsl: rgb = the radiance of one cosine distributed ray from each pixel,
//         w = 0 on sky (dark blue, or left as is with _RTGIOverlay: the IVA camera over the flight camera's view), times
//         the exposure.
// Pass 1: the environment for the rays that miss: a cubemap (reflection probe) to a lat-long map,
//         u = atan2(x, z) / 2pi + 0.5, v = asin(y) / pi + 0.5. Keep in sync with IndirectRays.hlsl SampleEnvironment.
// Pass 2: the same lat-long map from Unity's ambient (RenderSettings.ambientProbe, L2 spherical harmonics), as the
//         game's diffuse ambient (ShadeSH9, in gamma space like KSP).
Shader "KSPRaytracing/GIDebug"
{
    SubShader
    {
        ZTest Always Cull Off ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0

            #include "UnityCG.cginc"

            Texture2D<float4> _RTGITexture;
            float _RTGIExposure;
            float _RTGIOverlay;

            float4 frag (v2f_img i) : SV_Target
            {
                uint width, height;
                _RTGITexture.GetDimensions(width, height);
                int2 p = clamp(int2(i.uv * float2(width, height)), int2(0, 0), int2(width, height) - 1);
                float4 data = _RTGITexture.Load(int3(p, 0));
                if (data.w <= 0.0)
                {
                    if (_RTGIOverlay > 0.5) discard;
                    return float4(0.02, 0.03, 0.08, 1.0);
                }
                return float4(data.rgb * _RTGIExposure, 1.0);
            }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0

            #include "UnityCG.cginc"

            UNITY_DECLARE_TEXCUBE(_RTGIEnvironmentCube);
            float _RTGIEnvironmentMip;
            float _RTGIEnvironmentScale;

            float4 frag (v2f_img i) : SV_Target
            {
                float phi = (i.uv.x - 0.5) * 2.0 * UNITY_PI;
                float elevation = (i.uv.y - 0.5) * UNITY_PI;
                float3 direction = float3(cos(elevation) * sin(phi), sin(elevation), cos(elevation) * cos(phi));
                float3 color = UNITY_SAMPLE_TEXCUBE_LOD(_RTGIEnvironmentCube, direction, _RTGIEnvironmentMip).rgb * _RTGIEnvironmentScale;
                return float4(all(isfinite(color)) ? max(color, 0.0) : 0.0, 1.0);
            }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0

            #include "UnityCG.cginc"

            // unity_SHAr..unity_SHC layout, from RaytracedShadows.SetAmbientSH
            float4 _RTGISHAr, _RTGISHAg, _RTGISHAb, _RTGISHBr, _RTGISHBg, _RTGISHBb, _RTGISHC;

            float4 frag (v2f_img i) : SV_Target
            {
                float phi = (i.uv.x - 0.5) * 2.0 * UNITY_PI;
                float elevation = (i.uv.y - 0.5) * UNITY_PI;
                float4 n = float4(cos(elevation) * sin(phi), sin(elevation), cos(elevation) * cos(phi), 1.0);

                float3 color = float3(dot(_RTGISHAr, n), dot(_RTGISHAg, n), dot(_RTGISHAb, n));
                float4 vB = n.xyzz * n.yzzx;
                color += float3(dot(_RTGISHBr, vB), dot(_RTGISHBg, vB), dot(_RTGISHBb, vB));
                color += _RTGISHC.rgb * (n.x * n.x - n.y * n.y);
                color = max(color, 0.0);
            #ifdef UNITY_COLORSPACE_GAMMA
                color = LinearToGammaSpace(color);
            #endif
                return float4(color, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
