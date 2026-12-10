// FSR's inputs (FsrUpscaler), at the render resolution, after the main camera rendered:
// Pass 0, its depth (_CameraDepthTexture as it is: reversed on D3D) into an RFloat texture
// Pass 1, its motion vectors (_CameraMotionVectorsTexture, UV space, current minus previous) into an RGHalf texture
// Pass 2, the final image (_MainTex, the screen: its lower left corner, _FsrCorner.xy of it) clamped to 0..1: FSR
// takes it as display referred, gamma space color. Read upright whether the camera target is stored upside down or not
// (Unity's negative _MainTex_TexelSize.y; with mods' post-processing), _FsrCorner.z flipping on top (a check)
// Passes 3 and 4, IVA: the IVA camera's depth and motion vectors where it drew (its depth not at the far plane), the
// outside's kept elsewhere
// Pass 5, the IVA camera's depth buffer (_FsrDepthSource, its target's) into an RFloat texture: its _CameraDepthTexture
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

    float fragDepth(v2f_img i) : SV_Target
    {
        return SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv);
    }

    float2 fragMotion(v2f_img i) : SV_Target
    {
        return tex2D(_CameraMotionVectorsTexture, i.uv).xy;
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
    }
}
