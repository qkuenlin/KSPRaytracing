// The ray traced effects' range: their weight by eye depth, shared by the passes that trace and composite them
#ifndef KSPRT_RTRANGE_CGINC
#define KSPRT_RTRANGE_CGINC
float4 _RTRange; // the ray traced effects' range (RaytracingCamera.RangeFade): x the fade's start, y its end (eye depth,
                 // meters; 0: no limit): the RT world doesn't reach beyond (the planet from space keeps Unity's lighting)
float RTRangeWeight(float eyeDepth)
{
    return _RTRange.y > 0.0 ? saturate((_RTRange.y - eyeDepth) / max(_RTRange.y - _RTRange.x, 1e-3)) : 1.0;
}
#endif
