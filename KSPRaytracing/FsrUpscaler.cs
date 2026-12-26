namespace KSPRaytracing
{
    // AMD FSR (native, FsrUpscaler.cpp): FfxApiUpscaleQualityMode's ratios and ffxFsrGetJitterPhaseCount's phases, the
    // base's
    public class FsrUpscaler : Upscaler
    {
        public override UpscalerType Type => UpscalerType.FSR;
        public override string Name => "FSR";
        public override string Vendor => "AMD";
        public override bool HasSharpening => true;
        public override bool HasDebugView => true;
    }
}
