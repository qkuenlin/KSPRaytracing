// Material of the ray tracing proxies (RaytracingScene.cs). Proxies are never drawn (forceRenderingOff) and rays don't
// run hit shaders, this only gives them a plain opaque material.
Shader "KSPRaytracing/Proxy"
{
    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "UnityCG.cginc"

            float4 vert (float4 vertex : POSITION) : SV_POSITION
            {
                return UnityObjectToClipPos(vertex);
            }

            float4 frag () : SV_Target
            {
                return 1.0;
            }
            ENDCG
        }
    }
    Fallback Off
}
