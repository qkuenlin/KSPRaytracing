// FSR's inputs (FsrUpscaler), at the render resolution, after the main camera rendered:
// Pass 0, its depth (_CameraDepthTexture as it is: reversed on D3D) into an RFloat texture
// Pass 1, its motion vectors (_CameraMotionVectorsTexture, UV space, current minus previous) into an RGHalf texture
// Pass 2, the final image (_MainTex, the screen: its lower left corner, _FsrCorner.xy of it) clamped to 0..1: FSR
// takes it as display referred, gamma space color. Read upright whether the camera target is stored upside down or not
// (Unity's negative _MainTex_TexelSize.y; with mods' post-processing), _FsrCorner.z flipping on top (a check)
// Passes 3 and 4, IVA: the IVA camera's depth and motion vectors where it drew (its depth not at the far plane), the
// outside's kept elsewhere
// Pass 5, the IVA camera's depth buffer (_FsrDepthSource, its target's) into an RFloat texture: its _CameraDepthTexture
// Pass 6, Scatterer's ocean surface depth (oceanGbufferDepth, after the transparent pass, while it's there) into an
// RFloat texture, far when the ocean isn't drawn this frame (_FsrOceanOn); passes 0 and 1 take the ocean's surface
// where it's in front, and the sky's motion from the camera's rotation
Shader "KSPRaytracing/FsrInputs"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;
    float4 _FsrCorner; // xy: the corner's size in UV, z: 1 flips
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
    sampler2D _CameraMotionVectorsTexture;

    // Scatterer's ocean surface (its oceanGbufferDepth, copied by pass 6 after the transparent pass; far where there's no
    // ocean, or none drawn this frame), and the main camera's matrices (GPU projections, not flipped, non-jittered):
    // world position and previous frame's, and the same without the translation, for the sky
    sampler2D _FsrOceanDepth;
    sampler2D oceanGbufferDepth;
    float _FsrOceanOn;
    float _FsrSkyMotionOn;
    float4x4 _FsrMainInverseViewProj;
    float4x4 _FsrMainPreviousViewProj;
    float4x4 _FsrSkyInverseViewProj;
    float4x4 _FsrSkyPreviousViewProj;

    bool IsFar(float depth)
    {
    #if defined(UNITY_REVERSED_Z)
        return depth <= 1e-7;
    #else
        return depth >= 1.0 - 1e-7;
    #endif
    }

    bool Nearer(float a, float b)
    {
    #if defined(UNITY_REVERSED_Z)
        return a > b;
    #else
        return a < b;
    #endif
    }

    // The scene's depth, the ocean's surface where it's in front
    float SceneDepth(float2 uv, out bool ocean)
    {
        float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
        float oceanDepth = tex2D(_FsrOceanDepth, uv).r;
        ocean = !IsFar(oceanDepth) && Nearer(oceanDepth, depth);
        return ocean ? oceanDepth : depth;
    }

    float fragDepth(v2f_img i) : SV_Target
    {
        bool ocean;
        return SceneDepth(i.uv, ocean);
    }

    // Unity's motion vectors, but for the ocean's surface (Unity's are the depth's under it: the sea floor, the sky) and
    // the sky (the far plane: the camera's rotation alone, the sky at infinity): reprojected with the camera's motion
    float2 fragMotion(v2f_img i) : SV_Target
    {
        bool ocean;
        float depth = SceneDepth(i.uv, ocean);
        float2 ndc = i.uv * 2.0 - 1.0;
        if (ocean)
        {
            float4 position = mul(_FsrMainInverseViewProj, float4(ndc, depth, 1.0));
            float4 previous = mul(_FsrMainPreviousViewProj, float4(position.xyz / position.w, 1.0));
            return i.uv - (previous.xy / previous.w * 0.5 + 0.5);
        }
        if (IsFar(depth) && _FsrSkyMotionOn > 0.5)
        {
            // A direction (w = 0): any depth along the pixel's ray
            float4 position = mul(_FsrSkyInverseViewProj, float4(ndc, 0.5, 1.0));
            float4 previous = mul(_FsrSkyPreviousViewProj, float4(position.xyz / position.w, 0.0));
            return i.uv - (previous.xy / previous.w * 0.5 + 0.5);
        }
        return tex2D(_CameraMotionVectorsTexture, i.uv).xy;
    }

    float fragOceanDepth(v2f_img i) : SV_Target
    {
    #if defined(UNITY_REVERSED_Z)
        float far = 0.0;
    #else
        float far = 1.0;
    #endif
        return _FsrOceanOn > 0.5 ? tex2D(oceanGbufferDepth, i.uv).r : far;
    }

    float4 fragColor(v2f_img i) : SV_Target
    {
        float2 uv = i.uv * _FsrCorner.xy;
        bool flipped = (_MainTex_TexelSize.y < 0) != (_FsrCorner.z > 0.5);
        if (flipped) uv.y = 1 - uv.y;
        return saturate(tex2D(_MainTex, uv));
    }

    // Where the IVA camera drew (its depth buffer cleared to the far plane elsewhere)
    void ClipIvaBackground(float2 uv)
    {
        float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
    #if defined(UNITY_REVERSED_Z)
        clip(depth - 1e-7);
    #else
        clip(1.0 - 1e-7 - depth);
    #endif
    }

    float fragIvaDepth(v2f_img i) : SV_Target
    {
        ClipIvaBackground(i.uv);
        return SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
    }

    // The IVA camera's motion vectors from its depth: to internal space, where the cockpit stays, then into the previous
    // frame's view (GPU projections, not flipped)
    float4x4 _FsrIvaInverseViewProj;
    float4x4 _FsrIvaPreviousViewProj;

    float2 fragIvaMotion(v2f_img i) : SV_Target
    {
        ClipIvaBackground(i.uv);
        float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
        float4 position = mul(_FsrIvaInverseViewProj, float4(i.uv * 2.0 - 1.0, depth, 1.0));
        float4 previous = mul(_FsrIvaPreviousViewProj, float4(position.xyz / position.w, 1.0));
        float2 previousUv = previous.xy / previous.w * 0.5 + 0.5;
        return i.uv - previousUv; // Unity's convention: current minus previous, in UV
    }

    UNITY_DECLARE_DEPTH_TEXTURE(_FsrDepthSource); // sampled as _CameraDepthTexture is (same orientation)

    float fragCopyDepth(v2f_img i) : SV_Target
    {
        return SAMPLE_DEPTH_TEXTURE(_FsrDepthSource, i.uv);
    }
    ENDCG

    SubShader
    {
        ZTest Always Cull Off ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragDepth
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragMotion
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragColor
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragIvaDepth
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragIvaMotion
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragCopyDepth
            #pragma target 5.0
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragOceanDepth
            #pragma target 5.0
            ENDCG
        }
    }
}
