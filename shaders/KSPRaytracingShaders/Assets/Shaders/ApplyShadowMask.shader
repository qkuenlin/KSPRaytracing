// Writes the ray traced shadow mask into the sun's screen-space shadow mask (blit at LightEvent.AfterScreenspaceMask,
// see ShadowMaskInjector.cs). Leaves the mask untouched for cameras without ray traced shadows (_KSPRT_MaskActive = 0).
// Fades back to the cascades towards the RT world's range (RTRange.cginc).
Shader "KSPRaytracing/ApplyShadowMask"
{
    CGINCLUDE
    #include "UnityCG.cginc"
    #include "RTRange.cginc"

    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    sampler2D _KSPRT_ShadowMask;   // 1 = lit, 0 = shadowed
    float _KSPRT_MaskActive;

    float4 frag (v2f_img i) : SV_Target
    {
        if (_KSPRT_MaskActive < 0.5) discard;

        float shadow = tex2Dlod(_KSPRT_ShadowMask, float4(i.uv, 0.0, 0.0)).r;
        float weight = RTRangeWeight(LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv)));
        return float4(shadow.xxx, weight); // alpha: the blend with the cascades
    }

    // Pass 1: the cascades where the RT shadows fade out (lit: the min keeps the cascades)
    float4 fragMin (v2f_img i) : SV_Target
    {
        float4 rt = frag(i);
        return lerp(1.0, rt.r, rt.a).xxxx;
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: replace the shadow cascades
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            ENDCG
        }

        // Pass 1: keep the darker of the cascades and the ray traced shadows
        Pass
        {
            BlendOp Min
            Blend One One

            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragMin
            ENDCG
        }
    }
    Fallback Off
}
