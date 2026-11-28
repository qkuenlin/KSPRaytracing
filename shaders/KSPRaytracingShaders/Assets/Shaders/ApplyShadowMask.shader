// Writes the ray traced shadow mask into the sun's screen-space shadow mask (blit at LightEvent.AfterScreenspaceMask,
// see ShadowMaskInjector.cs). Leaves the mask untouched for cameras without ray traced shadows (_KSPRT_MaskActive = 0).
Shader "KSPRaytracing/ApplyShadowMask"
{
    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _KSPRT_ShadowMask;   // 1 = lit, 0 = shadowed
    float _KSPRT_MaskActive;

    float4 frag (v2f_img i) : SV_Target
    {
        if (_KSPRT_MaskActive < 0.5) discard;

        float shadow = tex2Dlod(_KSPRT_ShadowMask, float4(i.uv, 0.0, 0.0)).r;
        return shadow.xxxx;
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: replace the shadow cascades
        Pass
        {
            Blend One Zero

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
            #pragma fragment frag
            ENDCG
        }
    }
    Fallback Off
}
