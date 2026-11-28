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

        void Start()
        {
            DontDestroyOnLoad(this);

            settings = Settings.Load();
            windowId = UnityEngine.Random.Range(int.MinValue, int.MaxValue);

            RaytracingScene.MinPixelSize = settings.minPixelSize;
            RaytracingScene.IncludeInternals = settings.includeIVA;
            RaytracingScene.IncludeSkinned = settings.includeSkinned;
            NativeScene.IncludeSkinned = settings.nativeIncludeSkinned;
            RaytracingScene.SkinnedRefreshFrames = settings.skinnedRefreshFrames;
            ShadowMaskInjector.Replace = settings.replaceShadowCascades;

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
            NativePlugin.DrainLog();
            NativePlugin.SetTime(Time.time);
        }

        // D3D11 + native plugin: KSP uses a single local camera, "Camera 00" (and "Main Camera" in the editors)
        void OnSceneLoadedNative(Scene scene, LoadSceneMode mode)
        {
            Debug.Log("[KSPRaytracing] Cameras: " + string.Join(", ", Camera.allCameras.Select(c => $"{c.name} (depth {c.depth})")));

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
        }

        void OnGUI()
        {
            bool guiKeyPressed = settings != null && Input.GetKey(settings.guiModifierKey1) && Input.GetKey(settings.guiModifierKey2) && Input.GetKey(settings.guiKey);

            if (guiKeyPressed && !guiKeyWasPressed)
                showWindow = !showWindow;

            guiKeyWasPressed = guiKeyPressed;

            if (showWindow)
                windowRect = GUILayout.Window(windowId, windowRect, DrawWindow, $"KSPRaytracing {Assembly.GetExecutingAssembly().GetName().Version}");
        }

        void DrawWindow(int id)
        {
            if (NativePlugin.Loaded)
            {
                GUILayout.Label("Native D3D12: " + (NativePlugin.Initialized ? "ready" : "failed, see KSP.log"));

                if (NativePlugin.Initialized && GUILayout.Button(NativeTestPattern.Show ? "Native test pattern: on" : "Native test pattern: off"))
                    NativeTestPattern.Show = !NativeTestPattern.Show;
            }

            if (!RaytracedShadows.IsSupported())
            {
                if (!NativePlugin.Loaded)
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

                    if (RaytracedShadows.DebugMode == RaytracedShadows.WorldDebugMode.Categories)
                        GUILayout.Label("Terrain: green, Parts: grey, Kerbals: orange,\nIVA: magenta, Scenery: blue, Other: yellow,\nSkinned: cyan");
                }

                if (GUILayout.Button("Reload shaders"))
                    ShaderLoader.Load();
            }

            if (GUILayout.Button("Close"))
                showWindow = false;

            GUI.DragWindow();
        }
    }
}
