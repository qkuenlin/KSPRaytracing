using System;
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
        NativePlugin.Stats statsSum;
        string statsText = "", statsDetails = "";
        bool showStats = true;
        GUIStyle crosshairStyle;

        void Start()
        {
            DontDestroyOnLoad(this);

            settings = Settings.Load();
            windowId = UnityEngine.Random.Range(int.MinValue, int.MaxValue);

            RaytracingScene.MinPixelSize = settings.minPixelSize;
            RaytracingScene.IncludeInternals = settings.includeIVA;
            RaytracingScene.IncludeSkinned = settings.includeSkinned;
            NativeScene.IncludeSkinned = settings.nativeIncludeSkinned;
            NativeScene.ParallaxMinScatterSize = settings.parallaxMinScatterSize;
            RaytracingScene.SkinnedRefreshFrames = settings.skinnedRefreshFrames;
            ShadowMaskInjector.Replace = settings.replaceShadowCascades;
            SceneSources.SetShadowlessMeshes(settings.shadowlessMeshes);
            NativeScene.VertexDataForAll = settings.rtgi;
            NativeScene.GlassMaterials.Clear();
            foreach (string name in (settings.glassMaterials ?? "").Split(','))
                if (name.Trim().Length > 0) NativeScene.GlassMaterials.Add(name.Trim());

            if (!settings.useRaytracedShadows)
            {
                Debug.Log("[KSPRaytracing] Disabled in settings");
                return;
            }

            WarnIfDeferredMissing();

            // D3D11: ray tracing on a separate D3D12 device through the native plugin (docs/D3D12Interop.md).
            // M3: ray traced shadows from the plugin's own scene, and the interop test pattern (debug window).
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
            {
                if (NativePlugin.Initialize(settings.nativeDebugLayer))
                {
                    NativePlugin.SkinnedRefit = settings.nativeSkinnedRefit;
                    RaytracedShadows.SunSizeScale = settings.sunSizeScale;
                    RaytracedShadows.ShadowSamples = settings.shadowSamples;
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
                    SceneManager.sceneLoaded += OnSceneLoadedNative;
                    GameEvents.OnCameraChange.Add(OnCameraChange);
                    OnSceneLoadedNative(new Scene(), LoadSceneMode.Single);
                }
                return;
            }

            if (!RaytracedShadows.IsSupported())
            {
                Debug.Log($"[KSPRaytracing] Ray tracing not supported on this device ({SystemInfo.graphicsDeviceVersion}), start KSP with -force-d3d12 on a DXR capable GPU");
                return;
            }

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
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded -= OnSceneLoadedNative;
            GameEvents.OnCameraChange.Remove(OnCameraChange);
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
        }

        void UpdateStats()
        {
            float frameMs = Time.unscaledDeltaTime * 1000f;
            statsFrameSum += frameMs;
            statsWorst = Mathf.Max(statsWorst, frameMs);
            statsFrames++;
            statsTime += Time.unscaledDeltaTime;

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
            statsDetails = statsNativeFrames > 0 ? FormatNativeStats(stats, statsNativeFrames) : "";

            statsTime = statsFrameSum = statsWorst = 0f;
            statsFrames = statsNativeFrames = 0;
            statsUpdateMsSum = 0;
            statsSum = default(NativePlugin.Stats);
        }

        string FormatNativeStats(NativePlugin.Stats latest, int frames)
        {
            float n = frames;
            var s = statsSum;

            return
                $"Native GPU: {s.gpuTotalMs / n:F2} ms\n" +
                $"  shadow rays {s.gpuShadowsMs / n:F2}, TLAS {s.gpuTlasMs / n:F2}\n" +
                $"  skinning + refit {s.gpuSkinningMs / n:F2} ({s.posed / n:F0} posed: {s.refits / n:F0} refits, {s.rebuilds / n:F1} rebuilds)\n" +
                $"  mesh BLAS builds {s.gpuMeshBuildsMs / n:F2} ({s.blasBuilds / n:F1} per frame)" +
                (s.gpuDebugMs > 0f ? $"\n  world debug view {s.gpuDebugMs / n:F2}" : "") +
                (s.gpuDenoiseMs > 0f ? $"\n  SIGMA denoiser {s.gpuDenoiseMs / n:F2}" : "") + "\n" +
                $"Scene: {latest.tlasInstances} instances in the TLAS" + (latest.missingInstances > 0 ? $" ({latest.missingInstances} waiting)" : "") + "\n" +
                $"  {latest.staticMeshes} meshes, {latest.skinnedMeshes} skinned meshes for {latest.skinnedInstances} skinned renderers" +
                (latest.pendingReadbacks > 0 ? $"\n  {latest.pendingReadbacks} meshes being read back" : "") + "\n" +
                $"CPU: update {statsUpdateMsSum / n:F2} ms per frame ({NativeScene.SourceCount} renderers, {NativeScene.SkinnedSourceCount} skinned)\n" +
                $"  scan {NativeScene.LastScanMs:F1} ms over {NativeScene.LastScanFrames} frames (collect {NativeScene.LastScanFindMs:F1} ms, {NativeScene.LastScanRenderers} candidates)\n" +
                $"  candidates: {SceneRenderers.GroupCount} groups, {SceneRenderers.SnapshotCount} scene snapshot, {SceneRenderers.TerrainCount} terrain quads\n" +
                $"GPU memory: {Megabytes(latest.staticGeometryBytes + latest.staticBlasBytes + latest.skinnedBytes + latest.tlasBytes + latest.textureBytes)}\n" +
                $"  BLAS {Megabytes(latest.staticBlasBytes)}, geometry {Megabytes(latest.staticGeometryBytes)}, skinned {Megabytes(latest.skinnedBytes)}\n" +
                $"  TLAS {Megabytes(latest.tlasBytes)}, shared textures {Megabytes(latest.textureBytes)}\n" +
                $"  NVRHI upload {Megabytes(latest.uploadBytes)}, scratch {Megabytes(latest.scratchBytes)}\n" +
                $"KSP committed memory: {Megabytes(latest.processCommitBytes)}";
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

            if (!GUILayout.Button(RaytracedShadows.Suspended ? "Ray tracing: OFF (click to enable)" : "Ray tracing: ON (click to disable)"))
                return;

            if (!RaytracedShadows.Suspended)
            {
                RaytracedShadows.Suspended = true;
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
                RaytracedShadows.Suspended = false;

                // A scene loaded while off has no ray traced cameras yet (they need the device)
                if (NativePlugin.Initialized)
                    OnSceneLoadedNative(new Scene(), LoadSceneMode.Single);
                Debug.Log("[KSPRaytracing] Ray tracing enabled");
            }
        }

        // Soft shadows, live; "Save" writes them to KSPRaytracing.cfg
        void DrawSoftShadowSettings()
        {
            GUILayout.Label($"Soft shadows (sun radius {RaytracedShadows.SunAngularRadius * Mathf.Rad2Deg:F2}°)");
            RaytracedShadows.SunSizeScale = Stepper("Sun size", RaytracedShadows.SunSizeScale, 0.25f, 0f, 8f, "x{0:F2}");
            if (!NativePlugin.Sigma) // the denoiser traces one ray per pixel
                RaytracedShadows.ShadowSamples = (int)Stepper("Samples", RaytracedShadows.ShadowSamples, 1f, 1f, 32f, "{0:F0}");
            else
                DrawSigmaSettings();

            if (GUILayout.Button("Save soft shadow settings"))
            {
                settings.sunSizeScale = RaytracedShadows.SunSizeScale;
                settings.shadowSamples = RaytracedShadows.ShadowSamples;
                settings.shadowDenoiser = NativePlugin.Sigma;
                settings.sigmaPlaneDistanceSensitivity = NativePlugin.SigmaPlaneDistanceSensitivity;
                settings.sigmaMaxStabilizedFrames = NativePlugin.SigmaMaxStabilizedFrames;
                settings.sigmaDisocclusionThreshold = NativePlugin.SigmaDisocclusionThreshold;
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                settings.Save(new System.Collections.Generic.Dictionary<string, string>
                {
                    ["sunSizeScale"] = settings.sunSizeScale.ToString(culture),
                    ["shadowSamples"] = settings.shadowSamples.ToString(culture),
                    ["shadowDenoiser"] = settings.shadowDenoiser ? "true" : "false",
                    ["sigmaPlaneDistanceSensitivity"] = settings.sigmaPlaneDistanceSensitivity.ToString(culture),
                    ["sigmaMaxStabilizedFrames"] = settings.sigmaMaxStabilizedFrames.ToString(culture),
                    ["sigmaDisocclusionThreshold"] = settings.sigmaDisocclusionThreshold.ToString(culture),
                });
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

        // Parallax scatter tuning, live; "Save settings" writes the values to KSPRaytracing.cfg
        void DrawParallaxSettings()
        {
            GUILayout.Label("Parallax scatters");

            NativeScene.ParallaxMaxDistance = Stepper("Trees within", NativeScene.ParallaxMaxDistance, 500f, 0f, 20000f, "{0:F0} m");
            NativeScene.ParallaxClutterDistance = Stepper("Clutter within", NativeScene.ParallaxClutterDistance, 25f, 0f, 1000f, "{0:F0} m");
            NativeScene.ParallaxMaxClutterInstances = (int)Stepper("Clutter budget", NativeScene.ParallaxMaxClutterInstances, 10000f, 0f, 250000f, "{0:F0}");
            NativeScene.ParallaxMinScatterSize = Stepper("Min size", NativeScene.ParallaxMinScatterSize, 0.25f, 0f, 20f, "{0:F2} m");
            NativeScene.ParallaxMinScatterRange = Stepper("Tree range from", NativeScene.ParallaxMinScatterRange, 250f, 0f, 20000f, "{0:F0} m");

            if (GUILayout.Button("Save settings"))
            {
                settings.parallaxMaxDistance = NativeScene.ParallaxMaxDistance;
                settings.parallaxClutterDistance = NativeScene.ParallaxClutterDistance;
                settings.parallaxMaxClutterInstances = NativeScene.ParallaxMaxClutterInstances;
                settings.parallaxMinScatterSize = NativeScene.ParallaxMinScatterSize;
                settings.parallaxMinScatterRange = NativeScene.ParallaxMinScatterRange;

                var culture = System.Globalization.CultureInfo.InvariantCulture;
                settings.Save(new System.Collections.Generic.Dictionary<string, string>
                {
                    ["parallaxMaxDistance"] = settings.parallaxMaxDistance.ToString(culture),
                    ["parallaxClutterDistance"] = settings.parallaxClutterDistance.ToString(culture),
                    ["parallaxMaxClutterInstances"] = settings.parallaxMaxClutterInstances.ToString(culture),
                    ["parallaxMinScatterSize"] = settings.parallaxMinScatterSize.ToString(culture),
                    ["parallaxMinScatterRange"] = settings.parallaxMinScatterRange.ToString(culture),
                });
            }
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
            Debug.Log("[KSPRaytracing] Cameras: " + string.Join(", ", Camera.allCameras.Select(c => $"{c.name} (depth {c.depth})")));

            // Master switch off (no native device): the cameras are set up when it's switched on again
            if (!NativePlugin.Initialized)
                return;

            bool added = false;
            foreach (string name in new[] { "Camera 00", "Main Camera" })
            {
                Camera camera = Utils.FindCamera(name);
                if (camera != null)
                {
                    AddRaytracedShadows(camera);
                    if (camera.GetComponent<NativeTestPattern>() == null)
                        camera.gameObject.AddComponent<NativeTestPattern>();
                    added = true;
                }
            }

            // Other scenes (main menu): Unity's main camera, for the interop test pattern
            if (!added && Camera.main != null && Camera.main.GetComponent<NativeTestPattern>() == null)
                Camera.main.gameObject.AddComponent<NativeTestPattern>();
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // KSP merges the near and far local cameras into "Camera 00" on D3D11, but keeps them split on other APIs
            // (D3D12 included): then "Camera 01" is the far camera.
            AddRaytracedShadows(Utils.FindCamera("Camera 00"));
            AddRaytracedShadows(Utils.FindCamera("Camera 01"));

            // Editors
            AddRaytracedShadows(Utils.FindCamera("Main Camera"));
        }

        void AddRaytracedShadows(Camera camera)
        {
            if (camera != null && camera.GetComponent<RaytracedShadows>() == null)
            {
                camera.gameObject.AddComponent<RaytracedShadows>().Init(settings.layerMask, settings.maxDistance);
            }
        }

        void OnCameraChange(CameraManager.CameraMode cameraMode)
        {
            if (cameraMode != CameraManager.CameraMode.IVA) return;

            // The IVA camera renders the cockpit after the flight cameras, draw the debug view again on top of it
            Camera internalCamera = Utils.FindCamera("InternalCamera");
            if (internalCamera != null && internalCamera.GetComponent<RTWorldDebugOverlay>() == null)
                internalCamera.gameObject.AddComponent<RTWorldDebugOverlay>();

            // Its own shadow view, traced in the world (RaytracedShadows.internalSpace)
            if (settings.ivaShadows && settings.includeIVA && RaytracedShadows.NativeMode)
                AddRaytracedShadows(internalCamera);
        }

        void OnGUI()
        {
            bool guiKeyPressed = settings != null && Input.GetKey(settings.guiModifierKey1) && Input.GetKey(settings.guiModifierKey2) && Input.GetKey(settings.guiKey);

            if (guiKeyPressed && !guiKeyWasPressed)
                showWindow = !showWindow;

            guiKeyWasPressed = guiKeyPressed;

            if (showWindow)
                windowRect = GUILayout.Window(windowId, windowRect, DrawWindow, $"KSPRaytracing {Assembly.GetExecutingAssembly().GetName().Version}");

            // Pick tool crosshair
            if (showWindow && RaytracedShadows.WorldDebugView && RaytracedShadows.NativeMode)
                GUI.Label(new Rect(Screen.width / 2 - 10, Screen.height / 2 - 12, 20, 24), "+", crosshairStyle ?? (crosshairStyle = new GUIStyle(GUI.skin.label) { fontSize = 20 }));
        }

        void DrawWindow(int id)
        {
            DrawMasterSwitch();
            if (RaytracedShadows.Suspended || NativePlugin.ShuttingDown)
            {
                if (GUILayout.Button("Close"))
                    showWindow = false;
                GUI.DragWindow();
                return;
            }

            GUILayout.Label(statsText);

            if (statsDetails.Length > 0)
            {
                if (GUILayout.Button(showStats ? "Stats: shown" : "Stats: hidden"))
                    showStats = !showStats;
                if (showStats)
                    GUILayout.Label(statsDetails);
            }

            if (NativePlugin.Loaded)
            {
                GUILayout.Label("Native D3D12: " + (NativePlugin.Initialized ? "ready" : "failed, see KSP.log"));

                if (NativePlugin.Initialized && GUILayout.Button(NativeTestPattern.Show ? "Native test pattern: on" : "Native test pattern: off"))
                    NativeTestPattern.Show = !NativeTestPattern.Show;
            }

            if (!RaytracedShadows.IsSupported())
            {
                if (!settings.useRaytracedShadows)
                    GUILayout.Label("Ray traced shadows disabled\n(useRaytracedShadows = false in KSPRaytracing.cfg)");
                else if (!NativePlugin.Loaded)
                    GUILayout.Label("Ray tracing not supported\n(needs -force-d3d12 and a DXR GPU)");
            }
            else
            {
                if (GUILayout.Button(RaytracedShadows.Enabled ? "Ray traced shadows: on" : "Ray traced shadows: off"))
                    RaytracedShadows.Enabled = !RaytracedShadows.Enabled;

                if (GUILayout.Button(ShadowMaskInjector.Replace ? "Shadow cascades: replaced" : "Shadow cascades: combined"))
                    ShadowMaskInjector.Replace = !ShadowMaskInjector.Replace;

                if (GUILayout.Button(RaytracedShadows.ShowRawMask ? "Raw RT shadow mask: on" : "Raw RT shadow mask: off"))
                    RaytracedShadows.ShowRawMask = !RaytracedShadows.ShowRawMask;

                if (RaytracedShadows.NativeMode)
                {
                    if (GUILayout.Button(NativeScene.IncludeSkinned ? "Skinned meshes: on" : "Skinned meshes: off"))
                        NativeScene.IncludeSkinned = !NativeScene.IncludeSkinned;

                    if (NativeScene.IncludeSkinned && GUILayout.Button(NativePlugin.SkinnedRefit ? "Skinned BLAS: refit" : "Skinned BLAS: rebuild"))
                        NativePlugin.SkinnedRefit = !NativePlugin.SkinnedRefit;

                    DrawSoftShadowSettings();

                    // Denoiser guides shown in place of the shadow mask
                    if (GUILayout.Button(NativePlugin.Sigma ? "Denoiser (SIGMA): on" : "Denoiser (SIGMA): off"))
                        NativePlugin.Sigma = !NativePlugin.Sigma;

                    string[] guideViews = { "off", "motion", "normals", "depth", "primary ray hit", "penumbra" };
                    if (GUILayout.Button("Denoiser guides view: " + guideViews[NativePlugin.GuideDebugMode]))
                        NativePlugin.GuideDebugMode = (NativePlugin.GuideDebugMode + 1) % guideViews.Length;

                    // Logs the valid renderers the event based collection misses (one full scene search)
                    if (GUILayout.Button("Check scene renderers"))
                        SceneRenderers.RequestCheck();

                    if (NativeScene.ParallaxActive)
                        DrawParallaxSettings();
                }
                else
                {
                    if (GUILayout.Button(RaytracingScene.IncludeSkinned ? "Skinned meshes: on" : "Skinned meshes: off"))
                        RaytracingScene.IncludeSkinned = !RaytracingScene.IncludeSkinned;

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
                }

                if (GUILayout.Button(RaytracedShadows.WorldDebugView ? "RT world view: on" : "RT world view: off"))
                    RaytracedShadows.WorldDebugView = !RaytracedShadows.WorldDebugView;

                if (RaytracedShadows.WorldDebugView)
                {
                    if (GUILayout.Button("RT view mode: " + RaytracedShadows.DebugMode))
                    {
                        int count = Enum.GetValues(typeof(RaytracedShadows.WorldDebugMode)).Length;
                        RaytracedShadows.DebugMode = (RaytracedShadows.WorldDebugMode)(((int)RaytracedShadows.DebugMode + 1) % count);
                    }

                    if (RaytracedShadows.DebugMode <= RaytracedShadows.WorldDebugMode.Smoothness && !RaytracedShadows.SurfaceModesAvailable)
                        GUILayout.Label("Needs native mode with rtgi: showing SunShadow");
                    if (RaytracedShadows.DebugMode == RaytracedShadows.WorldDebugMode.Categories)
                        GUILayout.Label("Terrain: green, Parts: grey, Kerbals: orange,\nIVA: magenta, Scenery: blue, Other: yellow,\nSkinned: cyan");

                    // Object at the crosshair (screen center), also logged
                    if (RaytracedShadows.NativeMode)
                    {
                        if (GUILayout.Button("Pick center"))
                            RaytracedShadows.PickRequested = true;
                        if (GUILayout.Button("Pick shadow caster at center"))
                            RaytracedShadows.PickShadowRequested = true;
                        if (RaytracedShadows.LastPick.Length > 0)
                            GUILayout.Label(RaytracedShadows.LastPick, GUILayout.MaxWidth(400));
                    }
                }

                if (GUILayout.Button("Reload shaders"))
                    ShaderLoader.Load();
                if (RaytracedShadows.NativeMode && GUILayout.Button("Reload native shaders"))
                    NativePlugin.ReloadShaders();
            }

            if (GUILayout.Button("Close"))
                showWindow = false;

            GUI.DragWindow();
        }
    }
}
