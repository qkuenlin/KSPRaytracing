using System;

namespace KSPRaytracing
{
    // DLSS's models ("render presets"), the same values as Streamline's DLSSPreset; saved by name (dlssModel)
    public enum DlssModel { Auto = 0, J = 10, K = 11, L = 12, M = 13 }

    // NVIDIA DLSS Super Resolution (native, DlssUpscaler.cpp, through Streamline), RTX GPUs only. NativeAA is DLAA.
    // DLSS has no sharpening anymore
    public class DlssUpscaler : Upscaler
    {
        public static DlssModel SelectedModel = DlssModel.Auto;

        static readonly DlssModel[] AllModels = (DlssModel[])Enum.GetValues(typeof(DlssModel));
        static readonly string[] ModelNames = Array.ConvertAll(AllModels, Label);

        // J and K: DLSS 4's transformer models, L and M: DLSS 4.5's (second generation, heavier on RTX 20 and 30)
        static string Label(DlssModel model) =>
            model == DlssModel.Auto ? "Auto" : $"{model} ({(model >= DlssModel.L ? "DLSS 4.5" : "DLSS 4")})";

        public override UpscalerType Type => UpscalerType.DLSS;
        public override string Name => "DLSS";
        public override string Vendor => "NVIDIA";

        // DLSS's balanced mode renders 58% of each dimension, its other modes are the base's
        public override float Ratio(UpscalerScaling scaling) =>
            scaling == UpscalerScaling.Balanced ? 1f / 0.58f : base.Ratio(scaling);

        public override string[] Models => ModelNames;
        public override int ModelIndex
        {
            get => Math.Max(0, Array.IndexOf(AllModels, SelectedModel));
            set => SelectedModel = AllModels[value];
        }
        public override int Model => (int)SelectedModel;

        // As NVIDIA describes them (sl_dlss.h)
        public override string ModelInfo(UpscalerScaling scaling)
        {
            switch (SelectedModel)
            {
                case DlssModel.J: return "Close to K: slightly less ghosting, more flickering";
                case DlssModel.K: return "The default of NativeAA, Quality and Balanced";
                case DlssModel.L: return "The default of UltraPerformance: sharper, more stable, less ghosting, the most expensive";
                case DlssModel.M: return "The default of Performance: close to L's quality, cheaper";
                default:
                    return "NVIDIA's choice for this scaling: " + Label(
                        scaling == UpscalerScaling.UltraPerformance ? DlssModel.L :
                        scaling == UpscalerScaling.Performance ? DlssModel.M : DlssModel.K);
            }
        }
    }
}
