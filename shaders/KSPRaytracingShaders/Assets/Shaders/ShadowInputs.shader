// Pass 0, ray origins for the shadow rays: world position reconstructed from the camera depth, pushed along the
// surface normal and towards the light to avoid self-intersection, w = linear view depth (0 on sky).
// Pass 1, guides for the native passes (NRD, RTGI, RT reflections): world space normal, w = 1 + smoothness (0 on sky;
// smoothness from the gbuffer in deferred rendering, 0 in forward).
// Normals come from the gbuffer in deferred rendering (rotated from the camera's space: internal space for the IVA
// camera), and are reconstructed from neighbouring depths in forward.
Shader "KSPRaytracing/ShadowInputs"
{
    CGINCLUDE
            #include "UnityCG.cginc"
            #include "SmoothnessRemap.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4 _CameraDepthTexture_TexelSize;
            sampler2D _CameraGBufferTexture0;
            sampler2D _CameraGBufferTexture1;
            sampler2D _CameraGBufferTexture2;

            float4x4 _RTShadowProjection;     // camera.projectionMatrix (non-GPU convention)
            float4x4 _RTShadowCameraToWorld;  // camera.cameraToWorldMatrix
            float4 _RTShadowLightDir;         // towards the light
            float4 _RTShadowBias;             // x = constant normal bias, y = normal bias per meter of depth, z = light bias per meter of depth
            float _RTShadowUseGBufferNormals; // 1 in deferred, 0 in forward
            float4x4 _RTShadowNormalToWorld;  // the gbuffer's space to world (identity, or internal space to world)

            bool IsSky(float zdepth)
            {
#if defined(UNITY_REVERSED_Z)
                return zdepth <= 0.0;
#else
                return zdepth >= 1.0;
#endif
            }

            // View space position from linear depth (more precise than an inverse view-projection with KSP's huge far plane)
            float3 ViewPos(float2 uv, out float eyeDepth, out bool sky)
            {
                float zdepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                sky = IsSky(zdepth);
                eyeDepth = LinearEyeDepth(zdepth);

                float2 ndc = uv * 2.0 - 1.0;
                float3 viewPos;
                viewPos.x = (ndc.x + _RTShadowProjection[0][2]) * eyeDepth / _RTShadowProjection[0][0];
                viewPos.y = (ndc.y + _RTShadowProjection[1][2]) * eyeDepth / _RTShadowProjection[1][1];
                viewPos.z = -eyeDepth;
                return viewPos;
            }

            // World space normal from neighbouring depths, picking the neighbour closest in depth on each axis
            // to avoid smearing normals across silhouettes
            float3 NormalFromDepth(float2 uv, float3 center)
            {
                float2 texel = _CameraDepthTexture_TexelSize.xy;
                float d; bool s;

                float3 l = ViewPos(uv - float2(texel.x, 0), d, s);
                float3 r = ViewPos(uv + float2(texel.x, 0), d, s);
                float3 b = ViewPos(uv - float2(0, texel.y), d, s);
                float3 t = ViewPos(uv + float2(0, texel.y), d, s);

                float3 dx = abs(r.z - center.z) < abs(center.z - l.z) ? r - center : center - l;
                float3 dy = abs(t.z - center.z) < abs(center.z - b.z) ? t - center : center - b;

                float3 viewNormal = normalize(cross(dx, dy));
                if (dot(viewNormal, center) > 0.0) viewNormal = -viewNormal; // face the camera

                return normalize(mul((float3x3)_RTShadowCameraToWorld, viewNormal));
            }

            float3 SurfaceNormal(float2 uv, float3 viewPos)
            {
                return _RTShadowUseGBufferNormals > 0.5
                    ? normalize(mul((float3x3)_RTShadowNormalToWorld, tex2D(_CameraGBufferTexture2, uv).xyz * 2.0 - 1.0))
                    : NormalFromDepth(uv, viewPos);
            }

            float4 frag (v2f_img i) : SV_Target
            {
                float2 uv = i.uv;

                float eyeDepth; bool sky;
                float3 viewPos = ViewPos(uv, eyeDepth, sky);
                if (sky) return 0.0;

                float3 worldPos = mul(_RTShadowCameraToWorld, float4(viewPos, 1.0)).xyz;
                float3 normal = SurfaceNormal(uv, viewPos);

                float normalBias = _RTShadowBias.x + _RTShadowBias.y * eyeDepth;
                float lightBias = _RTShadowBias.z * eyeDepth;

                worldPos += normal * normalBias + _RTShadowLightDir.xyz * lightBias;

                return float4(worldPos, eyeDepth);
            }

            float4 fragGuide (v2f_img i) : SV_Target
            {
                float eyeDepth; bool sky;
                float3 viewPos = ViewPos(i.uv, eyeDepth, sky);
                if (sky) return 0.0;

                float smoothness = _RTShadowUseGBufferNormals > 0.5
                    ? RemapSmoothness(tex2D(_CameraGBufferTexture1, i.uv).a, tex2D(_CameraGBufferTexture0, i.uv).rgb) : 0.0;
                return float4(SurfaceNormal(i.uv, viewPos), 1.0 + smoothness);
            }
    ENDCG

    SubShader
    {
        // Pass 0: ray origins (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0
            ENDCG
        }

        // Pass 1: denoiser guides (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragGuide
            #pragma target 5.0
            ENDCG
        }
    }
    Fallback Off
}
