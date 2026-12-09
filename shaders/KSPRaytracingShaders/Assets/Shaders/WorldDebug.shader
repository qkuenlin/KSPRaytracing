// Displays the output of DebugRayGen (RaytracedShadows.raytrace): what the ray tracing world contains.
// Normals are reconstructed from neighbouring hit distances (there are no closest-hit shaders, see the raytrace file).
// Modes (RaytracedShadows.WorldDebugMode):
//   0-5 Lit, Albedo, SmoothNormals, Emissive, Specular, Smoothness: the color the native plugin packed in z (RGB8, r in
//       the low byte), as is
//   6 Distance     log scale grayscale with 10x bands
//   7 SunShadow    ray traced sun visibility at the hit point
//   8 Categories   instance mask category (RaytracingScene.Mask*), lightly shaded
//   9 InstanceIds  8-bit instance hash, one color per id, lightly shaded
// Sky / misses show the GI environment (the selected GI sky, RaytracedShadows.GISky) in native mode, dark blue otherwise:
// its cube at full resolution (the probe, the captured sky), else the GI's lat-long map (Unity's ambient).
Shader "KSPRaytracing/WorldDebug"
{
    SubShader
    {
        Pass
        {
            ZTest Always Cull Off ZWrite Off

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 5.0

            #include "UnityCG.cginc"

            Texture2D<float4> _RTDebugTexture;   // x = distance, y = sun visibility, z = instance mask
            float4 _RTDebugTexture_Size;         // xy = size
            float4 _RTDebugProjection;
            float4x4 _RTDebugCameraToWorld;
            float4 _RTDebugCameraPos;
            float4 _RTShadowLightDir;
            int _RTDebugMode;
            sampler2D _RTGIEnvironment;          // lat-long, see GIDebug.shader pass 1
            float _RTDebugHasEnvironment;        // 0: none, 1: the lat-long only (Unity's ambient), 2: the cube below too
            UNITY_DECLARE_TEXCUBE(_RTDebugEnvironmentCube); // the environment's own cube, full resolution
            float _RTDebugEnvironmentCubeScale;

            float3 RayDir(int2 p)
            {
                float2 uv = (float2(p) + 0.5) / _RTDebugTexture_Size.xy;
                float2 ndc = uv * 2.0 - 1.0;
                float3 viewDir = float3((ndc.x + _RTDebugProjection.z) / _RTDebugProjection.x,
                                        (ndc.y + _RTDebugProjection.w) / _RTDebugProjection.y, -1.0);
                return normalize(mul((float3x3)_RTDebugCameraToWorld, viewDir));
            }

            bool Fetch(int2 p, out float3 pos, out float4 data)
            {
                p = clamp(p, int2(0, 0), int2(_RTDebugTexture_Size.xy) - 1);
                data = _RTDebugTexture.Load(int3(p, 0));
                pos = RayDir(p) * data.x;      // camera relative
                return data.x > 0.0;
            }

            float3 Hue(float h)
            {
                return saturate(abs(frac(h + float3(0.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0) - 1.0);
            }

            // Keep in sync with RaytracingScene.Mask* (lowest set bit wins)
            float3 CategoryColor(uint mask)
            {
                if (mask & 1u)  return float3(0.25, 0.75, 0.25);  // terrain: green
                if (mask & 2u)  return float3(0.75, 0.75, 0.75);  // parts: grey
                if (mask & 4u)  return float3(1.00, 0.55, 0.10);  // kerbals: orange
                if (mask & 8u)  return float3(0.90, 0.20, 0.90);  // IVA: magenta
                if (mask & 16u) return float3(0.25, 0.45, 1.00);  // scenery: blue
                if (mask & 32u) return float3(1.00, 0.95, 0.20);  // other: yellow
                if (mask & 64u) return float3(0.10, 0.90, 0.95);  // skinned (kerbals, hoses, flags): cyan
                if (mask & 128u) return float3(0.05, 0.10, 0.45); // water: navy
                return float3(1.0, 0.0, 0.0);                     // no bit recovered: red
            }

            float3 IdColor(uint id)
            {
                // Golden ratio hue steps so consecutive ids differ, alternate brightness for more separation
                float h = frac(id * 0.618034);
                return lerp(Hue(h), 1.0.xxx, (id & 1u) ? 0.15 : 0.45);
            }

            float4 frag (v2f_img i) : SV_Target
            {
                int2 p = int2(i.uv * _RTDebugTexture_Size.xy);

                float3 center; float4 data;
                if (!Fetch(p, center, data))
                {
                    if (_RTDebugHasEnvironment <= 0.0)
                        return float4(0.02, 0.03, 0.08, 1.0);
                    float3 dir = RayDir(p);
                    if (_RTDebugHasEnvironment > 1.5)
                    {
                        float3 sky = UNITY_SAMPLE_TEXCUBE_LOD(_RTDebugEnvironmentCube, dir, 0.0).rgb * _RTDebugEnvironmentCubeScale;
                        return float4(all(isfinite(sky)) ? max(sky, 0.0) : 0.0, 1.0);
                    }
                    float2 envUv = float2(atan2(dir.x, dir.z) / (2.0 * UNITY_PI) + 0.5, asin(clamp(dir.y, -1.0, 1.0)) / UNITY_PI + 0.5);
                    envUv.y = min(envUv.y * (8.0 / 9.0), 8.0 / 9.0 - 0.5 / 144.0); // the sharp map of GIDebug.shader pass 1's layout
                    return float4(tex2Dlod(_RTGIEnvironment, float4(envUv, 0.0, 0.0)).rgb, 1.0);
                }

                if (_RTDebugMode <= 5)
                {
                    // An exact integer below 2^24: no + 0.5 (at 2^23 and above floats are 1 apart, an odd value would
                    // round up and carry: saturated red wrapped to 0, white to black)
                    uint packed = (uint)data.z;
                    return float4(float3(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF) / 255.0, 1.0);
                }

                // Pick the neighbour closest in depth on each axis to avoid smearing normals across silhouettes
                float3 l, r, d, u; float4 dummy;
                bool hl = Fetch(p + int2(-1, 0), l, dummy);
                bool hr = Fetch(p + int2( 1, 0), r, dummy);
                bool hd = Fetch(p + int2(0, -1), d, dummy);
                bool hu = Fetch(p + int2(0,  1), u, dummy);

                float3 dx = (hr && (!hl || length(r - center) < length(center - l))) ? r - center : center - l;
                float3 dy = (hu && (!hd || length(u - center) < length(center - d))) ? u - center : center - d;

                float3 normal = normalize(cross(dy, dx));
                float3 viewDir = normalize(center);
                if (dot(normal, viewDir) > 0.0) normal = -normal;

                float distance = length(center);
                float visibility = data.y;
                uint mask = (uint)(data.z + 0.5);

                float headlight = saturate(dot(normal, -viewDir));
                float lightShading = 0.35 + 0.65 * headlight;

                float3 color;

                if (_RTDebugMode == 6)
                {
                    float logDistance = log10(max(distance, 0.01));
                    float band = frac(logDistance);               // repeats every 10x
                    color = lerp(0.15, 1.0, saturate(logDistance / 5.0)).xxx * lerp(0.75, 1.0, band);
                }
                else if (_RTDebugMode == 7)
                {
                    color = lerp(float3(0.1, 0.1, 0.3), float3(1.0, 0.95, 0.8), visibility) * lightShading;
                }
                else if (_RTDebugMode == 8)
                {
                    color = CategoryColor(mask) * lightShading;
                }
                else
                {
                    color = IdColor(mask) * lightShading;
                }

                return float4(color, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
