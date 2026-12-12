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

        static void AddRays(string prefix, RaytracedShadows.IndirectRays rays)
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
            Add("shadows", () => RaytracedShadows.Enabled, v => RaytracedShadows.Enabled = v);
            Add("shadowCascadesReplaced", () => ShadowMaskInjector.Replace, v => ShadowMaskInjector.Replace = v);
            Add("terminatorLift", () => RaytracedShadows.TerminatorLift, v => RaytracedShadows.TerminatorLift = v);
            Add("sunSizeScale", () => RaytracedShadows.SunSizeScale, v => RaytracedShadows.SunSizeScale = v);
            Add("shadowSamples", () => RaytracedShadows.ShadowSamples, v => RaytracedShadows.ShadowSamples = v);
            Add("shadowDenoiser", () => NativePlugin.Sigma, v => NativePlugin.Sigma = v);
            Add("sigmaPlaneDistanceSensitivity", () => NativePlugin.SigmaPlaneDistanceSensitivity, v => NativePlugin.SigmaPlaneDistanceSensitivity = v);
            Add("sigmaMaxStabilizedFrames", () => NativePlugin.SigmaMaxStabilizedFrames, v => NativePlugin.SigmaMaxStabilizedFrames = v);
            Add("sigmaDisocclusionThreshold", () => NativePlugin.SigmaDisocclusionThreshold, v => NativePlugin.SigmaDisocclusionThreshold = v);

            // RTGI
            Add("rtgi", () => RaytracedShadows.ApplyGI, v => RaytracedShadows.ApplyGI = v);
            Add("giResolution", () => RaytracedShadows.GIResolution, v => RaytracedShadows.GIResolution = v);
            Add("giCheckerboard", () => RaytracedShadows.GICheckerboard, v => RaytracedShadows.GICheckerboard = v);
            Add("giIVALightmap", () => RaytracedShadows.GIIVALightmap, v => RaytracedShadows.GIIVALightmap = v);
            Add("giSceneryLightmap", () => RaytracedShadows.GISceneryLightmap, v => RaytracedShadows.GISceneryLightmap = v);
            Add("giSceneryLightmapSources", () => RaytracedShadows.GISceneryLightmapSources, v => RaytracedShadows.GISceneryLightmapSources = v);
            AddRays("giRays", RaytracedShadows.GIRays);
            Add("giDenoiser", () => RaytracedShadows.GIDenoiser, v => RaytracedShadows.GIDenoiser = v);
            Add("giAccumulatedFrames", () => RaytracedShadows.GIAccumulatedFrames, v => RaytracedShadows.GIAccumulatedFrames = v);
            Add("giPrepassBlur", () => RaytracedShadows.GIPrepassBlur, v => RaytracedShadows.GIPrepassBlur = v);
            Add("giAntilag", () => RaytracedShadows.GIAntilag, v => RaytracedShadows.GIAntilag = v);

            // Reflections
            Add("reflections", () => RaytracedShadows.ApplyReflections, v => RaytracedShadows.ApplyReflections = v);
            Add("reflectionsResolution", () => RaytracedShadows.ReflectionsResolution, v => RaytracedShadows.ReflectionsResolution = v);
            Add("reflectionsCheckerboard", () => RaytracedShadows.ReflectionsCheckerboard, v => RaytracedShadows.ReflectionsCheckerboard = v);
            AddRays("reflectionsRays", RaytracedShadows.ReflectionsRays);
            Add("reflectionsDenoiser", () => RaytracedShadows.ReflectionsDenoiser, v => RaytracedShadows.ReflectionsDenoiser = v);
            Add("reflectionsAccumulatedFrames", () => RaytracedShadows.ReflectionsAccumulatedFrames, v => RaytracedShadows.ReflectionsAccumulatedFrames = v);
            Add("reflectionsPrepassBlur", () => RaytracedShadows.ReflectionsPrepassBlur, v => RaytracedShadows.ReflectionsPrepassBlur = v);
            Add("reflectionsAntilag", () => RaytracedShadows.ReflectionsAntilag, v => RaytracedShadows.ReflectionsAntilag = v);
            Add("specularResolve", () => RaytracedShadows.SpecularResolve, v => RaytracedShadows.SpecularResolve = v);
            Add("specularResolveStrength", () => RaytracedShadows.SpecularResolveStrength, v => RaytracedShadows.SpecularResolveStrength = v);

            // Glass and water
            Add("glassReflections", () => RaytracedShadows.GlassReflections, v => RaytracedShadows.GlassReflections = v);
            Add("waterReflections", () => RaytracedShadows.OceanReflections, v => RaytracedShadows.OceanReflections = v);
            Add("glassResolution", () => RaytracedShadows.GlassResolution, v => RaytracedShadows.GlassResolution = v);
            Add("glassReflectance", () => RaytracedShadows.GlassReflectance, v => RaytracedShadows.GlassReflectance = v);
            Add("waterReflectance", () => RaytracedShadows.WaterReflectance, v => RaytracedShadows.WaterReflectance = v);

            // Shading
            Add("ggxLights", () => DeferredLighting.GGXLights, v => DeferredLighting.GGXLights = v);
            Add("eonDiffuse", () => DeferredLighting.EonDiffuse, v => DeferredLighting.EonDiffuse = v);
            Add("roughnessCurve", () => RaytracedShadows.RoughnessCurve, v => RaytracedShadows.RoughnessCurve = v);
            Add("groundRoughnessCurve", () => RaytracedShadows.GroundRoughnessCurve, v => RaytracedShadows.GroundRoughnessCurve = v);
            Add("windowMirrors", () => RaytracedShadows.WindowMirrors, v => RaytracedShadows.WindowMirrors = v);
            Add("windowSmoothnessThreshold", () => RaytracedShadows.WindowSmoothnessThreshold, v => RaytracedShadows.WindowSmoothnessThreshold = v);
            Add("windowAlbedoThreshold", () => RaytracedShadows.WindowAlbedoThreshold, v => RaytracedShadows.WindowAlbedoThreshold = v);
            Add("giSpecular", () => RaytracedShadows.GISpecular, v => RaytracedShadows.GISpecular = v);

            // RT world
            Add("giSky", () => RaytracedShadows.GISky, v => RaytracedShadows.GISky = v);
            Add("giMissAmbient", () => RaytracedShadows.GIMissAmbient, v => RaytracedShadows.GIMissAmbient = v);
            Add("giMissAmbientBoostScale", () => RaytracedShadows.GIMissAmbientBoostScale, v => RaytracedShadows.GIMissAmbientBoostScale = v);
            Add("giEnvironmentFaceSize", () => RaytracedShadows.GIEnvironmentFaceSize, v => RaytracedShadows.GIEnvironmentFaceSize = v);
            Add("lights", () => GILights.Enabled, v => GILights.Enabled = v);
            Add("rangeFadeStart", () => RaytracedShadows.RangeFadeStart, v => RaytracedShadows.RangeFadeStart = v);
            Add("nativeIncludeSkinned", () => NativeScene.IncludeSkinned, v => NativeScene.IncludeSkinned = v);
            Add("nativeSkinnedRefit", () => NativePlugin.SkinnedRefit, v => NativePlugin.SkinnedRefit = v);
            Add("editorSkinnedPerFrame", () => NativeScene.EditorSkinnedPerFrame, v => NativeScene.EditorSkinnedPerFrame = Mathf.Max(0, v));
            Add("includeWater", () => NativeScene.IncludeWater, v => NativeScene.IncludeWater = v);
            Add("oceanInWorld", () => RaytracedShadows.OceanInWorld, v => RaytracedShadows.OceanInWorld = v);
            Add("parallaxMaxDistance", () => NativeScene.ParallaxMaxDistance, v => NativeScene.ParallaxMaxDistance = v);
            Add("parallaxClutterDistance", () => NativeScene.ParallaxClutterDistance, v => NativeScene.ParallaxClutterDistance = v);
            Add("parallaxMaxClutterInstances", () => NativeScene.ParallaxMaxClutterInstances, v => NativeScene.ParallaxMaxClutterInstances = v);
            Add("parallaxMinScatterSize", () => NativeScene.ParallaxMinScatterSize, v => NativeScene.ParallaxMinScatterSize = v);
            Add("parallaxMinScatterRange", () => NativeScene.ParallaxMinScatterRange, v => NativeScene.ParallaxMinScatterRange = v);
            Add("maskBehindIVA", () => RaytracedShadows.MaskBehindIVA, v => RaytracedShadows.MaskBehindIVA = v);
            Add("includeSkinned", () => RaytracingScene.IncludeSkinned, v => RaytracingScene.IncludeSkinned = v);           // Unity DXR mode
            Add("skinnedRefreshFrames", () => RaytracingScene.SkinnedRefreshFrames, v => RaytracingScene.SkinnedRefreshFrames = v);

            // Upscaling
            Add("upscaler", () => FsrUpscaler.Mode, v => FsrUpscaler.Mode = v);
            Add("upscalerScaling", () => FsrUpscaler.ScalingMode, v => FsrUpscaler.ScalingMode = v);
            Add("upscalerSharpness", () => FsrUpscaler.Sharpness, v => FsrUpscaler.Sharpness = v);
            Add("upscalerMipBias", () => FsrUpscaler.MipBias, v => FsrUpscaler.MipBias = v);
            Add("upscalerMipBiasOffset", () => FsrUpscaler.MipBiasOffset, v => FsrUpscaler.MipBiasOffset = v);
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
