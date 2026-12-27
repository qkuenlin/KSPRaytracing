using UnityEngine;

namespace KSPRaytracing
{
    // The upscalers, the same values as the native plugin's (Upscaler.h, Type); saved by name (upscaler)
    public enum UpscalerType { None = 0, FSR = 1, DLSS = 2, XeSS = 3 }

    // Display over render size (Upscaler.Ratio), the same values as the native plugin's (Upscaler.h, Scaling); the last two
    // are XeSS's only (Upscaler.Scalings)
    public enum UpscalerScaling { NativeAA, Quality, Balanced, Performance, UltraPerformance, UltraQualityPlus, UltraQuality }

    // The base of the upscalers: what differs between them on this side, for Upscaling (the cameras, jitter, textures and
    // the upscale itself, common to all) and the settings window. Their SDKs are in the native plugin (Upscaler.h).
    // To add one: a class deriving from this one, its UpscalerType and its line in All
    public abstract class Upscaler
    {
        static readonly Upscaler[] All = { new FsrUpscaler(), new DlssUpscaler(), new XessUpscaler() };

        // Null for None
        public static Upscaler Get(UpscalerType type)
        {
            foreach (Upscaler upscaler in All)
                if (upscaler.Type == type) return upscaler;
            return null;
        }

        public abstract UpscalerType Type { get; }
        public abstract string Name { get; }

        // Why it can't run here (a DLL missing, the GPU...), empty when it can or wasn't tried yet: tried when selected
        public string Error => NativePlugin.UpscaleError(Type);
        // Its SDK loaded, in the background once selected (DLSS: a second or two)
        public bool Ready => NativePlugin.UpscalerStateOf(Type) == NativePlugin.UpscalerState.Ready;
        public bool Loading => NativePlugin.UpscalerStateOf(Type) == NativePlugin.UpscalerState.Loading;

        // The scalings it has, in the settings window's order, and the one it uses for the chosen one: Quality for one it
        // doesn't have
        static readonly UpscalerScaling[] CommonScalings =
            { UpscalerScaling.NativeAA, UpscalerScaling.Quality, UpscalerScaling.Balanced, UpscalerScaling.Performance, UpscalerScaling.UltraPerformance };
        public virtual UpscalerScaling[] Scalings => CommonScalings;
        public UpscalerScaling Supported(UpscalerScaling scaling) =>
            System.Array.IndexOf(Scalings, scaling) >= 0 ? scaling : UpscalerScaling.Quality;

        // Display over render size, per dimension
        public virtual float Ratio(UpscalerScaling scaling)
        {
            switch (scaling)
            {
                case UpscalerScaling.Quality: return 1.5f;
                case UpscalerScaling.Balanced: return 1.7f;
                case UpscalerScaling.Performance: return 2f;
                case UpscalerScaling.UltraPerformance: return 3f;
                default: return 1f;
            }
        }

        public virtual Vector2Int RenderSize(UpscalerScaling scaling, int displayWidth, int displayHeight)
        {
            float ratio = Ratio(scaling);
            return new Vector2Int(Mathf.Max(1, Mathf.RoundToInt(displayWidth / ratio)), Mathf.Max(1, Mathf.RoundToInt(displayHeight / ratio)));
        }

        // Whether it has a ray reconstruction (Upscaling.RayReconstruction), and why it can't run here: empty when it can,
        // known once Ready
        public virtual bool HasRayReconstruction => false;
        public string RayReconstructionError => HasRayReconstruction ? NativePlugin.RayReconstructionError(Type) : "";
        // Its models, as Models
        public virtual string[] RayReconstructionModels => null;
        public virtual int RayReconstructionModelIndex { get => 0; set { } }
        public virtual int RayReconstructionModel => 0;
        public virtual string RayReconstructionModelInfo => "";

        // The length of the jitter's Halton sequence
        public virtual int JitterPhases(float ratio) => Mathf.Max(1, (int)(8f * ratio * ratio));

        // The textures' mip bias over log2(render / display size): its vendor's recommendation, and the chosen one
        public virtual float RecommendedMipBiasOffset => -1f;
        public virtual float MipBiasOffset { get => Upscaling.MipBiasOffset; set => Upscaling.MipBiasOffset = value; }

        // The settings window: whose texture mip bias recommendation, and the settings it has
        public abstract string Vendor { get; }
        public virtual bool HasSharpening => false;
        public virtual bool HasDebugView => false;

        // Its models to choose from (null: none), the chosen one's index, its number for the native plugin (0: the
        // upscaler's choice) and what it is
        public virtual string[] Models => null;
        public virtual int ModelIndex { get => 0; set { } }
        public virtual int Model => 0;
        public virtual string ModelInfo(UpscalerScaling scaling) => "";
    }
}
