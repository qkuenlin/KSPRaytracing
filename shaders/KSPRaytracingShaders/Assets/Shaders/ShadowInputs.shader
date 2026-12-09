// Pass 0, ray origins for the shadow rays: world position reconstructed from the camera depth, pushed along the
// surface normal and towards the light to avoid self-intersection, w = linear view depth (0 on sky). Near the shadow
// terminator of coarse curved meshes also lifted off the flat triangle (TerminatorLift below).
// Pass 1, guides for the native passes (NRD, RTGI, RT reflections): world space normal, w = 1 + smoothness (0 on sky;
// smoothness from the gbuffer in deferred rendering, 0 in forward).
// Pass 2, the IVA camera's coverage (RaytracedShadows.MaskBehindIVA): 1 where the cockpit covers the pixel and every
// pixel within _RTIVAMaskErode of it (a margin for the head moving: read by the flight cameras the next frame), else 0.
// The flight cameras read it as sky (_RTIVAMaskOn): no shadow, GI or reflection rays, skipped by the denoisers.
// Pass 3, pass 2's debug view (RaytracedShadows.ShowIVAMask), over the IVA camera's image: red where the outside isn't
// traced, yellow on the cockpit's margin (the outside traced behind it), the windows untinted.
// Pass 4, the ground mask (SmoothnessRemap.cginc's ground curve): 1 where the stencil holds Deferred's terrain shaders'
// value (2, in its low bits), drawn into a cleared mask with the camera's depth-stencil bound (deferred only).
// Pass 5, pass 4's debug view (RaytracedShadows.ShowGroundMask): the ground tinted green.
// Normals come from the gbuffer in deferred rendering (rotated from the camera's space: internal space for the IVA
// camera), and are reconstructed from neighbouring depths in forward.
Shader "KSPRaytracing/ShadowInputs"
{
    CGINCLUDE
            #include "UnityCG.cginc"
            #include "SmoothnessRemap.cginc"
            #include "RTRange.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4 _CameraDepthTexture_TexelSize;
            sampler2D _CameraGBufferTexture0;
            sampler2D _CameraGBufferTexture1;
            sampler2D _CameraGBufferTexture2;

            float4x4 _RTShadowProjection;     // camera.projectionMatrix (non-GPU convention)
            float4x4 _RTShadowCameraToWorld;  // camera.cameraToWorldMatrix
            float4 _RTShadowLightDir;         // towards the light
            float4 _RTShadowBias;             // x = constant normal bias, y = normal bias per meter of depth, z = light bias per meter of depth,
                                              // w = terminator lift (meters, TerminatorLift)
            float _RTShadowUseGBufferNormals; // 1 in deferred, 0 in forward
            float4x4 _RTShadowNormalToWorld;  // the gbuffer's space to world (identity, or internal space to world)
            sampler2D _RTIVAMask;             // pass 2's output, the previous frame's
            float _RTIVAMaskOn;               // 1: covered pixels read as sky (the flight cameras in IVA)
            float _RTIVAMaskErode;            // pass 2's margin, pixels
            float4x4 _RTIVAMaskReproject;     // this camera's space (directions) to the IVA camera's clip space when it
                                              // made the mask: the head turned since is followed, the margin is for its moves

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
                eyeDepth = LinearEyeDepth(zdepth);

                float2 ndc = uv * 2.0 - 1.0;
                float3 viewPos;
                viewPos.x = (ndc.x + _RTShadowProjection[0][2]) * eyeDepth / _RTShadowProjection[0][0];
                viewPos.y = (ndc.y + _RTShadowProjection[1][2]) * eyeDepth / _RTShadowProjection[1][1];
                viewPos.z = -eyeDepth;

                sky = IsSky(zdepth) || RTRangeWeight(eyeDepth) <= 0.0; // beyond the RT world's range: not traced
                if (!sky && _RTIVAMaskOn > 0.5)
                {
                    // The previous frame's mask where this pixel's direction was then (off it: not covered)
                    float4 clip = mul(_RTIVAMaskReproject, float4(viewPos, 0.0));
                    float2 maskUv = clip.xy / clip.w * 0.5 + 0.5;
                    sky = clip.w > 0.0 && all(maskUv >= 0.0) && all(maskUv <= 1.0) && tex2Dlod(_RTIVAMask, float4(maskUv, 0.0, 0.0)).r > 0.5;
                }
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

                float3 c = cross(dx, dy);
                float lengthSq = dot(c, c);
                // Degenerate (equal depths around): facing the camera, never NaN
                float3 viewNormal = lengthSq > 1e-20 && lengthSq < 1e30 ? c * rsqrt(lengthSq) : -normalize(center);
                if (dot(viewNormal, center) > 0.0) viewNormal = -viewNormal; // face the camera

                return normalize(mul((float3x3)_RTShadowCameraToWorld, viewNormal));
            }

            // The G-buffer's normal, or the depth's where it has none: forward drawn objects (the VAB's interior) leave the
            // cleared G-buffer, rgb 0, which decodes to a constant (-1, -1, -1) normal (SIGMA's facing test then shadowed
            // the whole VAB, the GI's and reflections' rays went down through its floor to the grass). No unit normal
            // encodes to rgb 0 (Covered's test).
            float3 SurfaceNormal(float2 uv, float3 viewPos)
            {
                float3 encoded = tex2D(_CameraGBufferTexture2, uv).xyz;
                if (_RTShadowUseGBufferNormals > 0.5 && dot(encoded, 1.0) > 0.01)
                {
                    float3 n = mul((float3x3)_RTShadowNormalToWorld, encoded * 2.0 - 1.0);
                    float lengthSq = dot(n, n);
                    if (lengthSq > 1e-4 && lengthSq < 1e4)
                        return n * rsqrt(lengthSq);
                }
                return NormalFromDepth(uv, viewPos);
            }

            // The shadow terminator of coarse curved meshes (KSP's low poly parts, smooth normals): near it the smooth normal
            // still faces the sun, so Unity lights the pixel, while its flat triangle already faces away, and the shadow ray
            // leaving the triangle goes into the mesh (or what's under it: a panel over a body): shadows in the shape of the
            // facets. Lifted from the triangle toward the smooth surface its normals describe (Hanika 2021, "Hacking the
            // shadow terminator"): a convex mesh lies under that surface's tangent planes, so the ray leaves it. Without the
            // triangle's vertices here, its flat normal comes from the depth and the lift is the angle between the two
            // normals times _RTShadowBias.w (meters, about a facet's half width: the smooth surface's height over the
            // triangle grows with both), only where the facet turns from the sun (elsewhere nothing to fix, contact shadows
            // kept). Forward (depth normals for both): no lift.
            float TerminatorLift(float2 uv, float3 viewPos, float3 normal)
            {
                if (_RTShadowBias.w <= 0.0 || _RTShadowUseGBufferNormals < 0.5)
                    return 0.0;
                float3 flat = NormalFromDepth(uv, viewPos);
                float3 light = _RTShadowLightDir.xyz;
                float smoothNoL = dot(normal, light);
                if (smoothNoL <= 0.0) // facing away anyway: shadowed (ShadowRays.hlsl's guide test)
                    return 0.0;
                float sinAngle = length(cross(normal, flat));
                // Only right at the terminator: the facet barely lit to facing away (where it's lit, nothing to fix, and
                // a lift would start the rays past thin occluders close to the surface)
                float terminator = saturate((0.05 - dot(flat, light)) / 0.1);
                // Only curvature's small mismatch (half a facet's angle, under ~10 degrees on KSP's parts): bevels, hard
                // edges, normal maps and the depth normal's errors at silhouettes differ more, lifting them dropped the
                // shadows of thin surfaces
                float curvature = 1.0 - smoothstep(0.15, 0.3, sinAngle);
                return _RTShadowBias.w * sinAngle * terminator * curvature;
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
                normalBias += TerminatorLift(uv, viewPos, normal);

                worldPos += normal * normalBias + _RTShadowLightDir.xyz * lightBias;

                return float4(worldPos, eyeDepth);
            }

            float4 fragGuide (v2f_img i) : SV_Target
            {
                float eyeDepth; bool sky;
                float3 viewPos = ViewPos(i.uv, eyeDepth, sky);
                if (sky) return 0.0;

                float smoothness = _RTShadowUseGBufferNormals > 0.5
                    ? RemapSmoothness(tex2D(_CameraGBufferTexture1, i.uv).a, tex2D(_CameraGBufferTexture0, i.uv).rgb, i.uv) : 0.0;
                return float4(SurfaceNormal(i.uv, viewPos), 1.0 + smoothness);
            }

            // The cockpit drawn at uv: its depth, and in deferred its G-buffer too (glass and other forward objects reach the
            // depth texture through their shadow caster pass while the outside shows through them: not covered)
            bool Covered(float2 uv)
            {
                if (IsSky(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv)))
                    return false;
                return _RTShadowUseGBufferNormals < 0.5 || dot(tex2Dlod(_CameraGBufferTexture2, float4(uv, 0.0, 0.0)).rgb, 1.0) > 0.01;
            }

            float fragCoverage (v2f_img i) : SV_Target
            {
                float2 texel = _CameraDepthTexture_TexelSize.xy * _RTIVAMaskErode;
                if (!Covered(i.uv))
                    return 0.0;
                [unroll]
                for (int k = 0; k < 8; k++)
                {
                    float angle = k * (UNITY_PI / 4.0);
                    for (int r = 1; r <= 2; r++)
                    {
                        float2 uv = saturate(i.uv + float2(cos(angle), sin(angle)) * texel * (r * 0.5));
                        if (!Covered(uv))
                            return 0.0;
                    }
                }
                return 1.0;
            }

            float4 fragCoverageDebug (v2f_img i) : SV_Target
            {
                if (tex2D(_RTIVAMask, i.uv).r > 0.5)
                    return float4(1.0, 0.0, 0.0, 0.4);
                if (Covered(i.uv))
                    return float4(1.0, 0.9, 0.0, 0.4);
                return 0.0;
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

        // Pass 2: the IVA camera's coverage (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragCoverage
            #pragma target 5.0
            ENDCG
        }

        // Pass 3: pass 2's debug view (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragCoverageDebug
            #pragma target 5.0
            ENDCG
        }

        // Pass 4: the ground mask (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off
            Stencil
            {
                Ref 2
                ReadMask 3
                Comp Equal
            }

            CGPROGRAM
            #pragma vertex vertFullScreen
            #pragma fragment fragGround
            #pragma target 5.0

            // One triangle over the screen (DrawProcedural, 3 vertices)
            float4 vertFullScreen(uint id : SV_VertexID) : SV_POSITION
            {
                float2 uv = float2((id << 1) & 2, id & 2);
                return float4(uv * 2.0 - 1.0, 0.5, 1.0);
            }

            float fragGround() : SV_Target
            {
                return 1.0;
            }
            ENDCG
        }

        // Pass 5: pass 4's debug view (see the top)
        Pass
        {
            ZTest Always Cull Off ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragGroundDebug
            #pragma target 5.0

            float4 fragGroundDebug(v2f_img i) : SV_Target
            {
                return tex2D(_RTGroundMask, i.uv).r > 0.5 ? float4(0.0, 1.0, 0.0, 0.4) : 0.0;
            }
            ENDCG
        }
    }
    Fallback Off
}
