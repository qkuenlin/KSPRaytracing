using UnityEngine;

namespace KSPRaytracing
{
    // Intel XeSS Super Resolution (native, XessUpscaler.cpp), on any GPU with shader model 6.4. Its modes' names stand for
    // larger ratios than the others' (since XeSS 1.3), and there are two more of them. It has no sharpening
    public class XessUpscaler : Upscaler
    {
        public override UpscalerType Type => UpscalerType.XeSS;
        public override string Name => "XeSS";
        public override string Vendor => "Intel";

        static readonly UpscalerScaling[] AllScalings =
        {
            UpscalerScaling.NativeAA, UpscalerScaling.UltraQualityPlus, UpscalerScaling.UltraQuality, UpscalerScaling.Quality,
            UpscalerScaling.Balanced, UpscalerScaling.Performance, UpscalerScaling.UltraPerformance
        };
        public override UpscalerScaling[] Scalings => AllScalings;

        // From Intel's developer guide; the render size itself is asked of XeSS
        public override float Ratio(UpscalerScaling scaling)
        {
            switch (scaling)
            {
                case UpscalerScaling.UltraQualityPlus: return 1.3f;
                case UpscalerScaling.UltraQuality: return 1.5f;
                case UpscalerScaling.Quality: return 1.7f;
                case UpscalerScaling.Balanced: return 2f;
                case UpscalerScaling.Performance: return 2.3f;
                case UpscalerScaling.UltraPerformance: return 3f;
                default: return 1f;
            }
        }

        UpscalerScaling sizeScaling;
        Vector2Int sizeDisplay, size;

        public override Vector2Int RenderSize(UpscalerScaling scaling, int displayWidth, int displayHeight)
        {
            var display = new Vector2Int(displayWidth, displayHeight);
            if (size.x > 0 && scaling == sizeScaling && display == sizeDisplay) return size;
            if (!NativePlugin.UpscaleRenderSize(Type, scaling, displayWidth, displayHeight, out Vector2Int wanted))
                return base.RenderSize(scaling, displayWidth, displayHeight);
            sizeScaling = scaling;
            sizeDisplay = display;
            return size = wanted;
        }

        // Intel's guide: at least 8 x ratio^2
        public override int JitterPhases(float ratio) => Mathf.Max(1, Mathf.CeilToInt(8f * ratio * ratio));

        // Intel's guide: log2(render / display size), nothing more
        public static float SelectedMipBiasOffset = 0f;
        public override float RecommendedMipBiasOffset => 0f;
        public override float MipBiasOffset { get => SelectedMipBiasOffset; set => SelectedMipBiasOffset = value; }
    }
}
