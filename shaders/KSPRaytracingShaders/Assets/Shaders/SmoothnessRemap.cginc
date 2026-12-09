// The G-buffer's smoothness as KSPRaytracing's passes read it (RaytracedShadows sets the globals before each camera
// renders): the G-buffer itself is left as Deferred's shaders wrote it, every reader applies the same remap, so the RT
// reflections (ShadowInputs' guides), the GGX lights (DeferredShading.shader) and the reflections pass
// (DeferredReflections.shader) agree.
// - Roughness curve (RaytracedShadows.RoughnessCurve): perceptual roughness' = roughness ^ _RTRoughnessCurve (above 1:
//   smoother; Deferred's conversion from KSP's shininess leaves most parts rough). 0 (not set yet): unchanged.
// - The ground's own curve (RaytracedShadows.GroundRoughnessCurve, _RTGroundRoughnessCurve) where _RTGroundMask is set:
//   Deferred's terrain shaders' stencil (2), copied into the mask after the G-buffer (ShadowInputs pass 4; with a uv
//   only, the readers that have one).
// - Hull windows as mirrors (RaytracedShadows.WindowMirrors, _RTWindowEnabled, the flight camera): the parts' windows
//   are areas of their opaque texture, recognised by their values only: very smooth and dark. Smoothness above
//   _RTWindowSmoothness with the albedo's luminance below _RTWindowAlbedo goes to 1 (soft edges over 0.05 of each),
//   tested before the curve.
#ifndef KSPRT_SMOOTHNESS_REMAP
#define KSPRT_SMOOTHNESS_REMAP

float _RTRoughnessCurve;
float _RTWindowEnabled;
float _RTWindowSmoothness;
float _RTWindowAlbedo;
sampler2D _RTGroundMask;       // 1 on the ground (ShadowInputs pass 4), this camera's
float _RTGroundMaskOn;         // 1: _RTGroundMask is this camera's
float _RTGroundRoughnessCurve; // the ground's curve (0: the parts')

float RemapSmoothnessWithCurve(float smoothness, float3 albedo, float curve)
{
    smoothness = saturate(smoothness);
    float result = 1.0 - pow(1.0 - smoothness, curve);

    if (_RTWindowEnabled > 0.5)
    {
        float luminance = dot(albedo, float3(0.299, 0.587, 0.114));
        float t = smoothstep(_RTWindowSmoothness - 0.05, _RTWindowSmoothness, smoothness) *
                  (1.0 - smoothstep(_RTWindowAlbedo, _RTWindowAlbedo + 0.05, luminance));
        result = lerp(result, 1.0, t);
    }
    return result;
}

float RemapSmoothness(float smoothness, float3 albedo)
{
    return RemapSmoothnessWithCurve(smoothness, albedo, _RTRoughnessCurve > 0.0 ? _RTRoughnessCurve : 1.0);
}

// With the ground's curve where the ground mask is set
float RemapSmoothness(float smoothness, float3 albedo, float2 uv)
{
    float curve = _RTRoughnessCurve > 0.0 ? _RTRoughnessCurve : 1.0;
    if (_RTGroundMaskOn > 0.5 && _RTGroundRoughnessCurve > 0.0)
        curve = lerp(curve, _RTGroundRoughnessCurve, tex2Dlod(_RTGroundMask, float4(uv, 0.0, 0.0)).r);
    return RemapSmoothnessWithCurve(smoothness, albedo, curve);
}

#endif
