// GI debug view (RaytracedShadows.GIDebugView, native mode).
// Pass 0: displays the output of IndirectRays.hlsl: rgb = the radiance of one cosine distributed ray from each pixel,
//         w = 0 on sky (dark blue, or left as is with _RTGIOverlay: the IVA camera over the flight camera's view), times
//         the exposure.
// Pass 1: the environment for the rays that miss: a cubemap (reflection probe) to lat-long maps,
//         u = atan2(x, z) / 2pi + 0.5, v = asin(y) / pi + 0.5, laid out as (keep in sync with IndirectRays.hlsl's
//         Environment*, WorldDebug.shader): the rays' map (_RTGIEnvironmentMip) over v in [0, 8/9), then 8 tiles over
//         [8/9, 1), each 1/8 of the width: tile k = the cube's mip k + _RTGIEnvironmentTileMipOffset (at most
//         _RTGIEnvironmentMaxMip), Unity's prefiltered levels for the rays' hits (roughness to mip as Unity's
//         perceptualRoughnessToMipmapLevel, 6 steps).
// Pass 2: the same lat-long maps (and layout) from Unity's ambient (RenderSettings.ambientProbe, L2 spherical harmonics), as the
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
            float _RTGIEnvironmentTileMipOffset;
            float _RTGIEnvironmentMaxMip;

            // The layout: the map's own uv in the sharp map or in a tile (tile -1: the sharp map)
            float2 EnvironmentRegion(float2 uv, out float tile)
            {
                const float sharp = 8.0 / 9.0;
                if (uv.y < sharp) { tile = -1.0; return float2(uv.x, uv.y / sharp); }
                tile = min(floor(uv.x * 8.0), 7.0);
                return float2(uv.x * 8.0 - tile, (uv.y - sharp) / (1.0 - sharp));
            }

            float4 frag (v2f_img i) : SV_Target
            {
                float tile;
                float2 uv = EnvironmentRegion(i.uv, tile);
                float mip = tile < 0.0 ? _RTGIEnvironmentMip : min(tile + _RTGIEnvironmentTileMipOffset, _RTGIEnvironmentMaxMip);
                float phi = (uv.x - 0.5) * 2.0 * UNITY_PI;
                float elevation = (uv.y - 0.5) * UNITY_PI;
                float3 direction = float3(cos(elevation) * sin(phi), sin(elevation), cos(elevation) * cos(phi));
                float3 color = UNITY_SAMPLE_TEXCUBE_LOD(_RTGIEnvironmentCube, direction, mip).rgb * _RTGIEnvironmentScale;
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
                // The layout as pass 1: every tile the same (the spherical harmonics are already smooth)
                const float sharp = 8.0 / 9.0;
                float2 uv = i.uv.y < sharp ? float2(i.uv.x, i.uv.y / sharp)
                                           : float2(frac(i.uv.x * 8.0), (i.uv.y - sharp) / (1.0 - sharp));
                float phi = (uv.x - 0.5) * 2.0 * UNITY_PI;
                float elevation = (uv.y - 0.5) * UNITY_PI;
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
