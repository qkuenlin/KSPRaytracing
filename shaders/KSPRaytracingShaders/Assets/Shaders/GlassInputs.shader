// RT glass reflections' G-buffer (RaytracingCamera.RecordGlass): the glass renderers drawn with their own mesh, MRT
//   SV_Target0  ray tracing world position (_RTGlassSpaceToWorld * world: internal space to world for the IVA camera),
//               w = linear view depth (> 0 on glass, 0 cleared)
//   SV_Target1  ray tracing world normal, flipped to face the camera, w = 1 (0 cleared)
// Its own depth buffer keeps the nearest glass; glass behind the opaque scene (the camera's depth texture) is clipped.
// Pass 1, Scatterer's ocean (RaytracingCamera.OceanReflections, drawn first, a full screen triangle): from Scatterer's
// ocean G-buffer (made for Deferred's SSR, the camera's size: oceanGbufferDepth, the device depth, cleared to the far
// plane; oceanGbufferNormalsAndSigma, its waves' world normal x, y in rg, the slope variance in b (times _VarianceMax.x),
// the sign of z in a), with its own depth; the normal w = 2 + the slope variance marks the water (GlassComposite.shader's
// mean Fresnel).
// Matrices from the command buffer: the camera's GPU view-projection for rendering into a texture (Unity's convention,
// as the blits), and the GL one for the depth texture's uv.
Shader "KSPRaytracing/GlassInputs"
{
    SubShader
    {
        Pass
        {
            ZTest LEqual ZWrite On Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4x4 _RTGlassGpuViewProj;  // GL.GetGPUProjectionMatrix(projection, true) * worldToCamera
            float4x4 _RTGlassViewProj;     // projection * worldToCamera (GL convention)
            float4x4 _RTGlassSpaceToWorld; // the camera's space to the ray tracing world
            float4 _RTGlassCameraPos;      // ray tracing world

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;   // the camera's space (Unity's world)
                float3 normal : TEXCOORD1;  // the camera's space
                float4 glClip : TEXCOORD2;
            };

            v2f vert(appdata_base v)
            {
                v2f o;
                float4 world = mul(unity_ObjectToWorld, v.vertex);
                o.pos = mul(_RTGlassGpuViewProj, world);
                o.world = world.xyz;
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.glClip = mul(_RTGlassViewProj, world);
                return o;
            }

            struct Targets
            {
                float4 position : SV_Target0;
                float4 normal : SV_Target1;
            };

            Targets frag(v2f i)
            {
                // Behind the opaque scene: clipped (the sky's depth is far beyond anything)
                float eyeDepth = i.glClip.w;
                float2 uv = i.glClip.xy / i.glClip.w * 0.5 + 0.5;
                float sceneDepth = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
                clip(sceneDepth * 1.001 + 0.002 - eyeDepth);

                float3 position = mul(_RTGlassSpaceToWorld, float4(i.world, 1.0)).xyz;
                float3 normal = normalize(mul((float3x3)_RTGlassSpaceToWorld, normalize(i.normal)));
                if (dot(normal, _RTGlassCameraPos.xyz - position) < 0.0)
                    normal = -normal;

                Targets o;
                o.position = float4(position, max(eyeDepth, 1e-4));
                o.normal = float4(normal, 1.0);
                return o;
            }
            ENDCG
        }
        // Pass 1: Scatterer's ocean
        Pass
        {
            ZTest Always ZWrite On Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            #include "RTRange.cginc"

            sampler2D oceanGbufferDepth;
            sampler2D oceanGbufferNormalsAndSigma;
            int ScattererOceanActiveOnCurrentCamera;
            float2 _VarianceMax; // Scatterer's (global), the slope variance's scale

            float4x4 _RTGlassGpuViewProj;
            float4x4 _RTGlassGpuInvViewProj;
            float4x4 _RTGlassViewProj;
            float4x4 _RTGlassSpaceToWorld;
            float4 _RTGlassSize;          // the targets' width, height
            float4 _RTOceanCameraWorld;   // the camera's position (Unity's world)
            float4 _RTOceanCameraForward;
            float4 _RTOceanPlanetCenter;  // the ocean's body (Unity's world)

            float4 vert(uint id : SV_VertexID) : SV_POSITION
            {
                float2 p = float2((id << 1) & 2, id & 2);
                return float4(p * 2.0 - 1.0, 0.5, 1.0);
            }

            struct Targets
            {
                float4 position : SV_Target0;
                float4 normal : SV_Target1;
                float depth : SV_Depth;
            };

            Targets frag(float4 pixel : SV_POSITION)
            {
                if (ScattererOceanActiveOnCurrentCamera == 0)
                    discard;

                // The pixel's view ray, through the matrix the glass is drawn with (D3D: y down in pixels)
                float2 ndc = float2(pixel.x / _RTGlassSize.x * 2.0 - 1.0, 1.0 - pixel.y / _RTGlassSize.y * 2.0);
                float4 farPoint = mul(_RTGlassGpuInvViewProj, float4(ndc, 0.5, 1.0));
                float3 onRay = farPoint.xyz / farPoint.w;
                float3 dir = normalize(onRay - _RTOceanCameraWorld.xyz);
                float4 glClip = mul(_RTGlassViewProj, float4(onRay, 1.0));
                float2 uv = glClip.xy / glClip.w * 0.5 + 0.5;

                float oceanDepth = tex2Dlod(oceanGbufferDepth, float4(uv, 0.0, 0.0)).r;
#if defined(UNITY_REVERSED_Z)
                if (oceanDepth <= 0.0)
#else
                if (oceanDepth >= 1.0)
#endif
                    discard;
                float eyeDepth = LinearEyeDepth(oceanDepth);
                if (RTRangeWeight(eyeDepth) <= 0.0)
                    discard; // beyond the RT world's range: Scatterer's own reflections
                float3 world = _RTOceanCameraWorld.xyz + dir * (eyeDepth / max(dot(dir, _RTOceanCameraForward.xyz), 1e-4));

                float4 packed = tex2Dlod(oceanGbufferNormalsAndSigma, float4(uv, 0.0, 0.0));
                float3 normal;
                normal.xy = packed.xy * 2.0 - 1.0;
                normal.z = sqrt(saturate(1.0 - dot(normal.xy, normal.xy)));
                normal.z = packed.w > 0.0 ? normal.z : -normal.z;
                normal = normalize(normal);

                // Mirror rays kept on the camera's side of the water (Deferred's SSR does the same above it): a wave
                // facing away, or a grazing reflection through the surface, gets the normal of the nearest reflection
                // just off it. From under the water, its underside: the normal and "up" flipped (the rays go down).
                float3 up = normalize(world - _RTOceanPlanetCenter.xyz);
                if (dot(_RTOceanCameraWorld.xyz - world, up) < 0.0)
                {
                    up = -up;
                    normal = -normal;
                }
                float3 r = reflect(dir, normal);
                const float minUp = 0.02;
                if (dot(normal, -dir) <= 0.0 || dot(r, up) < minUp)
                {
                    r = normalize(r - up * (dot(r, up) - minUp));
                    normal = normalize(r - dir);
                }

                Targets o;
                o.position = float4(mul(_RTGlassSpaceToWorld, float4(world, 1.0)).xyz, max(eyeDepth, 1e-4));
                float sigmaSq = saturate(packed.z * _VarianceMax.x);
                o.normal = float4(normalize(mul((float3x3)_RTGlassSpaceToWorld, normal)), 2.0 + min(sigmaSq, 0.99));
                float4 clip = mul(_RTGlassGpuViewProj, float4(world, 1.0));
                o.depth = clip.z / clip.w;
                return o;
            }
            ENDCG
        }
    }
}
