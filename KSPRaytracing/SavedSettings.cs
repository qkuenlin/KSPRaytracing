using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace KSPRaytracing
{
    // The settings window's tunable values (every tab's, not the debug views'), saved by its "Save settings" button into
    // GameData/KSPRaytracing/PluginData/settings.cfg (out of KSP's GameDatabase and ModuleManager's cache) and applied at
    // the next start over KSPRaytracing.cfg's. "Reset to defaults" gives back the values from before the saved file
    // (KSPRaytracing.cfg's and the code's) and deletes it.
    public static class SavedSettings
    {
        struct Entry
        {
            public string Key;
            public Func<string> Get;
            public Action<string> Set;
        }

        static readonly List<Entry> entries = new List<Entry>();
        static readonly Dictionary<string, string> defaults = new Dictionary<string, string>();
        public static string Status { get; private set; } = "";

        static string FilePath => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(typeof(SavedSettings).Assembly.Location)),
                                               "PluginData", "settings.cfg");

        static void Add<T>(string key, Func<T> get, Action<T> set)
        {
            entries.Add(new Entry
            {
                Key = key,
                Get = () => Format(get()),
                Set = text => set(Parse<T>(text)),
            });
        }

        static string Format<T>(T value) =>
            value is float f ? f.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture);

        static T Parse<T>(string text)
        {
            Type type = typeof(T);
            if (type.IsEnum) return (T)Enum.Parse(type, text, true);
            return (T)Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
        }

        static void AddRays(string prefix, RaytracingCamera.IndirectRays rays)
        {
            Add(prefix + "MaxDistance", () => rays.MaxDistance, v => rays.MaxDistance = v);
            Add(prefix + "Split", () => rays.Split, v => rays.Split = v);
            Add(prefix + "ScreenTrace", () => rays.ScreenTrace, v => rays.ScreenTrace = v);
            Add(prefix + "ScreenTraceSteps", () => rays.ScreenTraceSteps, v => rays.ScreenTraceSteps = v);
            Add(prefix + "ScreenTraceMaxDistance", () => rays.ScreenTraceMaxDistance, v => rays.ScreenTraceMaxDistance = v);
            Add(prefix + "ScreenTraceThickness", () => rays.ScreenTraceThickness, v => rays.ScreenTraceThickness = v);
            Add(prefix + "ScreenTraceEmission", () => rays.ScreenTraceEmission, v => rays.ScreenTraceEmission = v);
        }

        static void Register()
        {
            if (entries.Count > 0) return;

            // Shadows
            Add("shadows", () => RaytracingCamera.Enabled, v => RaytracingCamera.Enabled = v);
            Add("shadowCascadesReplaced", () => ShadowMaskInjector.Replace, v => ShadowMaskInjector.Replace = v);
            Add("terminatorLift", () => RaytracingCamera.TerminatorLift, v => RaytracingCamera.TerminatorLift = v);
            Add("sunSizeScale", () => RaytracingCamera.SunSizeScale, v => RaytracingCamera.SunSizeScale = v);
            Add("shadowSamples", () => RaytracingCamera.ShadowSamples, v => RaytracingCamera.ShadowSamples = v);
            Add("shadowDenoiser", () => NativePlugin.Sigma, v => NativePlugin.Sigma = v);
            Add("sigmaPlaneDistanceSensitivity", () => NativePlugin.SigmaPlaneDistanceSensitivity, v => NativePlugin.SigmaPlaneDistanceSensitivity = v);
            Add("sigmaMaxStabilizedFrames", () => NativePlugin.SigmaMaxStabilizedFrames, v => NativePlugin.SigmaMaxStabilizedFrames = v);
            Add("sigmaDisocclusionThreshold", () => NativePlugin.SigmaDisocclusionThreshold, v => NativePlugin.SigmaDisocclusionThreshold = v);

            // RTGI
            Add("rtgi", () => RaytracingCamera.ApplyGI, v => RaytracingCamera.ApplyGI = v);
            Add("giResolution", () => RaytracingCamera.GIResolution, v => RaytracingCamera.GIResolution = v);
            Add("giCheckerboard", () => RaytracingCamera.GICheckerboard, v => RaytracingCamera.GICheckerboard = v);
            Add("giIVALightmap", () => RaytracingCamera.GIIVALightmap, v => RaytracingCamera.GIIVALightmap = v);
            Add("giSceneryLightmap", () => RaytracingCamera.GISceneryLightmap, v => RaytracingCamera.GISceneryLightmap = v);
            Add("giSceneryLightmapSources", () => RaytracingCamera.GISceneryLightmapSources, v => RaytracingCamera.GISceneryLightmapSources = v);
            AddRays("giRays", RaytracingCamera.GIRays);
            Add("giDenoiser", () => RaytracingCamera.GIDenoiser, v => RaytracingCamera.GIDenoiser = v);
            Add("giAccumulatedFrames", () => RaytracingCamera.GIAccumulatedFrames, v => RaytracingCamera.GIAccumulatedFrames = v);
            Add("giPrepassBlur", () => RaytracingCamera.GIPrepassBlur, v => RaytracingCamera.GIPrepassBlur = v);
            Add("giAntilag", () => RaytracingCamera.GIAntilag, v => RaytracingCamera.GIAntilag = v);

            // Reflections
            Add("reflections", () => RaytracingCamera.ApplyReflections, v => RaytracingCamera.ApplyReflections = v);
            Add("reflectionsResolution", () => RaytracingCamera.ReflectionsResolution, v => RaytracingCamera.ReflectionsResolution = v);
            Add("reflectionsCheckerboard", () => RaytracingCamera.ReflectionsCheckerboard, v => RaytracingCamera.ReflectionsCheckerboard = v);
            AddRays("reflectionsRays", RaytracingCamera.ReflectionsRays);
            Add("reflectionsDenoiser", () => RaytracingCamera.ReflectionsDenoiser, v => RaytracingCamera.ReflectionsDenoiser = v);
            Add("reflectionsAccumulatedFrames", () => RaytracingCamera.ReflectionsAccumulatedFrames, v => RaytracingCamera.ReflectionsAccumulatedFrames = v);
            Add("reflectionsPrepassBlur", () => RaytracingCamera.ReflectionsPrepassBlur, v => RaytracingCamera.ReflectionsPrepassBlur = v);
            Add("reflectionsAntilag", () => RaytracingCamera.ReflectionsAntilag, v => RaytracingCamera.ReflectionsAntilag = v);
            Add("specularResolve", () => RaytracingCamera.SpecularResolve, v => RaytracingCamera.SpecularResolve = v);
            Add("specularResolveStrength", () => RaytracingCamera.SpecularResolveStrength, v => RaytracingCamera.SpecularResolveStrength = v);

            // Glass and water
            Add("glassReflections", () => RaytracingCamera.GlassReflections, v => RaytracingCamera.GlassReflections = v);
            Add("waterReflections", () => RaytracingCamera.OceanReflections, v => RaytracingCamera.OceanReflections = v);
            Add("waterShadows", () => RaytracingCamera.OceanShadows, v => RaytracingCamera.OceanShadows = v);
            Add("glassResolution", () => RaytracingCamera.GlassResolution, v => RaytracingCamera.GlassResolution = v);
            Add("glassReflectance", () => RaytracingCamera.GlassReflectance, v => RaytracingCamera.GlassReflectance = v);
            Add("waterReflectance", () => RaytracingCamera.WaterReflectance, v => RaytracingCamera.WaterReflectance = v);

            // Shading
            Add("ggxLights", () => DeferredLighting.GGXLights, v => DeferredLighting.GGXLights = v);
            Add("eonDiffuse", () => DeferredLighting.EonDiffuse, v => DeferredLighting.EonDiffuse = v);
            Add("roughnessCurve", () => RaytracingCamera.RoughnessCurve, v => RaytracingCamera.RoughnessCurve = v);
            Add("groundRoughnessCurve", () => RaytracingCamera.GroundRoughnessCurve, v => RaytracingCamera.GroundRoughnessCurve = v);
            Add("windowMirrors", () => RaytracingCamera.WindowMirrors, v => RaytracingCamera.WindowMirrors = v);
            Add("windowSmoothnessThreshold", () => RaytracingCamera.WindowSmoothnessThreshold, v => RaytracingCamera.WindowSmoothnessThreshold = v);
            Add("windowAlbedoThreshold", () => RaytracingCamera.WindowAlbedoThreshold, v => RaytracingCamera.WindowAlbedoThreshold = v);
            Add("giSpecular", () => RaytracingCamera.GISpecular, v => RaytracingCamera.GISpecular = v);

            // RT world
            Add("giSky", () => RaytracingCamera.GISky, v => RaytracingCamera.GISky = v);
            Add("giMissAmbient", () => RaytracingCamera.GIMissAmbient, v => RaytracingCamera.GIMissAmbient = v);
            Add("giMissAmbientBoostScale", () => RaytracingCamera.GIMissAmbientBoostScale, v => RaytracingCamera.GIMissAmbientBoostScale = v);
            Add("giEnvironmentFaceSize", () => RaytracingCamera.GIEnvironmentFaceSize, v => RaytracingCamera.GIEnvironmentFaceSize = v);
            Add("lights", () => GILights.Enabled, v => GILights.Enabled = v);
            Add("surfaceLayers", () => SurfaceLayers.Enabled, v => SurfaceLayers.Enabled = v);
            Add("rangeFadeStart", () => RaytracingCamera.RangeFadeStart, v => RaytracingCamera.RangeFadeStart = v);
            Add("nativeIncludeSkinned", () => NativeScene.IncludeSkinned, v => NativeScene.IncludeSkinned = v);
            Add("nativeSkinnedRefit", () => NativePlugin.SkinnedRefit, v => NativePlugin.SkinnedRefit = v);
            Add("editorSkinnedPerFrame", () => NativeScene.EditorSkinnedPerFrame, v => NativeScene.EditorSkinnedPerFrame = Mathf.Max(0, v));
            Add("includeWater", () => NativeScene.IncludeWater, v => NativeScene.IncludeWater = v);
            Add("oceanInWorld", () => RaytracingCamera.OceanInWorld, v => RaytracingCamera.OceanInWorld = v);
            Add("parallaxMaxDistance", () => NativeScene.ParallaxMaxDistance, v => NativeScene.ParallaxMaxDistance = v);
            Add("parallaxClutterDistance", () => NativeScene.ParallaxClutterDistance, v => NativeScene.ParallaxClutterDistance = v);
            Add("parallaxMaxClutterInstances", () => NativeScene.ParallaxMaxClutterInstances, v => NativeScene.ParallaxMaxClutterInstances = v);
            Add("parallaxMinScatterSize", () => NativeScene.ParallaxMinScatterSize, v => NativeScene.ParallaxMinScatterSize = v);
            Add("parallaxMinScatterRange", () => NativeScene.ParallaxMinScatterRange, v => NativeScene.ParallaxMinScatterRange = v);
            Add("maskBehindIVA", () => RaytracingCamera.MaskBehindIVA, v => RaytracingCamera.MaskBehindIVA = v);
            Add("includeSkinned", () => RaytracingScene.IncludeSkinned, v => RaytracingScene.IncludeSkinned = v);           // Unity DXR mode
            Add("skinnedRefreshFrames", () => RaytracingScene.SkinnedRefreshFrames, v => RaytracingScene.SkinnedRefreshFrames = v);

            // Upscaling
            Add("upscaler", () => Upscaling.Mode, v => Upscaling.Mode = v);
            Add("upscalerScaling", () => Upscaling.ScalingMode, v => Upscaling.ScalingMode = v);
            Add("dlssModel", () => DlssUpscaler.SelectedModel, v => DlssUpscaler.SelectedModel = v);
            Add("dlssRayReconstruction", () => Upscaling.RayReconstruction, v => Upscaling.RayReconstruction = v);
            Add("dlssRayReconstructionModel", () => DlssUpscaler.SelectedRayReconstructionModel, v => DlssUpscaler.SelectedRayReconstructionModel = v);
            Add("upscalerSharpness", () => Upscaling.Sharpness, v => Upscaling.Sharpness = v);
            Add("upscalerMipBias", () => Upscaling.MipBias, v => Upscaling.MipBias = v);
            Add("upscalerMipBiasOffset", () => Upscaling.MipBiasOffset, v => Upscaling.MipBiasOffset = v);
            Add("xessMipBiasOffset", () => XessUpscaler.SelectedMipBiasOffset, v => XessUpscaler.SelectedMipBiasOffset = v);
        }

        // At start, once KSPRaytracing.cfg's values are in (and the native plugin up, for the settings it's sent):
        // those kept as the defaults, the saved file's applied over them
        public static void Load()
        {
            Register();
            defaults.Clear();
            foreach (Entry entry in entries)
                defaults[entry.Key] = entry.Get();

            string path = FilePath;
            if (!File.Exists(path)) return;
            ConfigNode node = ConfigNode.Load(path);
            if (node == null)
            {
                Debug.LogWarning($"[KSPRaytracing] Saved settings ({path}) unreadable, not applied");
                return;
            }
            int applied = 0;
            foreach (Entry entry in entries)
            {
                string value = node.GetValue(entry.Key);
                if (value == null) continue;
                if (TrySet(entry, value)) applied++;
            }
            AfterChange();
            Debug.Log($"[KSPRaytracing] Saved settings applied ({applied} values, {path})");
        }

        public static void Save()
        {
            Register();
            string path = FilePath;
            try
            {
                var node = new ConfigNode();
                foreach (Entry entry in entries)
                    node.AddValue(entry.Key, entry.Get());
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                node.Save(path);
                Status = $"Saved ({DateTime.Now:HH:mm:ss})";
                Debug.Log($"[KSPRaytracing] Settings saved ({entries.Count} values, {path})");
            }
            catch (Exception e)
            {
                Status = "Saving failed, see KSP.log";
                Debug.LogWarning($"[KSPRaytracing] Saving the settings to {path} failed: {e.Message}");
            }
        }

        public static void ResetToDefaults()
        {
            Register();
            foreach (Entry entry in entries)
                if (defaults.TryGetValue(entry.Key, out string value))
                    TrySet(entry, value);
            AfterChange();
            string path = FilePath;
            try
            {
                if (File.Exists(path)) File.Delete(path);
                Status = "Defaults (saved settings deleted)";
                Debug.Log($"[KSPRaytracing] Settings reset to the defaults, {path} deleted");
            }
            catch (Exception e)
            {
                Status = "Deleting the saved settings failed, see KSP.log";
                Debug.LogWarning($"[KSPRaytracing] Deleting {path} failed: {e.Message}");
            }
        }

        static bool TrySet(Entry entry, string value)
        {
            try
            {
                entry.Set(value);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[KSPRaytracing] Saved setting {entry.Key} = {value} not applied: {e.Message}");
                return false;
            }
        }

        // The settings sent to the native plugin as a group
        static void AfterChange()
        {
            if (NativePlugin.Loaded) NativePlugin.SendSigmaSettings();
        }
    }
}
