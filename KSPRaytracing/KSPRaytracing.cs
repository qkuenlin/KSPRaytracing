using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: AssemblyVersion("0.1.0")]

namespace KSPRaytracing
{
    // Entry point: adds ray traced shadows to KSP's local cameras on every scene load, the debug overlay to the IVA
    // camera, and draws the debug window.
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public class KSPRaytracingAddon : MonoBehaviour
    {
        Settings settings;

        int windowId;
        bool showWindow = false;
        bool guiKeyWasPressed = false;
        Rect windowRect = new Rect(20, 50, 230, 150);

        // Frame statistics shown in the debug window, averaged over StatsInterval seconds
        const float StatsInterval = 0.5f;
        float statsTime, statsFrameSum, statsWorst;
        int statsFrames, statsNativeFrames;
        double statsUpdateMsSum;
        double statsGISkyMs, statsGIEnvironmentMs, statsGILightsMs;
        long statsGIPixels, statsReflectionPixels;
        int statsGIViews, statsGIFrames;
        NativePlugin.Stats statsSum;
        string statsText = "";
        // The stats tab: sections of rows (name, value, details), rebuilt every StatsInterval
        struct StatRow { public bool section; public string label, value, note; public int indent; }
        List<StatRow> statRows = new List<StatRow>();
        int statMemoryStart; // statRows' first row of the Memory tab (the scene's counts and the GPU memory)
        // Each feature's cost (ms per frame, the stats' averages), at the top of its tab; negative: no stats yet
        float costShadows = -1f, costGI = -1f, costReflections = -1f, costGlass = -1f, costWorldGpu = -1f, costWorldCpu = -1f;
        GUIStyle statValueStyle, statNoteStyle, statSectionValueStyle;
        GUIStyle crosshairStyle;

        // The stock toolbar's button (KSP's AppLauncher, with the other mods'): opens and closes the window, as the keys do
        KSP.UI.Screens.ApplicationLauncherButton toolbarButton;
        const string ToolbarIconPath = "KSPRaytracing/Icons/toolbar";

        void AddToolbarButton()
        {
            if (toolbarButton != null || KSP.UI.Screens.ApplicationLauncher.Instance == null) return;
            Texture2D icon = GameDatabase.Instance.GetTexture(ToolbarIconPath, false);
            if (icon == null)
            {
                Debug.LogWarning($"[KSPRaytracing] Toolbar icon {ToolbarIconPath} not found");
                icon = Texture2D.whiteTexture;
            }
            toolbarButton = KSP.UI.Screens.ApplicationLauncher.Instance.AddModApplication(
                () => SetShowWindow(true, false), () => SetShowWindow(false, false), null, null, null, null,
                KSP.UI.Screens.ApplicationLauncher.AppScenes.SPACECENTER | KSP.UI.Screens.ApplicationLauncher.AppScenes.FLIGHT |
                KSP.UI.Screens.ApplicationLauncher.AppScenes.MAPVIEW | KSP.UI.Screens.ApplicationLauncher.AppScenes.VAB |
                KSP.UI.Screens.ApplicationLauncher.AppScenes.SPH | KSP.UI.Screens.ApplicationLauncher.AppScenes.TRACKSTATION,
                icon);
            if (showWindow) toolbarButton.SetTrue(false);
        }

        void RemoveToolbarButton()
        {
            if (toolbarButton != null && KSP.UI.Screens.ApplicationLauncher.Instance != null)
                KSP.UI.Screens.ApplicationLauncher.Instance.RemoveModApplication(toolbarButton);
            toolbarButton = null;
        }

        // The window shown or hidden; the toolbar button follows (unless it's the one that changed it)
        void SetShowWindow(bool show, bool updateButton = true)
        {
            showWindow = show;
            if (!updateButton || toolbarButton == null) return;
            if (show) toolbarButton.SetTrue(false);
            else toolbarButton.SetFalse(false);
        }

        void Start()
        {
            DontDestroyOnLoad(this);
            GameEvents.onGUIApplicationLauncherReady.Add(AddToolbarButton);

            settings = Settings.Load();
            windowId = UnityEngine.Random.Range(int.MinValue, int.MaxValue);

            RaytracingScene.MinPixelSize = settings.minPixelSize;
            RaytracingScene.IncludeInternals = settings.includeIVA;
            RaytracingScene.IncludeSkinned = settings.includeSkinned;
            NativeScene.IncludeSkinned = settings.nativeIncludeSkinned;
            NativeScene.EditorSkinnedPerFrame = Mathf.Max(0, settings.editorSkinnedPerFrame);
            NativeScene.ParallaxMinScatterSize = settings.parallaxMinScatterSize;
            RaytracingScene.SkinnedRefreshFrames = settings.skinnedRefreshFrames;
            ShadowMaskInjector.Replace = settings.replaceShadowCascades;
            SceneSources.SetShadowlessMeshes(settings.shadowlessMeshes);
            NativeScene.VertexDataForAll = settings.rtgi;
            NativeScene.GlassMaterials.Clear();
            foreach (string name in (settings.glassMaterials ?? "").Split(','))
                if (name.Trim().Length > 0) NativeScene.GlassMaterials.Add(name.Trim());
            NativeScene.GlassShaders.Clear();
            foreach (string name in (settings.glassShaders ?? "").Split(','))
                if (name.Trim().Length > 0) NativeScene.GlassShaders.Add(name.Trim());
            // Scatterer (and the volumetric clouds' mods) render into KSP's reflection probes, not into our sky capture
            if (AssemblyLoader.loadedAssemblies.Any(a => a.name == "Scatterer"))
                RaytracingCamera.GISky = RaytracingCamera.GISkySource.ReflectionProbe;

            if (!settings.useRaytracedShadows)
            {
                Debug.Log("[KSPRaytracing] Disabled in settings");
                return;
            }

            WarnIfDeferredMissing();

            // D3D11: ray tracing on a separate D3D12 device through the native plugin (docs/D3D12Interop.md).
            // M3: ray traced shadows from the plugin's own scene.
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
            {
                if (NativePlugin.Initialize(settings.nativeDebugLayer))
                {
                    NativePlugin.SkinnedRefit = settings.nativeSkinnedRefit;
                    RaytracingCamera.SunSizeScale = settings.sunSizeScale;
                    RaytracingCamera.ShadowSamples = settings.shadowSamples;
                    NativePlugin.Sigma = settings.shadowDenoiser;
                    NativePlugin.SigmaPlaneDistanceSensitivity = settings.sigmaPlaneDistanceSensitivity;
                    NativePlugin.SigmaMaxStabilizedFrames = settings.sigmaMaxStabilizedFrames;
                    NativePlugin.SigmaDisocclusionThreshold = settings.sigmaDisocclusionThreshold;
                    NativePlugin.SendSigmaSettings();
                    NativeScene.ParallaxMinScatterSize = settings.parallaxMinScatterSize;
                    NativeScene.ParallaxMinScatterRange = settings.parallaxMinScatterRange;
                    NativeScene.ParallaxMaxDistance = settings.parallaxMaxDistance;
                    NativeScene.ParallaxClutterDistance = settings.parallaxClutterDistance;
                    NativeScene.ParallaxMaxClutterInstances = settings.parallaxMaxClutterInstances;
                    SavedSettings.Load(); // the window's saved values, over the cfg's
                    SceneManager.sceneLoaded += OnSceneLoadedNative;
                    GameEvents.OnCameraChange.Add(OnCameraChange);
                    OnSceneLoadedNative(new Scene(), LoadSceneMode.Single);
                    gameObject.AddComponent<Upscaling>();
                }
                return;
            }

            if (!RaytracingCamera.IsSupported())
            {
                Debug.Log($"[KSPRaytracing] Ray tracing not supported on this device ({SystemInfo.graphicsDeviceVersion}), start KSP with -force-d3d12 on a DXR capable GPU");
                return;
            }

            SavedSettings.Load(); // the window's saved values, over the cfg's
            SceneManager.sceneLoaded += OnSceneLoaded;
            GameEvents.OnCameraChange.Add(OnCameraChange);

            OnSceneLoaded(new Scene(), LoadSceneMode.Single);
        }

        // Ray traced shadows work with KSP's stock forward rendering, but forward rendering itself is much slower than
        // the Deferred mod's deferred rendering, so Deferred is strongly recommended (and a CKAN dependency)
        void WarnIfDeferredMissing()
        {
            if (AssemblyLoader.loadedAssemblies.Any(a => a.name == "Deferred"))
                return;

            Debug.LogWarning("[KSPRaytracing] The Deferred mod is not installed, KSP uses its much slower forward rendering");

            if (!settings.warnWithoutDeferred)
                return;

            PopupDialog.SpawnPopupDialog(new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), "KSPRaytracingNoDeferred", "KSPRaytracing",
                "The Deferred mod is not installed.\n\n" +
                "Ray traced shadows still work, but without Deferred KSP uses its stock forward rendering, which is much slower " +
                "and doesn't provide the surface normals ray traced shadows work best with.\n\n" +
                "Installing Deferred is strongly recommended. Set warnWithoutDeferred = false in KSPRaytracing.cfg to hide this message.",
                "OK", false, HighLogic.UISkin);
        }

        void OnDestroy()
        {
            GameEvents.onGUIApplicationLauncherReady.Remove(AddToolbarButton);
            RemoveToolbarButton();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded -= OnSceneLoadedNative;
            GameEvents.OnCameraChange.Remove(OnCameraChange);
            IVALightmap.Restore();
            SceneryLightmapper.Restore();
            DeferredSSR.Restore();
            ScattererOcean.Restore();
        }

        void Update()
        {
            // IVA view: the parts around the interior are left out of the scene, the interior shades itself
            CameraManager cameras = CameraManager.Instance;
            SceneSources.HideIvaShells = settings != null && settings.ivaShadows && settings.includeIVA && HighLogic.LoadedSceneIsFlight &&
                                         cameras != null && (cameras.currentCameraMode == CameraManager.CameraMode.IVA ||
                                                             cameras.currentCameraMode == CameraManager.CameraMode.Internal);

            NativePlugin.DrainLog();
            // Real time, not game time: also marks frames for the native GPU timer, which needs it to change every frame
            NativePlugin.SetTime(Time.realtimeSinceStartup);

            UpdateStats();

            // Our deferred reflections pass (the ray traced GI and reflections in the render) while they're applied, and
            // Deferred's SSR off while the flight camera's reflections are traced
            DeferredLighting.Update(RaytracingCamera.Active && RaytracingCamera.NativeMode &&
                                    (RaytracingCamera.ApplyGI || RaytracingCamera.ApplyReflections));
            DeferredSSR.Update(DeferredLighting.Installed && RaytracingCamera.ReflectionsAppliedFrame[0] >= Time.frameCount - 2);
            bool rtWater = RaytracingCamera.Active && RaytracingCamera.SurfaceModesAvailable &&
                           RaytracingCamera.OceanReflections;
            ScattererOcean.Update(rtWater || DeferredSSR.Off, rtWater);
            IVALightmap.Update();
            // The VAB's and SPH's interiors in the G-buffer while the GI is applied (our reflections pass installed)
            Shader.SetGlobalFloat("_RTReflectionsPassDebug", RaytracingCamera.ReflectionsPassDebug ? 1f : 0f);
            SceneryLightmapper.Update(RaytracingCamera.Active && RaytracingCamera.NativeMode && RaytracingCamera.ApplyGI && DeferredLighting.Installed);
        }

        void UpdateStats()
        {
            float frameMs = Time.unscaledDeltaTime * 1000f;
            statsFrameSum += frameMs;
            statsWorst = Mathf.Max(statsWorst, frameMs);
            statsFrames++;
            statsTime += Time.unscaledDeltaTime;

            // RTGI's main thread work since the last frame
            if (GIStats.Views > 0) statsGIFrames++;
            statsGISkyMs += GIStats.SkyMs;
            statsGIEnvironmentMs += GIStats.EnvironmentMs;
            statsGILightsMs += GIStats.LightsMs;
            statsGIPixels += GIStats.Pixels;
            statsReflectionPixels += GIStats.ReflectionPixels;
            statsGIViews += GIStats.Views;
            GIStats.Reset();

            // Per frame values summed, averaged at the end of the interval; sizes are the latest
            if (NativePlugin.GetStats(out NativePlugin.Stats stats))
            {
                statsSum.gpuTotalMs += stats.gpuTotalMs;
                statsSum.gpuMeshBuildsMs += stats.gpuMeshBuildsMs;
                statsSum.gpuSkinningMs += stats.gpuSkinningMs;
                statsSum.gpuTlasMs += stats.gpuTlasMs;
                statsSum.gpuShadowsMs += stats.gpuShadowsMs;
                statsSum.gpuDebugMs += stats.gpuDebugMs;
                statsSum.gpuDenoiseMs += stats.gpuDenoiseMs;
                statsSum.gpuGIMs += stats.gpuGIMs;
                statsSum.gpuGIDenoiseMs += stats.gpuGIDenoiseMs;
                statsSum.gpuGIUpsampleMs += stats.gpuGIUpsampleMs;
                statsSum.gpuReflectionsMs += stats.gpuReflectionsMs;
                statsSum.gpuReflectionsDenoiseMs += stats.gpuReflectionsDenoiseMs;
                statsSum.gpuReflectionsUpsampleMs += stats.gpuReflectionsUpsampleMs;
                statsSum.gpuGlassMs += stats.gpuGlassMs;
                statsSum.gpuGITraceMs += stats.gpuGITraceMs;
                statsSum.gpuGIShadeMs += stats.gpuGIShadeMs;
                statsSum.gpuReflectionsTraceMs += stats.gpuReflectionsTraceMs;
                statsSum.gpuReflectionsShadeMs += stats.gpuReflectionsShadeMs;
                statsSum.gpuGIScreenMs += stats.gpuGIScreenMs;
                statsSum.gpuReflectionsScreenMs += stats.gpuReflectionsScreenMs;
                statsSum.blasBuilds += stats.blasBuilds;
                statsSum.refits += stats.refits;
                statsSum.rebuilds += stats.rebuilds;
                statsSum.posed += stats.posed;
                statsUpdateMsSum += NativeScene.LastUpdateMs;
                statsNativeFrames++;
            }

            if (statsTime < StatsInterval) return;

            float average = statsFrameSum / statsFrames;
            statsText = $"{1000f / average:F0} FPS, {average:F1} ms (worst {statsWorst:F1} ms)";
            statRows = BuildStatRows(stats, statsNativeFrames, statsTime, out statMemoryStart);
            statsGISkyMs = statsGIEnvironmentMs = statsGILightsMs = 0;
            statsGIPixels = statsReflectionPixels = 0;
            statsGIViews = statsGIFrames = 0;

            statsTime = statsFrameSum = statsWorst = 0f;
            statsFrames = statsNativeFrames = 0;
            statsUpdateMsSum = 0;
            statsSum = default(NativePlugin.Stats);
        }

        static StatRow StatSection(string title, string total = "") => new StatRow { section = true, label = title, value = total };
        static StatRow Stat(string label, string value, string note = "", int indent = 0) => new StatRow { label = label, value = value, note = note, indent = indent };
        static string Ms(double ms) => $"{ms:F2} ms";

        // The split pipeline's two passes under the rays (RaytracingCamera.GIRays and ReflectionsRays .Split), when they ran. The RTGI's and
        // reflections' traces run side by side (so do their lighting passes): each one's time can include some of the other's
        static void AddSplitRows(List<StatRow> rows, float screen, float trace, float shade, double pixels)
        {
            if (trace <= 0f && shade <= 0f) return;
            if (screen > 0f) rows.Add(Stat("screen trace", Ms(screen), pixels > 0 ? $"{screen * 1e6 / pixels:F2} ns per pixel" : "", 2));
            rows.Add(Stat(screen > 0f ? "ray tracing (queued rays)" : "ray tracing", Ms(trace), pixels > 0 ? $"{trace * 1e6 / pixels:F2} ns per pixel" : "", 2));
            rows.Add(Stat("lighting", Ms(shade), pixels > 0 ? $"{shade * 1e6 / pixels:F2} ns per pixel" : "", 2));
        }

        // Averages over the interval (frames: with native stats), sizes and counts the latest
        // The timings first, then from memoryStart the Memory tab's rows
        List<StatRow> BuildStatRows(NativePlugin.Stats latest, int frames, float seconds, out int memoryStart)
        {
            var rows = new List<StatRow>();
            memoryStart = 0;
            if (frames <= 0) return rows;
            float n = frames;
            var s = statsSum;
            bool gi = statsGIFrames > 0;
            float giRays = (s.gpuGIMs + s.gpuGIScreenMs + s.gpuGITraceMs + s.gpuGIShadeMs) / n, giDenoise = s.gpuGIDenoiseMs / n, giUpsample = s.gpuGIUpsampleMs / n;
            float giTotal = giRays + giDenoise + giUpsample;
            double giPixels = gi ? statsGIPixels / (double)statsGIFrames : 0.0;
            float reflRays = (s.gpuReflectionsMs + s.gpuReflectionsScreenMs + s.gpuReflectionsTraceMs + s.gpuReflectionsShadeMs) / n, reflDenoise = s.gpuReflectionsDenoiseMs / n, reflUpsample = s.gpuReflectionsUpsampleMs / n;
            float reflTotal = reflRays + reflDenoise + reflUpsample;
            double reflPixels = gi ? statsReflectionPixels / (double)statsGIFrames : 0.0;

            // GPU: the plugin's passes, per frame
            rows.Add(StatSection("GPU", Ms(s.gpuTotalMs / n)));
            rows.Add(Stat("Shadow rays", Ms(s.gpuShadowsMs / n)));
            if (s.gpuDenoiseMs > 0f) rows.Add(Stat("SIGMA denoiser", Ms(s.gpuDenoiseMs / n)));
            bool rayReconstruction = Upscaling.RayReconstructing; // in the denoisers' place, in the upscale's cost
            if (giTotal > 0f)
            {
                rows.Add(Stat("RTGI", Ms(giTotal)));
                rows.Add(Stat("rays", Ms(giRays), giPixels > 0 ? $"{giRays * 1e6 / giPixels:F2} ns per pixel" : "", 1));
                AddSplitRows(rows, s.gpuGIScreenMs / n, s.gpuGITraceMs / n, s.gpuGIShadeMs / n, giPixels);
                rows.Add(Stat("denoiser", Ms(giDenoise), rayReconstruction ? "DLSS Ray Reconstruction" : RaytracingCamera.GIDenoiser.ToString(), 1));
                if (giUpsample > 0f) rows.Add(Stat("upsample", Ms(giUpsample), "", 1));
            }
            else
            {
                rows.Add(Stat("RTGI", "off", "not applied, no GI debug view"));
            }
            if (reflTotal > 0f)
            {
                rows.Add(Stat("RT reflections", Ms(reflTotal)));
                rows.Add(Stat("rays", Ms(reflRays), reflPixels > 0 ? $"{reflRays * 1e6 / reflPixels:F2} ns per pixel" : "", 1));
                AddSplitRows(rows, s.gpuReflectionsScreenMs / n, s.gpuReflectionsTraceMs / n, s.gpuReflectionsShadeMs / n, reflPixels);
                rows.Add(Stat("denoiser", Ms(reflDenoise), rayReconstruction ? "DLSS Ray Reconstruction" : RaytracingCamera.ReflectionsDenoiser.ToString(), 1));
                if (reflUpsample > 0f) rows.Add(Stat("upsample", Ms(reflUpsample), "", 1));
            }
            if (s.gpuGlassMs > 0f) rows.Add(Stat("RT glass reflections", Ms(s.gpuGlassMs / n), $"{NativeScene.GlassRenderers.Count} glass renderers"));
            rows.Add(Stat("TLAS build", Ms(s.gpuTlasMs / n)));
            rows.Add(Stat("Skinning", Ms(s.gpuSkinningMs / n), $"{s.posed / n:F0} posed, {s.refits / n:F0} refits, {s.rebuilds / n:F1} rebuilds"));
            rows.Add(Stat("Mesh BLAS builds", Ms(s.gpuMeshBuildsMs / n), $"{s.blasBuilds / n:F1} per frame"));
            if (s.gpuDebugMs > 0f) rows.Add(Stat("World debug view", Ms(s.gpuDebugMs / n)));

            // RTGI: what is traced
            if (gi)
            {
                rows.Add(StatSection("RTGI"));
                rows.Add(Stat("Resolution", (rayReconstruction ? RaytracingCamera.GIResolutionMode.Full : RaytracingCamera.GIResolution).ToString(), $"{statsGIViews / (float)statsGIFrames:F1} views"));
                rows.Add(Stat("Traced pixels", $"{giPixels / 1e6:F2} M", "per frame"));
                rows.Add(Stat("Bounce rays", $"{statsGIPixels / Mathf.Max(seconds, 1e-3f) / 1e6:F0} M/s"));
                if (statsReflectionPixels > 0)
                    rows.Add(Stat("Reflection rays", $"{statsReflectionPixels / Mathf.Max(seconds, 1e-3f) / 1e6:F0} M/s",
                                  (rayReconstruction ? RaytracingCamera.GIResolutionMode.Full : RaytracingCamera.ReflectionsResolution) + (DeferredSSR.Off ? ", Deferred's SSR off" : "")));
                rows.Add(Stat("Lights", $"{GILights.Count}", GILights.Enabled ? "point, spot, reentry" : "off"));
                rows.Add(Stat("Sky", RaytracingCamera.EffectiveGISky.ToString()));
            }

            // The tabs' costs: the RT world's is what keeps it up to date (TLAS, skinning, BLAS builds; the scene update
            // and, with the RTGI or reflections, their sky capture and lights on the CPU)
            costShadows = (s.gpuShadowsMs + s.gpuDenoiseMs) / n;
            costGI = giTotal;
            costReflections = reflTotal;
            costGlass = s.gpuGlassMs / n;
            costWorldGpu = (s.gpuTlasMs + s.gpuSkinningMs + s.gpuMeshBuildsMs) / n;
            costWorldCpu = (float)(statsUpdateMsSum / n + (gi ? (statsGIEnvironmentMs + statsGILightsMs) / statsGIFrames : 0.0));

            // CPU: the main thread's work, per frame
            double update = statsUpdateMsSum / n;
            double giCpu = gi ? (statsGIEnvironmentMs + statsGILightsMs) / statsGIFrames : 0.0;
            rows.Add(StatSection("CPU", Ms(update + giCpu)));
            rows.Add(Stat("Scene update", Ms(update), $"{NativeScene.SourceCount} renderers, {NativeScene.SkinnedSourceCount} skinned"));
            if (gi)
            {
                rows.Add(Stat("RTGI environment", Ms(statsGIEnvironmentMs / statsGIFrames), $"sky capture {statsGISkyMs / statsGIFrames:F2} ms"));
                rows.Add(Stat("RTGI lights", Ms(statsGILightsMs / statsGIFrames)));
            }
            rows.Add(Stat("Last scan", $"{NativeScene.LastScanMs:F1} ms", $"over {NativeScene.LastScanFrames} frames, collect {NativeScene.LastScanFindMs:F1} ms"));

            // Scene (the Memory tab from here)
            memoryStart = rows.Count;
            rows.Add(StatSection("Scene"));
            rows.Add(Stat("TLAS instances", $"{latest.tlasInstances}", latest.missingInstances > 0 ? $"{latest.missingInstances} waiting" : ""));
            rows.Add(Stat("Meshes", $"{latest.staticMeshes}", latest.pendingReadbacks > 0 ? $"{latest.pendingReadbacks} being read back" : ""));
            rows.Add(Stat("Skinned meshes", $"{latest.skinnedMeshes}", $"{latest.skinnedInstances} renderers"));
            rows.Add(Stat("Candidates", $"{NativeScene.LastScanRenderers}",
                          $"{SceneRenderers.GroupCount} groups, {SceneRenderers.SnapshotCount} snapshot, {SceneRenderers.TerrainCount} terrain"));

            // Memory
            rows.Add(StatSection("GPU memory", Megabytes(latest.staticGeometryBytes + latest.staticBlasBytes + latest.skinnedBytes + latest.tlasBytes + latest.textureBytes)));
            rows.Add(Stat("Textures", Megabytes(latest.textureBytes), "shared, GI and denoisers"));
            rows.Add(Stat("BLAS", Megabytes(latest.staticBlasBytes)));
            rows.Add(Stat("Geometry", Megabytes(latest.staticGeometryBytes)));
            rows.Add(Stat("Skinned", Megabytes(latest.skinnedBytes)));
            rows.Add(Stat("TLAS", Megabytes(latest.tlasBytes)));
            rows.Add(Stat("NVRHI pools", Megabytes(latest.uploadBytes + latest.scratchBytes),
                          $"upload {Megabytes(latest.uploadBytes)}, scratch {Megabytes(latest.scratchBytes)}"));
            rows.Add(Stat("KSP committed", Megabytes(latest.processCommitBytes), "whole process"));
            return rows;
        }

        // Master switch: off stops everything (no scene updates, no plugin events, no waits on D3D12) and, on D3D11,
        // releases the native D3D12 device; on again recreates it and everything is registered again
        void DrawMasterSwitch()
        {
            if (NativePlugin.ShuttingDown)
            {
                GUILayout.Label("Ray tracing: shutting down...");
                return;
            }

            GUILayout.BeginHorizontal();
            bool clicked = GUILayout.Button(RaytracingCamera.Suspended ? "Ray tracing: OFF (click to enable)" : "Ray tracing: ON (click to disable)");
            // Instant A/B: every effect out of the render, the device and the scene kept
            if (!RaytracingCamera.Suspended &&
                GUILayout.Button(RaytracingCamera.Bypassed ? "Effects: BYPASSED" : "Effects: ON", GUILayout.Width(140f)))
            {
                RaytracingCamera.Bypassed = !RaytracingCamera.Bypassed;
                Debug.Log($"[KSPRaytracing] Effects {(RaytracingCamera.Bypassed ? "bypassed" : "back on")}");
            }
            GUILayout.EndHorizontal();
            if (!clicked)
                return;

            if (!RaytracingCamera.Suspended)
            {
                RaytracingCamera.Suspended = true;
                ShadowMaskInjector.Release(); // off the sun light entirely, attached again when back on
                if (NativePlugin.Loaded)
                {
                    NativeScene.Suspend();
                    NativePlugin.ShutdownOnRenderThread();
                }
                Debug.Log("[KSPRaytracing] Ray tracing disabled");
            }
            else
            {
                if (NativePlugin.Loaded && !NativePlugin.Initialized)
                {
                    NativePlugin.Initialize(settings.nativeDebugLayer);
                    NativePlugin.SkinnedRefit = settings.nativeSkinnedRefit;
                    NativePlugin.Sigma = NativePlugin.Sigma;                                           // native settings again
                    NativePlugin.SendSigmaSettings();
                    NativeScene.ParallaxMinScatterSize = NativeScene.ParallaxMinScatterSize;
                    NativeScene.ParallaxMaxClutterInstances = NativeScene.ParallaxMaxClutterInstances;
                    NativeScene.ParallaxClutterDistance = NativeScene.ParallaxClutterDistance;
                }
                RaytracingCamera.Suspended = false;

                // A scene loaded while off has no ray traced cameras yet (they need the device)
                if (NativePlugin.Initialized)
                    OnSceneLoadedNative(new Scene(), LoadSceneMode.Single);
                Debug.Log("[KSPRaytracing] Ray tracing enabled");
            }
        }

        // SIGMA tuning, live (sent when changed); the split screen isn't saved, it's only for comparing
        void DrawSigmaSettings()
        {
            float plane = Stepper("SIGMA plane distance", NativePlugin.SigmaPlaneDistanceSensitivity, 0.005f, 0f, 0.2f, "{0:F3}");
            int frames = (int)Stepper("SIGMA stabilized frames", NativePlugin.SigmaMaxStabilizedFrames, 1f, 0f, 7f, "{0:F0}");
            float disocclusion = Stepper("SIGMA disocclusion", NativePlugin.SigmaDisocclusionThreshold, 0.0025f, 0.0025f, 0.05f, "{0:F4}");
            float split = Stepper("Split screen (noisy left)", NativePlugin.SigmaSplitScreen, 0.25f, 0f, 1f, "{0:F2}");

            if (plane != NativePlugin.SigmaPlaneDistanceSensitivity || frames != NativePlugin.SigmaMaxStabilizedFrames ||
                disocclusion != NativePlugin.SigmaDisocclusionThreshold || split != NativePlugin.SigmaSplitScreen)
            {
                NativePlugin.SigmaPlaneDistanceSensitivity = plane;
                NativePlugin.SigmaMaxStabilizedFrames = frames;
                NativePlugin.SigmaDisocclusionThreshold = disocclusion;
                NativePlugin.SigmaSplitScreen = split;
                NativePlugin.SendSigmaSettings();
            }
        }

        // Parallax scatter tuning, live (saved with the window's "Save settings")
        void DrawParallaxSettings()
        {
            Section("Parallax scatters");

            NativeScene.ParallaxMaxDistance = Stepper("Trees within", NativeScene.ParallaxMaxDistance, 500f, 0f, 20000f, "{0:F0} m");
            NativeScene.ParallaxClutterDistance = Stepper("Clutter within", NativeScene.ParallaxClutterDistance, 25f, 0f, 1000f, "{0:F0} m");
            NativeScene.ParallaxMaxClutterInstances = (int)Stepper("Clutter budget", NativeScene.ParallaxMaxClutterInstances, 10000f, 0f, 250000f, "{0:F0}");
            NativeScene.ParallaxMinScatterSize = Stepper("Min size", NativeScene.ParallaxMinScatterSize, 0.25f, 0f, 20f, "{0:F2} m");
            NativeScene.ParallaxMinScatterRange = Stepper("Tree range from", NativeScene.ParallaxMinScatterRange, 250f, 0f, 20000f, "{0:F0} m");
        }

        static float Stepper(string label, float value, float step, float min, float max, string format)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label + ": " + string.Format(format, value));
            if (GUILayout.Button("-", GUILayout.Width(25))) value = Mathf.Max(min, value - step);
            if (GUILayout.Button("+", GUILayout.Width(25))) value = Mathf.Min(max, value + step);
            GUILayout.EndHorizontal();
            return value;
        }

        static string Megabytes(long bytes) => $"{bytes / (1024.0 * 1024.0):F1} MB";

        // D3D11 + native plugin: KSP uses a single local camera, "Camera 00" (and "Main Camera" in the editors)
        void OnSceneLoadedNative(Scene scene, LoadSceneMode mode)
        {
            // Master switch off (no native device): the cameras are set up when it's switched on again
            if (!NativePlugin.Initialized)
                return;

            foreach (string name in new[] { "Camera 00", "Main Camera" })
                AddRaytracingCamera(Utils.FindCamera(name));
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // KSP merges the near and far local cameras into "Camera 00" on D3D11, but keeps them split on other APIs
            // (D3D12 included): then "Camera 01" is the far camera.
            AddRaytracingCamera(Utils.FindCamera("Camera 00"));
            AddRaytracingCamera(Utils.FindCamera("Camera 01"));

            // Editors
            AddRaytracingCamera(Utils.FindCamera("Main Camera"));
        }

        void AddRaytracingCamera(Camera camera)
        {
            if (camera != null && camera.GetComponent<RaytracingCamera>() == null)
            {
                camera.gameObject.AddComponent<RaytracingCamera>().Init(settings.layerMask, settings.maxDistance);
            }
        }

        void OnCameraChange(CameraManager.CameraMode cameraMode)
        {
            if (cameraMode != CameraManager.CameraMode.IVA) return;

            // The IVA camera renders the cockpit after the flight cameras, draw the debug view again on top of it
            Camera internalCamera = Utils.FindCamera("InternalCamera");
            if (internalCamera != null && internalCamera.GetComponent<RTWorldDebugOverlay>() == null)
                internalCamera.gameObject.AddComponent<RTWorldDebugOverlay>();

            // Its own shadow view, traced in the world (RaytracingCamera.internalSpace)
            if (settings.ivaShadows && settings.includeIVA && RaytracingCamera.NativeMode)
                AddRaytracingCamera(internalCamera);
        }

        void OnGUI()
        {
            bool guiKeyPressed = settings != null && Input.GetKey(settings.guiModifierKey1) && Input.GetKey(settings.guiModifierKey2) && Input.GetKey(settings.guiKey);

            if (guiKeyPressed && !guiKeyWasPressed)
                SetShowWindow(!showWindow);

            guiKeyWasPressed = guiKeyPressed;

            if (showWindow)
                windowRect = GUILayout.Window(windowId, windowRect, DrawWindow, $"KSPRaytracing {Assembly.GetExecutingAssembly().GetName().Version}");

            // Pick tool crosshair
            if (showWindow && RaytracingCamera.WorldDebugView && RaytracingCamera.NativeMode)
                GUI.Label(new Rect(Screen.width / 2 - 10, Screen.height / 2 - 12, 20, 24), "+", crosshairStyle ?? (crosshairStyle = new GUIStyle(GUI.skin.label) { fontSize = 20 }));
        }

        // Debug window: a header (master switch, frame rate), one tab at a time, the shader reloads and Close at the bottom
        enum Tab { Shadows, RTGI, Reflections, GlassWater, Shading, RTWorld, Upscaling, Timings, Memory }
        static readonly string[] TabNames = { "Shadows", "RTGI", "Reflections", "Glass, water", "Shading", "RT world", "Upscaling", "Timings", "Memory" };
        Tab tab = Tab.Shadows;
        GUIStyle sectionStyle;
        const float WindowWidth = 600f;

        void DrawWindow(int id)
        {
            GUILayout.BeginVertical(GUILayout.Width(WindowWidth));
            DrawMasterSwitch();
            if (RaytracingCamera.Suspended || NativePlugin.ShuttingDown)
            {
                DrawFooter(false);
                GUILayout.EndVertical();
                GUI.DragWindow();
                return;
            }

            string native = NativePlugin.Loaded ? (NativePlugin.Initialized ? "native D3D12 ready" : "native D3D12 failed, see KSP.log") : "Unity DXR";
            GUILayout.Label($"{statsText}   ({native})");

            bool supported = RaytracingCamera.IsSupported();
            if (!supported)
            {
                if (!settings.useRaytracedShadows)
                    GUILayout.Label("Ray traced shadows disabled\n(useRaytracedShadows = false in KSPRaytracing.cfg)");
                else if (!NativePlugin.Loaded)
                    GUILayout.Label("Ray tracing not supported\n(needs -force-d3d12 and a DXR GPU)");
            }
            else
            {
                Tab selected = (Tab)GUILayout.Toolbar((int)tab, TabNames);
                if (selected != tab)
                {
                    tab = selected;
                    windowRect.height = 0f; // shrink to the new tab
                }

                GUILayout.Space(4f);
                switch (tab)
                {
                    case Tab.Shadows: DrawShadowsTab(); break;
                    case Tab.RTGI: DrawRTGITab(); break;
                    case Tab.Reflections: DrawReflectionsTab(); break;
                    case Tab.GlassWater: DrawGlassWaterTab(); break;
                    case Tab.Shading: DrawShadingTab(); break;
                    case Tab.RTWorld: DrawRTWorldTab(); break;
                    case Tab.Upscaling: DrawUpscalingTab(); break;
                    case Tab.Timings: DrawStatsTab(0, statMemoryStart); break;
                    case Tab.Memory: DrawStatsTab(statMemoryStart, statRows.Count); break;
                }
            }

            GUILayout.Space(6f);
            DrawFooter(supported);
            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        // Every tab's settings (not the debug views) saved for the next start, or back to the defaults (KSPRaytracing.cfg's)
        void DrawFooter(bool reloads)
        {
            if (reloads)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Save settings"))
                    SavedSettings.Save();
                if (GUILayout.Button("Reset to defaults"))
                    SavedSettings.ResetToDefaults();
                GUILayout.EndHorizontal();
                if (SavedSettings.Status.Length > 0)
                    GUILayout.Label(SavedSettings.Status);
            }
            GUILayout.BeginHorizontal();
            if (reloads && GUILayout.Button("Reload shaders"))
                ShaderLoader.Load();
            if (reloads && RaytracingCamera.NativeMode && GUILayout.Button("Reload native shaders"))
                NativePlugin.ReloadShaders();
            if (GUILayout.Button("Close"))
                SetShowWindow(false);
            GUILayout.EndHorizontal();
        }

        void Section(string title)
        {
            if (sectionStyle == null)
                sectionStyle = new GUIStyle(GUI.skin.label) { richText = true };
            GUILayout.Space(4f);
            GUILayout.Label("<b>" + title + "</b>", sectionStyle);
        }

        static bool Toggle(string label, bool value) => GUILayout.Toggle(value, " " + label);

        // An enum setting: its value between previous / next arrows
        static T Cycle<T>(string label, T value) where T : struct => Cycle(label, value, (T[])Enum.GetValues(typeof(T)));

        static T Cycle<T>(string label, T value, T[] values) where T : struct
        {
            int index = Array.IndexOf(values, value);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {value}");
            if (GUILayout.Button("<", GUILayout.Width(25))) index = (index + values.Length - 1) % values.Length;
            if (GUILayout.Button(">", GUILayout.Width(25))) index = (index + 1) % values.Length;
            GUILayout.EndHorizontal();
            return values[index];
        }

        static int CycleIndex(string label, string[] names, int index)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {names[index]}");
            if (GUILayout.Button("<", GUILayout.Width(25))) index = (index + names.Length - 1) % names.Length;
            if (GUILayout.Button(">", GUILayout.Width(25))) index = (index + 1) % names.Length;
            GUILayout.EndHorizontal();
            return index;
        }

        // A value halved / doubled by its buttons
        static float Doubler(string label, float value, float min, float max, string format)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label + ": " + string.Format(format, value));
            if (GUILayout.Button("-", GUILayout.Width(25))) value = Mathf.Max(min, value * 0.5f);
            if (GUILayout.Button("+", GUILayout.Width(25))) value = Mathf.Min(max, value * 2f);
            GUILayout.EndHorizontal();
            return value;
        }

        // A feature's on/off switch, at the top of its tab: its state between the same previous / next arrows as the
        // denoisers' choice (either flips it)
        static bool Switch(string label, bool value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {(value ? "ON" : "OFF")}");
            if (GUILayout.Button("<", GUILayout.Width(25))) value = !value;
            if (GUILayout.Button(">", GUILayout.Width(25))) value = !value;
            GUILayout.EndHorizontal();
            return value;
        }

        // The Shading tab's models: Unity's (Deferred's lighting pass) or GGX lights; Lambert or EON (rough Oren-Nayar)
        enum SpecularModel { Unity, GGX }
        enum DiffuseModel { Lambert, EON }

        // The KSP shadow cascades: replaced by the RT shadows, or combined with them
        enum CascadesMode { Replaced, Combined }

        // The shadows' denoiser, chosen as the RTGI's and the reflections' are
        enum ShadowDenoiserMode { Off, SIGMA }

        // NRD's validation overlay for one of the denoised features
        static void NrdValidationToggle(RaytracingCamera.NrdValidationMode mode)
        {
            bool validation = Toggle("NRD validation overlay", RaytracingCamera.NrdValidation == mode);
            if (validation) RaytracingCamera.NrdValidation = mode;
            else if (RaytracingCamera.NrdValidation == mode) RaytracingCamera.NrdValidation = RaytracingCamera.NrdValidationMode.Off;
        }

        // A feature's GPU time (the Timings tab's average), under its switch
        static void Cost(string what, float ms)
        {
            if (ms >= 0f)
                GUILayout.Label(ms > 0f ? $"Cost: {ms:F2} ms GPU ({what})" : "Cost: none (not running)");
        }

        bool NeedsNative(string what)
        {
            if (RaytracingCamera.NativeMode) return false;
            GUILayout.Label(what + " needs the native D3D12 mode");
            return true;
        }

        // The RTGI's or the reflections' rays (their own settings)
        void DrawIndirectRays(RaytracingCamera.IndirectRays rays)
        {
            Section("Rays");
            rays.MaxDistance = Stepper("Ray length (beyond: the environment)", rays.MaxDistance, 50f, 50f, 10000f, "{0:F0} m");
            rays.Split = Toggle("Split trace and lighting passes", rays.Split);
            if (!rays.Split)
                return;
            rays.ScreenTrace = Toggle("Screen space trace before the ray tracing", rays.ScreenTrace);
            if (rays.ScreenTrace)
            {
                rays.ScreenTraceSteps = (int)Stepper("Screen trace steps", rays.ScreenTraceSteps, 4f, 4f, 64f, "{0:F0}");
                rays.ScreenTraceMaxDistance = Stepper("Screen trace reach", rays.ScreenTraceMaxDistance, 10f, 10f, 1000f, "{0:F0} m");
                rays.ScreenTraceThickness = Stepper("Screen trace thickness", rays.ScreenTraceThickness, 0.005f, 0.005f, 0.2f, "{0:P1} of the depth");
                rays.ScreenTraceEmission = Toggle("Screen hits' emission (short ray)", rays.ScreenTraceEmission);
            }
        }

        // On the tabs of the effects it denoises
        static void RayReconstructionNote(string settings)
        {
            if (Upscaling.RayReconstructing)
                GUILayout.Label($"DLSS Ray Reconstruction is on: one ray per pixel, no denoiser here (its settings, {settings}: for when it's off)");
        }

        void DrawShadowsTab()
        {
            RaytracingCamera.Enabled = Switch("Ray traced shadows", RaytracingCamera.Enabled);
            Cost("shadow rays and SIGMA", costShadows);
            RayReconstructionNote("samples");

            Section("Shadows");
            ShadowMaskInjector.Replace = Cycle("Shadow cascades", ShadowMaskInjector.Replace ? CascadesMode.Replaced : CascadesMode.Combined) == CascadesMode.Replaced;
            RaytracingCamera.TerminatorLift = Stepper("Terminator fix: lift off coarse facets (0: off)", RaytracingCamera.TerminatorLift, 0.01f, 0f, 0.5f, "{0:F2} m");
            if (RaytracingCamera.NativeMode)
            {
                RaytracingCamera.SunSizeScale = Stepper($"Sun size (radius {RaytracingCamera.SunAngularRadius * Mathf.Rad2Deg:F2}°)", RaytracingCamera.SunSizeScale, 0.25f, 0f, 8f, "x{0:F2}");
                if (!NativePlugin.Sigma) // the denoiser traces one ray per pixel
                    RaytracingCamera.ShadowSamples = (int)Stepper("Samples", RaytracingCamera.ShadowSamples, 1f, 1f, 32f, "{0:F0}");

                Section("Denoiser");
                ShadowDenoiserMode denoiser = Cycle("Denoiser", NativePlugin.Sigma ? ShadowDenoiserMode.SIGMA : ShadowDenoiserMode.Off);
                bool sigma = denoiser == ShadowDenoiserMode.SIGMA;
                if (sigma != NativePlugin.Sigma) NativePlugin.Sigma = sigma;
                if (NativePlugin.Sigma)
                    DrawSigmaSettings();
            }

            Section("Debug");
            RaytracingCamera.ShowRawMask = Toggle("Raw RT shadow mask", RaytracingCamera.ShowRawMask);
            if (RaytracingCamera.NativeMode)
            {
                string[] guideViews = { "off", "motion", "normals", "depth", "primary ray hit", "penumbra" };
                int guides = CycleIndex("Denoiser guides", guideViews, NativePlugin.GuideDebugMode);
                if (guides != NativePlugin.GuideDebugMode) NativePlugin.GuideDebugMode = guides;
            }
        }

        void DrawRTGITab()
        {
            if (NeedsNative("RTGI")) return;
            RaytracingCamera.ApplyGI = Switch("RTGI", RaytracingCamera.ApplyGI);
            Cost("rays and denoiser", costGI);
            RayReconstructionNote("resolution, checkerboard");
            if (!RaytracingCamera.SurfaceModesAvailable)
                GUILayout.Label("Needs rtgi (vertex data and materials)");
            if (RaytracingCamera.ApplyGI && !DeferredLighting.Installed)
                GUILayout.Label("Needs Deferred (its reflections pass)");

            Section("RTGI");
            RaytracingCamera.GIResolution = Cycle("Resolution (traced, denoised)", RaytracingCamera.GIResolution);
            RaytracingCamera.GICheckerboard = Toggle("Checkerboard (half the rays, needs the denoiser)", RaytracingCamera.GICheckerboard);
            RaytracingCamera.GIIVALightmap = Stepper("IVA baked lightmap kept", RaytracingCamera.GIIVALightmap, 0.05f, 0f, 1f, "{0:P0}");
            RaytracingCamera.GISceneryLightmap = Stepper($"VAB/SPH baked lightmap kept ({SceneryLightmapper.Count} materials)", RaytracingCamera.GISceneryLightmap, 0.05f, 0f, 1f, "{0:P0}");
            RaytracingCamera.GISceneryLightmapSources = Stepper("VAB/SPH lightmap kept whole above (windows, lamps)", RaytracingCamera.GISceneryLightmapSources, 0.1f, 0f, 8f, "{0:F1}");

            DrawIndirectRays(RaytracingCamera.GIRays);
            GUILayout.Label("Sky and lights: the RT world tab; shading at the hits: the Shading tab");

            Section("Denoiser");
            RaytracingCamera.GIDenoiser = Cycle("Denoiser", RaytracingCamera.GIDenoiser);
            if (RaytracingCamera.GIDenoiser != RaytracingCamera.GIDenoiserMode.Off)
            {
                RaytracingCamera.GIAccumulatedFrames = (int)Doubler("History", RaytracingCamera.GIAccumulatedFrames, 2f, 240f, "{0:F0} frames");
                RaytracingCamera.GIPrepassBlur = Stepper("Pre-blur", RaytracingCamera.GIPrepassBlur, 10f, 0f, 100f, "{0:F0} px");
                if (RaytracingCamera.GIDenoiser == RaytracingCamera.GIDenoiserMode.ReLAX || RaytracingCamera.GIDenoiser == RaytracingCamera.GIDenoiserMode.ReLAXSH)
                    RaytracingCamera.GIAntilag = Toggle("ReLAX antilag", RaytracingCamera.GIAntilag);
            }

            Section("Debug");
            bool giDebug = Toggle("Show the GI alone", RaytracingCamera.GIDebugView);
            if (giDebug && !RaytracingCamera.GIDebugView) RaytracingCamera.ReflectionsDebugView = RaytracingCamera.GlassDebugView = false; // one at a time
            RaytracingCamera.GIDebugView = giDebug;
            if (RaytracingCamera.GIDebugView)
            {
                RaytracingCamera.GIMode = Cycle("Shows", RaytracingCamera.GIMode);
                RaytracingCamera.GIExposure = Doubler("Exposure", RaytracingCamera.GIExposure, 1f / 64f, 64f, "{0:F2}");
                if (RaytracingCamera.GIRays.ScreenTraced)
                    GUILayout.Label("\"ScreenTrace\": green screen hit, orange ray traced after it, red ray traced alone, blue missed");
            }
            if (RaytracingCamera.GIDenoiser != RaytracingCamera.GIDenoiserMode.Off)
                NrdValidationToggle(RaytracingCamera.NrdValidationMode.RTGI);
            RaytracingCamera.ReflectionsPassDebug = Toggle("Reflections pass coverage (red: GI, green: range, blue: albedo)", RaytracingCamera.ReflectionsPassDebug);
        }

        void DrawReflectionsTab()
        {
            if (NeedsNative("RT reflections")) return;
            RaytracingCamera.ApplyReflections = Switch("RT reflections", RaytracingCamera.ApplyReflections);
            Cost("rays and denoiser", costReflections);
            RayReconstructionNote("resolution, checkerboard");
            if (!RaytracingCamera.SurfaceModesAvailable)
                GUILayout.Label("Needs rtgi (vertex data and materials)");
            if (RaytracingCamera.ApplyReflections && !DeferredLighting.Installed)
                GUILayout.Label("Needs Deferred (its reflections pass)");
            if (DeferredSSR.Off)
                GUILayout.Label("Deferred's SSR is off meanwhile");

            Section("Reflections");
            RaytracingCamera.ReflectionsResolution = Cycle("Resolution (traced, denoised)", RaytracingCamera.ReflectionsResolution);
            RaytracingCamera.ReflectionsCheckerboard = Toggle("Checkerboard (half the rays, needs the denoiser)", RaytracingCamera.ReflectionsCheckerboard);
            DrawIndirectRays(RaytracingCamera.ReflectionsRays);
            GUILayout.Label("Sky and lights: the RT world tab; surfaces: the Shading tab");

            Section("Denoiser");
            RaytracingCamera.ReflectionsDenoiser = Cycle("Denoiser", RaytracingCamera.ReflectionsDenoiser);
            if (RaytracingCamera.ReflectionsDenoiser != RaytracingCamera.ReflectionsDenoiserMode.Off)
            {
                RaytracingCamera.ReflectionsAccumulatedFrames = (int)Doubler("History", RaytracingCamera.ReflectionsAccumulatedFrames, 2f, 240f, "{0:F0} frames");
                RaytracingCamera.ReflectionsPrepassBlur = Stepper("Pre-blur", RaytracingCamera.ReflectionsPrepassBlur, 10f, 0f, 100f, "{0:F0} px");
                if (RaytracingCamera.ReflectionsDenoiser == RaytracingCamera.ReflectionsDenoiserMode.ReLAX || RaytracingCamera.ReflectionsDenoiser == RaytracingCamera.ReflectionsDenoiserMode.ReLAXSH)
                    RaytracingCamera.ReflectionsAntilag = Toggle("ReLAX antilag", RaytracingCamera.ReflectionsAntilag);
                if (RaytracingCamera.ReflectionsDenoiser == RaytracingCamera.ReflectionsDenoiserMode.ReLAXSH || RaytracingCamera.ReflectionsDenoiser == RaytracingCamera.ReflectionsDenoiserMode.ReBLURSH)
                {
                    RaytracingCamera.SpecularResolve = Cycle("SH resolve", RaytracingCamera.SpecularResolve);
                    if (RaytracingCamera.SpecularResolve != RaytracingCamera.SpecularResolveMode.NRD)
                        RaytracingCamera.SpecularResolveStrength = Stepper("SG resolve strength", RaytracingCamera.SpecularResolveStrength, 0.05f, 0f, 1f, "{0:P0}");
                }
            }

            Section("Debug");
            bool reflectionsDebug = Toggle("Show the reflections alone", RaytracingCamera.ReflectionsDebugView);
            if (reflectionsDebug && !RaytracingCamera.ReflectionsDebugView) RaytracingCamera.GIDebugView = RaytracingCamera.GlassDebugView = false; // one at a time
            RaytracingCamera.ReflectionsDebugView = reflectionsDebug;
            if (RaytracingCamera.ReflectionsDebugView)
            {
                RaytracingCamera.ReflectionsMode = Cycle("Shows", RaytracingCamera.ReflectionsMode);
                RaytracingCamera.GIExposure = Doubler("Exposure", RaytracingCamera.GIExposure, 1f / 64f, 64f, "{0:F2}");
                if (RaytracingCamera.ReflectionsRays.ScreenTraced)
                    GUILayout.Label("\"ScreenTrace\": green screen hit, orange ray traced after it, red ray traced alone, blue missed");
            }
            if (RaytracingCamera.ReflectionsDenoiser != RaytracingCamera.ReflectionsDenoiserMode.Off)
                NrdValidationToggle(RaytracingCamera.NrdValidationMode.Reflections);
        }

        void DrawGlassWaterTab()
        {
            if (NeedsNative("Glass and water reflections")) return;
            RaytracingCamera.GlassReflections = Switch("Glass reflections (visors, windows)", RaytracingCamera.GlassReflections);
            RaytracingCamera.OceanReflections = Switch("Water reflections (Scatterer's ocean)", RaytracingCamera.OceanReflections);
            RaytracingCamera.OceanShadows = Switch("Ray traced shadows on the water (Scatterer's ocean)", RaytracingCamera.OceanShadows);
            if (RaytracingCamera.OceanShadows && !RaytracingCamera.Enabled)
                GUILayout.Label("The ray traced shadows are off: the ocean keeps Scatterer's");
            else if (RaytracingCamera.OceanShadows && RaytracingCamera.OceanInView && !ScattererOceanSurface.ShadowsAvailable)
                GUILayout.Label("Not with this version of Scatterer: the ocean keeps its own shadows");
            Cost("mirror rays, water shadows", costGlass);

            Section("Glass and water");
            RayReconstructionNote("resolution");
            if (RaytracingCamera.GlassReflections || RaytracingCamera.OceanReflections)
                RaytracingCamera.GlassResolution = Cycle("Resolution (traced, mirror rays, not denoised)", RaytracingCamera.GlassResolution);
            if (RaytracingCamera.GlassReflections)
            {
                RaytracingCamera.GlassReflectance = Stepper("Glass reflectance at normal incidence", RaytracingCamera.GlassReflectance, 0.01f, 0f, 1f, "{0:F2}");
                GUILayout.Label($"{NativeScene.GlassRenderers.Count} glass renderers");
            }
            if (RaytracingCamera.OceanReflections)
            {
                RaytracingCamera.WaterReflectance = Stepper("Water reflectance at normal incidence", RaytracingCamera.WaterReflectance, 0.005f, 0f, 1f, "{0:F3}");
                GUILayout.Label(RaytracingCamera.OceanInView ? "Ocean in view (its waves' normals from Scatterer)" : "No Scatterer ocean in view");
                GUILayout.Label("Scatterer's own ocean SSR and sky reflections are off meanwhile");
            }
            GUILayout.Label("The ocean in the RT world: the RT world tab");

            Section("Debug");
            if (RaytracingCamera.GlassReflections || RaytracingCamera.OceanReflections)
            {
                bool glassDebug = Toggle("Show the glass and water reflections alone", RaytracingCamera.GlassDebugView);
                if (glassDebug && !RaytracingCamera.GlassDebugView) RaytracingCamera.GIDebugView = RaytracingCamera.ReflectionsDebugView = false; // one at a time
                RaytracingCamera.GlassDebugView = glassDebug;
                if (glassDebug) RaytracingCamera.GIExposure = Doubler("Exposure", RaytracingCamera.GIExposure, 1f / 64f, 64f, "{0:F2}");
            }
        }

        void DrawShadingTab()
        {
            // The render's lights (the rays' always use GGX); the diffuse model is the render's and the rays'
            DeferredLighting.GGXLights = Cycle("Specular shading model", DeferredLighting.GGXLights ? SpecularModel.GGX : SpecularModel.Unity) == SpecularModel.GGX;
            DeferredLighting.EonDiffuse = Cycle("Diffuse shading model", DeferredLighting.EonDiffuse ? DiffuseModel.EON : DiffuseModel.Lambert) == DiffuseModel.EON;
            if ((DeferredLighting.GGXLights || DeferredLighting.EonDiffuse) && !DeferredLighting.ShadingInstalled)
                GUILayout.Label("Needs Deferred (its lighting pass)");

            Section("Roughness");
            RaytracingCamera.RoughnessCurve = Stepper("Roughness curve (roughness ^ x, above 1 smoother)", RaytracingCamera.RoughnessCurve, 0.1f, 0.5f, 4f, "{0:F1}");
            RaytracingCamera.GroundRoughnessCurve = Stepper("Ground's roughness curve (terrain)", RaytracingCamera.GroundRoughnessCurve, 0.1f, 0.5f, 4f, "{0:F1}");

            Section("Hull windows");
            RaytracingCamera.WindowMirrors = Toggle("Dark glossy areas as mirrors (windows)", RaytracingCamera.WindowMirrors);
            if (RaytracingCamera.WindowMirrors)
            {
                RaytracingCamera.WindowSmoothnessThreshold = Stepper("Smoothness above", RaytracingCamera.WindowSmoothnessThreshold, 0.05f, 0f, 1f, "{0:F2}");
                RaytracingCamera.WindowAlbedoThreshold = Stepper("Albedo below", RaytracingCamera.WindowAlbedoThreshold, 0.025f, 0f, 1f, "{0:F3}");
                GUILayout.Label("Check with the reflections debug view's Smoothness or Roughness");
            }

            if (RaytracingCamera.NativeMode)
            {
                Section("At the rays' hits");
                RaytracingCamera.GISpecular = Toggle("Specular highlights (sun and lights)", RaytracingCamera.GISpecular);
            }

            Section("Debug");
            RaytracingCamera.ShowGroundMask = Toggle("Show the ground mask (green)", RaytracingCamera.ShowGroundMask);
        }

        void DrawRTWorldTab()
        {
            if (!RaytracingCamera.NativeMode)
            {
                Section("Skinned meshes");
                RaytracingScene.IncludeSkinned = Toggle("Skinned meshes", RaytracingScene.IncludeSkinned);

                // Skinned pose refresh interval, 0 = only when the scene is rebuilt (~every 2 s)
                if (RaytracingScene.IncludeSkinned)
                {
                    GUILayout.BeginHorizontal();
                    int skinnedFrames = RaytracingScene.SkinnedRefreshFrames;
                    GUILayout.Label(skinnedFrames > 0 ? $"Skinned refresh: {skinnedFrames} fr" : "Skinned refresh: ~2 s");
                    if (GUILayout.Button("-", GUILayout.Width(25)))
                        RaytracingScene.SkinnedRefreshFrames = Math.Max(0, skinnedFrames - 1);
                    if (GUILayout.Button("+", GUILayout.Width(25)))
                        RaytracingScene.SkinnedRefreshFrames = skinnedFrames + 1;
                    GUILayout.EndHorizontal();
                }
                DrawWorldDebug();
                return;
            }

            if (costWorldGpu >= 0f)
                GUILayout.Label($"Cost: {costWorldGpu:F2} ms GPU (TLAS, skinning, BLAS builds), {costWorldCpu:F2} ms CPU (scene update, sky capture, lights)");
            Section("Sky (the rays that miss)");
            RaytracingCamera.GISky = Cycle("Sky", RaytracingCamera.GISky);
            RaytracingCamera.GIMissAmbient = Stepper("Ambient added to misses", RaytracingCamera.GIMissAmbient, 0.01f, 0f, 0.5f, "{0:F2}");
            RaytracingCamera.GIMissAmbientBoostScale = Stepper("Plus KSP's ambient light boost times", RaytracingCamera.GIMissAmbientBoostScale, 0.05f, 0f, 1f, "{0:F2}");
            GUILayout.Label($"Misses' ambient now: {RaytracingCamera.MissAmbient:F3} (ambient light boost {GameSettings.AMBIENTLIGHT_BOOSTFACTOR:P0})");
            RaytracingCamera.GIEnvironmentFaceSize = (int)Doubler("Sky blur", RaytracingCamera.GIEnvironmentFaceSize, 1f, 256f, "{0:F0} px per face");

            Section("Lights");
            GILights.Enabled = Toggle($"Point, spot and reentry lights ({GILights.Count} in use)", GILights.Enabled);
            SurfaceLayers.Enabled = Toggle("Weathering layers lit with the hull", SurfaceLayers.Enabled);

            Section("Range");
            RaytracingCamera.RangeFadeStart = Stepper("RT effects fade out from (of the RT world's range, 0: never)", RaytracingCamera.RangeFadeStart, 0.05f, 0f, 0.95f, "{0:P0}");

            Section("Skinned meshes");
            NativeScene.IncludeSkinned = Toggle("Skinned meshes (kerbals, flags)", NativeScene.IncludeSkinned);
            if (NativeScene.IncludeSkinned)
            {
                bool refit = Toggle("Refit their BLAS (off: rebuild)", NativePlugin.SkinnedRefit);
                if (refit != NativePlugin.SkinnedRefit) NativePlugin.SkinnedRefit = refit;
                NativeScene.EditorSkinnedPerFrame = (int)Stepper("VAB/SPH: poses per frame (0: none)",
                    NativeScene.EditorSkinnedPerFrame, 1f, 0f, 64f, "{0:F0}");
            }

            Section("Water");
            NativeScene.IncludeWater = Toggle("Oceans (the planets' ocean quads)", NativeScene.IncludeWater);
            RaytracingCamera.OceanInWorld = Toggle("Scatterer's ocean (sea level sphere)", RaytracingCamera.OceanInWorld);

            if (NativeScene.ParallaxActive)
                DrawParallaxSettings();

            Section("IVA");
            RaytracingCamera.MaskBehindIVA = Toggle("Skip the outside behind the cockpit (all RT passes)", RaytracingCamera.MaskBehindIVA);
            if (RaytracingCamera.MaskBehindIVA && RaytracingCamera.IVAMaskActive)
                GUILayout.Label("Masked this frame");

            Section("Checks");
            // Logs the valid renderers the event based collection misses (one full scene search)
            if (GUILayout.Button("Check scene renderers (log)"))
                SceneRenderers.RequestCheck();

            DrawWorldDebug();
        }

        void DrawUpscalingTab()
        {
            if (NeedsNative("Upscaling")) return;
            Upscaling.Mode = Cycle("Upscaler", Upscaling.Mode);
            Upscaler upscaler = Upscaling.Current;
            if (upscaler == null)
            {
                GUILayout.Label("Upscales the 3D view (galaxy, scaled space, local, IVA); the UI stays at the display resolution");
                return;
            }
            string error = upscaler.Error;
            if (error.Length > 0)
            {
                GUILayout.Label($"{upscaler.Name} can't run here: {error}");
                return;
            }
            if (upscaler.Loading) GUILayout.Label($"{upscaler.Name} is starting...");
            UpscalerScaling scaling = upscaler.Supported(Upscaling.ScalingMode);
            UpscalerScaling chosen = Cycle($"Scaling (x{upscaler.Ratio(scaling):0.0#} per axis)", scaling, upscaler.Scalings);
            if (chosen != scaling) Upscaling.ScalingMode = scaling = chosen; // one it doesn't have is kept for the others
            string rayReconstructionError = upscaler.Ready ? upscaler.RayReconstructionError : "";
            if (upscaler.HasRayReconstruction)
            {
                Upscaling.RayReconstruction = Toggle("Ray Reconstruction (denoises the ray tracing too)", Upscaling.RayReconstruction);
                if (Upscaling.RayReconstruction)
                    GUILayout.Label(rayReconstructionError.Length > 0 ? $"Ray Reconstruction can't run here: {rayReconstructionError}"
                                    : Upscaling.RayReconstructing ? "In place of the shadows', RTGI's and reflections' denoisers, from one ray per pixel each"
                                    : "Not in this view: it needs the ray tracing and Deferred (upscaled only)");
                if (Upscaling.RayReconstruction && rayReconstructionError.Length == 0 && upscaler.RayReconstructionModels != null)
                {
                    upscaler.RayReconstructionModelIndex = CycleIndex("Ray Reconstruction model", upscaler.RayReconstructionModels, upscaler.RayReconstructionModelIndex);
                    GUILayout.Label(upscaler.RayReconstructionModelInfo);
                }
            }
            if (upscaler.Models != null && !(Upscaling.RayReconstructing && rayReconstructionError.Length == 0)) // Super Resolution's
            {
                upscaler.ModelIndex = CycleIndex("Model", upscaler.Models, upscaler.ModelIndex);
                GUILayout.Label(upscaler.ModelInfo(scaling));
            }
            GUILayout.Label(Upscaling.Active
                ? $"Cost: {NativePlugin.UpscaleGpuMs:F2} ms GPU (upscale)   {Upscaling.RenderSize.x}x{Upscaling.RenderSize.y} -> {Upscaling.DisplaySize.x}x{Upscaling.DisplaySize.y}"
                : "Not upscaling now (no main 3D camera in this scene)");

            string[] info = NativePlugin.UpscaleInfo();
            Section(upscaler.Name);
            GUILayout.Label($"Version: {info[0]}" + (info[1].Length > 0 ? $" (offered: {info[1]})" : ""));
            if (upscaler.HasSharpening)
                Upscaling.Sharpness = Stepper("Sharpening (0: off)", Upscaling.Sharpness, 0.05f, 0f, 1f, "{0:F2}");
            Upscaling.MipBias = Toggle($"Texture mip bias (sharper textures, as {upscaler.Vendor} recommends)", Upscaling.MipBias);
            if (Upscaling.MipBias)
            {
                upscaler.MipBiasOffset = Stepper($"Mip bias offset ({upscaler.Vendor}: {upscaler.RecommendedMipBiasOffset:0})", upscaler.MipBiasOffset, 0.25f, -2f, 1f, "{0:F2}");
                GUILayout.Label($"Mip bias: {Upscaling.AppliedMipBias:F2} on {Upscaling.BiasedTextures} textures");
            }

            Section("Debug");
            GUILayout.Label($"Upscales dispatched: {info[2]}, last result {info[3]} (0: OK), frames presented: {Upscaling.PresentedFrames}" +
                            (NativePlugin.RayReconstructed ? ", ray reconstructed" : ""));
            Upscaling.ShownInput = Cycle($"Show {upscaler.Name}'s inputs", Upscaling.ShownInput);
            if (upscaler.HasDebugView)
                Upscaling.DebugView = Toggle($"{upscaler.Name}'s debug view", Upscaling.DebugView);
        }

        // The RT world tab's bottom
        void DrawWorldDebug()
        {
            Section("Debug");
            RaytracingCamera.WorldDebugView = Toggle("RT world view", RaytracingCamera.WorldDebugView);
            if (RaytracingCamera.WorldDebugView)
            {
                RaytracingCamera.WorldDebugMode mode = Cycle("Mode", RaytracingCamera.DebugMode);
                if (mode != RaytracingCamera.DebugMode) RaytracingCamera.DebugMode = mode;
                RaytracingCamera.DebugGlassSeeThrough = Toggle("Glass panes as the shadow rays see them (through), else as the GI's (solid)", RaytracingCamera.DebugGlassSeeThrough);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Ray length: {RaytracingCamera.DebugMaxDistance:F0} m");
                if (GUILayout.Button("/2", GUILayout.Width(30))) RaytracingCamera.DebugMaxDistance = Mathf.Max(50f, RaytracingCamera.DebugMaxDistance * 0.5f);
                if (GUILayout.Button("x2", GUILayout.Width(30))) RaytracingCamera.DebugMaxDistance = Mathf.Min(100000f, RaytracingCamera.DebugMaxDistance * 2f);
                if (GUILayout.Button("RTGI's")) RaytracingCamera.DebugMaxDistance = RaytracingCamera.GIRays.MaxDistance;
                if (GUILayout.Button("Reflections'")) RaytracingCamera.DebugMaxDistance = RaytracingCamera.ReflectionsRays.MaxDistance;
                if (GUILayout.Button("100 km")) RaytracingCamera.DebugMaxDistance = 100000f;
                GUILayout.EndHorizontal();
                if (RaytracingCamera.DebugMode <= RaytracingCamera.WorldDebugMode.Smoothness && !RaytracingCamera.SurfaceModesAvailable)
                    GUILayout.Label("Needs native mode with rtgi: showing SunShadow");
                if (RaytracingCamera.DebugMode == RaytracingCamera.WorldDebugMode.Categories)
                    GUILayout.Label("Terrain: green, Parts: grey, Kerbals: orange,\nIVA: magenta, Scenery: blue, Other: yellow,\nSkinned: cyan, Water: navy");

                // Object at the crosshair (screen center), also logged
                if (RaytracingCamera.NativeMode)
                {
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Pick center"))
                        RaytracingCamera.PickRequested = true;
                    if (GUILayout.Button("Pick shadow caster at center"))
                        RaytracingCamera.PickShadowRequested = true;
                    GUILayout.EndHorizontal();
                    if (RaytracingCamera.LastPick.Length > 0)
                        GUILayout.Label(RaytracingCamera.LastPick, GUILayout.MaxWidth(WindowWidth));
                }
            }
            if (RaytracingCamera.NativeMode && RaytracingCamera.MaskBehindIVA)
                RaytracingCamera.ShowIVAMask = Toggle("Show the IVA mask (red: outside skipped, yellow: margin)", RaytracingCamera.ShowIVAMask);
        }

        // statRows from start to end (exclusive)
        void DrawStatsTab(int start, int end)
        {
            if (statRows.Count == 0)
            {
                GUILayout.Label("No native stats yet");
                return;
            }

            if (statValueStyle == null)
            {
                statValueStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleRight, wordWrap = false };
                statSectionValueStyle = new GUIStyle(statValueStyle) { richText = true };
                statNoteStyle = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = false, clipping = TextClipping.Clip };
            }
            if (sectionStyle == null)
                sectionStyle = new GUIStyle(GUI.skin.label) { richText = true };

            const float labelWidth = 150f, valueWidth = 75f, indentWidth = 14f;
            for (int i = start; i < end; i++)
            {
                StatRow row = statRows[i];
                GUILayout.BeginHorizontal();
                if (row.section)
                {
                    GUILayout.Label("<b>" + row.label + "</b>", sectionStyle, GUILayout.Width(labelWidth + 8f));
                    GUILayout.Label(row.value.Length > 0 ? "<b>" + row.value + "</b>" : "", statSectionValueStyle, GUILayout.Width(valueWidth));
                }
                else
                {
                    float indent = 8f + row.indent * indentWidth;
                    GUILayout.Space(indent);
                    GUILayout.Label(row.label, GUILayout.Width(labelWidth - indent + 8f));
                    GUILayout.Label(row.value, statValueStyle, GUILayout.Width(valueWidth));
                    GUILayout.Space(8f);
                    if (row.note.Length > 0) GUILayout.Label("<color=#9a9a9a>" + row.note + "</color>", statNoteStyle);
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }
        }
    }
}
