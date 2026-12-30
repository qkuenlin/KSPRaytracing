using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Upscaling (FSR, DLSS, XeSS: the Upscaler classes; native, Upscaling.cpp, on the plugin's D3D12 device), with Unity's own
    // render scale. The common part of every upscaler: while on, every
    // 3D camera (the ones drawing to the screen before KSP's UI: galaxy, scaled space, local, markers, the IVA, mods')
    // renders into the screen's lower left corner at the render resolution (its viewport, Camera.rect, scaled while it
    // renders: its G-buffer, depth and image effects at that size, the cameras stacking on the screen as without FSR),
    // its projection jittered (a Halton sequence). The main camera (Camera 00, the editors' Main Camera, scaled
    // space in map view) gives its depth and motion vectors, the IVA camera its depth and motion over them where it drew;
    // KSP's UI camera, before the UI: the corner's color to the plugin, the upscaler upscales it, the output over the screen.
    // The viewports are full again from the UI camera on (and in Update): mouse picking and screen positions see the
    // screen. Unity's dynamic resolution (ScalableBufferManager) would do this natively, but is D3D12 only in 2019.4.
    // Late: the viewports are scaled at the end of LateUpdate (Unity takes a camera's viewport before its pre-cull),
    // after KSP's own camera work (screen positions, picking)
    [DefaultExecutionOrder(10000)]
    public class Upscaling : MonoBehaviour
    {
        // The upscaler and its scaling, display over render size per axis
        public static UpscalerType Mode = UpscalerType.None;
        public static UpscalerScaling ScalingMode = UpscalerScaling.Quality;
        public static Upscaler Current => Upscaler.Get(Mode); // null: none
        UpscalerScaling scaling; // this frame's: ScalingMode, or the upscaler's in its place
        public static float Sharpness = 0.3f;
        // Textures' mip bias while upscaling (AMD's and NVIDIA's recommendation: log2(render / display size) - 1, the offset the -1;
        // XeSS has its own offset, Upscaler.MipBiasOffset)
        public static bool MipBias = true;
        public static float MipBiasOffset = -1f;
        public static float AppliedMipBias { get; private set; }
        public static int BiasedTextures { get; private set; }
        public static bool DebugView = false;   // the upscaler's own debug view (FSR's)

        // DLSS Ray Reconstruction (Upscaler.HasRayReconstruction): denoises the ray tracing and upscales in one, in place of
        // the shadows', GI's and reflections' denoisers, off meanwhile and tracing one ray per pixel each at the render
        // resolution (native, RenderView; their settings are kept for when it's off)
        public static bool RayReconstruction = false;
        // NVIDIA's guide: at least 32 jitter positions for it
        const int RayReconstructionJitterPhases = 32;

        // Debug: what the upscaler reads, on the screen in place of the upscaled image (native, InputsView.cpp). The same
        // values and order as UpscaleInputsView.hlsl: the grid of All has the ones after it, 3 x 3 (2 x 2 without Ray
        // Reconstruction: the first three)
        public enum InputView { Off, All, Color, Depth, Motion, DiffuseAlbedo, SpecularAlbedo, Normals, Roughness, HitDistance, BeforeLayers }
        public static InputView ShownInput = InputView.Off;

        // This frame's: wanted, possible, and the main camera ray traced (not in map view, nor in forward rendering)
        public static bool RayReconstructing { get; private set; }
        static Camera rayReconstructedMain, rayReconstructedIva;
        public static bool RayReconstructs(Camera camera) =>
            RayReconstructing && camera != null && (camera == rayReconstructedMain || camera == rayReconstructedIva);
        public static int PresentedFrames { get; private set; }
        public static bool Active { get; private set; }
        public static Vector2Int RenderSize { get; private set; }
        public static Vector2Int DisplaySize { get; private set; }

        static readonly string[] MainCameraNames = { "Camera 00", "Main Camera" };

        // The native plugin's textures, in its order (Upscaler.h, Slot)
        enum TextureSlot { Color, Depth, Motion, Output, Glow, GlowDepth, BeforeLayers, AfterLayers, Distortion, WaterReflections, Count }

        // For the flight camera to draw what its water's reflections add to the image into (RaytracingCamera.RecordGlass),
        // for Ray Reconstruction; null: not this frame
        public static RenderTexture WaterReflections { get; private set; }

        Upscaler upscaler;              // this frame's, null when off
        Camera mainCamera;
        Camera uiCamera;                // KSP's UI camera: the scaled cameras render before it, the upscale at its start
        CommandBuffer presentBuffer;
        RenderTexture presentBufferOutput;
        Camera ivaCamera;               // the IVA camera (the cockpit over the outside), this frame, else null
        CommandBuffer inputsBuffer, ivaBuffer, oceanBuffer;
        // Ray Reconstruction on the main camera's HDR image, before its image effects (exposure, tones, bloom), which are then
        // made of the clean one: when that image is at the display's size already, and no cockpit is drawn over it. Else on
        // the final image, at the UI camera, as the upscalers
        bool beforeEffects;
        bool buffersBeforeEffects, presentBeforeEffects, presentInputs;
        CameraEvent inputsEvent;
        Camera buffersMain, buffersIva; // the cameras the buffers are on
        RenderTexture buffersColor;     // the textures they were recorded with
        Material material;
        RenderTexture colorTexture, depthTexture, motionTexture, output;
        RenderTexture oceanDepthTexture; // Scatterer's ocean surface depth, this frame (far without it)
        bool texturesSent;
        bool reset = true;
        int jitterIndex;
        int jitterFrame = -1;
        Vector2 jitter;
        bool registered;

        void Start()
        {
            Camera.onPreCull += OnCameraPreCull;
            Camera.onPostRender += OnCameraPostRender;
            GameEvents.onFloatingOriginShift.Add(OnFloatingOriginShift);
            registered = true;
        }

        void OnDestroy()
        {
            if (registered)
            {
                Camera.onPreCull -= OnCameraPreCull;
                Camera.onPostRender -= OnCameraPostRender;
                GameEvents.onFloatingOriginShift.Remove(OnFloatingOriginShift);
            }
            Deactivate();
        }

        // A floating origin shift: the history thrown away for a real recentering, the camera jumping in Unity's space with
        // everything else (KSP's threshold 500 m). Not for the shifts of every physics step, while Krakensbane is on (from
        // ~750 m/s) and in timewarp (kilometers each): the origin stays on the vessel and the camera with it, the world
        // moves, which the motion vectors follow (the moved transforms' own). At some warp speeds the vessel leaves the
        // origin and is brought back every other step, though: resets that close would leave the image aliased and noisy,
        // only the first jump of a series resets
        const float OriginResetDistance = 100f;
        const float OriginJumpSeries = 0.5f; // seconds between two of its jumps, at most
        bool originShifted;
        float lastOriginJump = float.NegativeInfinity;
        Vector3 previousPosition; // the main camera's, last frame

        void OnFloatingOriginShift(Vector3d offset, Vector3d nonFrame) => originShifted = true;

        // Each frame, the camera placed; cameraChanged: no previous position
        void CheckOriginJump(bool cameraChanged)
        {
            Vector3 position = mainCamera.transform.position;
            float moved = cameraChanged ? 0f : (position - previousPosition).magnitude;
            bool jumped = originShifted && moved >= OriginResetDistance;
            if (jumped)
            {
                motionReset = true;
                float now = Time.unscaledTime;
                if (now - lastOriginJump > OriginJumpSeries)
                {
                    reset = true;
                    Debug.Log($"[KSPRaytracing] Upscaling: history reset, the camera moved {moved:F0} m with the floating origin");
                }
                lastOriginJump = now;
            }
            originShifted = false;
            previousPosition = position;
        }

        // The frame's cameras and textures, after KSP's own camera work
        void LateUpdate()
        {
            Upscaler selected = Current;
            bool possible = selected != null && NativePlugin.UpscaleAvailable && !RaytracingCamera.Suspended;
            if (possible && !selected.Ready)
            {
                // Loading in the background: the previous upscaler goes on until then
                if (selected.Error.Length == 0)
                {
                    if (!selected.Loading) NativePlugin.PrepareUpscaler(selected.Type);
                    selected = upscaler;
                }
                possible = selected != null && selected.Ready;
            }
            bool wanted = possible && selected.Error.Length == 0 &&
                          ShaderLoader.Find("KSPRaytracing/FsrInputs") != null;
            Camera main = wanted ? FindMainCamera() : null;
            RestoreCameras();
            if (main == null)
            {
                Deactivate();
                return;
            }

            if (selected != upscaler)
            {
                upscaler = selected;
                reset = true;
            }
            int displayWidth = Screen.width, displayHeight = Screen.height;
            scaling = upscaler.Supported(ScalingMode);
            Vector2Int renderSize = upscaler.RenderSize(scaling, displayWidth, displayHeight);
            int renderWidth = renderSize.x, renderHeight = renderSize.y;
            if (!EnsureTextures(renderWidth, renderHeight, displayWidth, displayHeight))
            {
                Deactivate();
                return;
            }

            bool cameraChanged = main != mainCamera;
            if (cameraChanged)
            {
                RemoveInputsBuffer();
                mainCamera = main;
                motionReset = true;
                reset = true;
            }
            CheckOriginJump(cameraChanged);
            Camera ui = Utils.FindCamera("UIMainCamera");
            if (ui == null || !ui.enabled || ui.depth <= mainCamera.depth)
            {
                Deactivate();
                return;
            }
            // IVA: the cockpit camera after the outside, its depth and motion vectors over the outside's where it drew
            Camera iva = Utils.FindCamera("InternalCamera");
            Camera ivaNow = iva != null && iva.enabled && iva.gameObject.activeInHierarchy && iva.targetTexture == null &&
                            iva.depth > mainCamera.depth && iva.depth < ui.depth ? iva : null;
            if (ivaNow != ivaCamera) reset = true;
            ivaCamera = ivaNow;

            SetDepthModes(mainCamera, DepthTextureMode.Depth | DepthTextureMode.MotionVectors);
            if (ivaCamera != null) SetDepthModes(ivaCamera, DepthTextureMode.Depth);
            uiDepth = ui.depth;
            // The UI camera through an intermediate texture (HDR), never straight into the back buffer, which the copy's
            // shader can't sample (white in installs where nothing else gives it one, e.g. MSAA turned off by a mod)
            if (hdrCamera != ui)
            {
                RestoreUiHdr();
                hdrCamera = ui;
                hdrOriginal = ui.allowHDR;
            }
            ui.allowHDR = true;

            RenderSize = new Vector2Int(renderWidth, renderHeight);
            DisplaySize = new Vector2Int(displayWidth, displayHeight);
            if (!Active) reset = true;
            Active = true;
            ScaleViewports();
            UpdateMipBias();
            ReinitEveCloudsOnSizeChange();
            UpdateRayReconstruction();
            // KSP's outline of the selected parts after Ray Reconstruction. Not in IVA: the cockpit is drawn over it
            if (RayReconstructing && ivaCamera == null) outline.Update(mainCamera, displayWidth, displayHeight);
            else outline.Stop();
            // And its glow on them
            float glowFalloff = 0f;
            if (RayReconstructing && ivaCamera == null)
            {
                glowFalloff = partGlow.Take();
                if (glowFalloff > 0f && partGlow.EnsureTextures(renderWidth, renderHeight)) SendTextures();
            }
            NativePlugin.SetHighlightGlow(glowFalloff);
            // The transparent objects told apart, and the engines' heat haze after it
            if (RayReconstructing)
            {
                if (layers.Update(mainCamera, RenderSize, DisplaySize, ivaCamera == null)) SendTextures();
            }
            else layers.Stop();
            bool before = RayReconstructing && ivaCamera == null && layers.Whole(DisplaySize);
            if (before != beforeEffects)
            {
                beforeEffects = before;
                reset = true; // another image
                Debug.Log("[KSPRaytracing] Upscaling: Ray Reconstruction " + (before ? "before" : "after") + " the image effects");
            }
            WaterReflections = RayReconstructing && layers.HasLayers && RaytracingCamera.OceanReflections && RaytracingCamera.OceanInView ? layers.WaterReflections : null;
            NativePlugin.SetUpscaleLayers(layers.HasLayers, layers.HasDistortion, beforeEffects, WaterReflections != null);
            AttachInputBuffers();
            AttachPresentBuffer(ui);
        }

        readonly SelectionOutline outline = new SelectionOutline();
        readonly PartGlow partGlow = new PartGlow();
        readonly TransparentLayers layers = new TransparentLayers();
        Material presentBufferOutline; // the one recorded, null: without

        // Before the cameras' OnPreRender, where RaytracingCamera records what it reads (the G-buffer's material). Kept on
        // natively without a ray traced main camera (the map view: upscaled), its instance made again only when turned on
        void UpdateRayReconstruction()
        {
            bool on = RayReconstruction && upscaler.HasRayReconstruction && upscaler.RayReconstructionError.Length == 0;
            int mainView = on ? RaytracingCamera.RayReconstructionView(mainCamera) : -1;
            int ivaView = mainView >= 0 ? RaytracingCamera.RayReconstructionView(ivaCamera) : -1;
            bool reconstructing = mainView >= 0;
            if (reconstructing != RayReconstructing)
                Debug.Log("[KSPRaytracing] Upscaling: Ray Reconstruction " + (reconstructing ? "on, the ray tracing's denoisers off" : "off"));
            RayReconstructing = reconstructing;
            rayReconstructedMain = reconstructing ? mainCamera : null;
            rayReconstructedIva = ivaView >= 0 ? ivaCamera : null;
            NativePlugin.SetRayReconstruction(on, upscaler.RayReconstructionModel, mainView, ivaView);
            NativePlugin.SetUpscaleInputsView((int)ShownInput);
        }

        static readonly string[] InputNames =
        {
            "", "", "Color (noisy with Ray Reconstruction)", "Depth (black near, blue, pink, white far)", "Motion vectors (grey: still, red: x, green: y)",
            "Diffuse albedo", "Specular albedo", "Normals (world, black: none)", "Roughness (black: smooth)", "Reflections' hit distance (black: none or near, white: far)",
            "Color without transparent objects"
        };

        // The shown inputs' names, over them
        void OnGUI()
        {
            if (!Active || ShownInput == InputView.Off || Event.current.type != EventType.Repaint) return;
            const float height = 22f;
            if (ShownInput != InputView.All)
            {
                bool missing = !RayReconstructing && ShownInput > InputView.Motion;
                GUI.Box(new Rect(4f, Screen.height - height - 4f, 460f, height), InputNames[(int)ShownInput] + (missing ? ": only with Ray Reconstruction" : ""));
                return;
            }
            int cells = RayReconstructing ? 3 : 2, last = (int)(RayReconstructing ? InputView.BeforeLayers : InputView.Motion);
            float cellWidth = Screen.width / (float)cells, cellHeight = Screen.height / (float)cells;
            for (int input = (int)InputView.Color; input <= last; input++)
            {
                int cell = input - (int)InputView.Color;
                GUI.Box(new Rect(cell % cells * cellWidth + 4f, (cell / cells + 1) * cellHeight - height - 4f, Mathf.Min(400f, cellWidth - 8f), height), InputNames[input]);
            }
        }

        static void StopRayReconstruction()
        {
            RayReconstructing = false;
            rayReconstructedMain = rayReconstructedIva = null;
            NativePlugin.SetRayReconstruction(false, 0, -1, -1);
        }

        // The 3D cameras' viewports into the screen's corner, for this frame's rendering (given back at the UI camera)
        void ScaleViewports()
        {
            float sx = RenderSize.x / (float)DisplaySize.x, sy = RenderSize.y / (float)DisplaySize.y;
            foreach (Camera camera in Camera.allCameras)
            {
                if (!IsScaled(camera) || scaled.ContainsKey(camera)) continue;
                Rect rect = camera.rect;
                scaled[camera] = rect;
                camera.rect = new Rect(rect.x * sx, rect.y * sy, rect.width * sx, rect.height * sy);
                UpscalingJitterHook hook = camera.GetComponent<UpscalingJitterHook>();
                bool eveClouds = HookBeforeEveClouds(camera, hook, out bool hasEveClouds);
                if (eveClouds)
                {
                    // EVE added its renderer after the hook (it does so lazily, once a cloud volume is in view): the
                    // hook again, after it, for its OnPreRender to come after EVE's
                    hooks.Remove(hook);
                    DestroyImmediate(hook);
                    hook = null;
                }
                if (hook == null)
                {
                    hook = camera.gameObject.AddComponent<UpscalingJitterHook>();
                    hooks.Add(hook);
                }
                hook.Owner = this;
                if (hasEveClouds && eveCloudCameras.Add(camera) && loggedEveClouds.Add(camera))
                    Debug.Log($"[KSPRaytracing] Upscaling: EVE's volumetric clouds on {camera.name}, given the jittered projection");
                DisablePostProcessAntialiasing(camera);
                DisableOtherAntialiasing(camera);
            }
        }

        Camera FindMainCamera()
        {
            // Map view and the tracking station: the scaled space camera is the last 3D one (the galaxy before it)
            if (MapView.MapIsEnabled || HighLogic.LoadedScene == GameScenes.TRACKSTATION)
            {
                Camera scaled = Utils.FindCamera("Camera ScaledSpace");
                return scaled != null && scaled.enabled && scaled.gameObject.activeInHierarchy && scaled.targetTexture == null ? scaled : null;
            }
            foreach (string name in MainCameraNames)
            {
                Camera camera = Utils.FindCamera(name);
                if (camera != null && camera.enabled && camera.gameObject.activeInHierarchy && camera.targetTexture == null)
                    return camera;
            }
            return null;
        }

        static RenderTexture Make(int width, int height, int depth, RenderTextureFormat format, string name)
        {
            var texture = new RenderTexture(width, height, depth, format, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point };
            texture.Create();
            return texture;
        }

        bool EnsureTextures(int renderWidth, int renderHeight, int displayWidth, int displayHeight)
        {
            if (colorTexture != null && colorTexture.width == renderWidth && colorTexture.height == renderHeight &&
                output.width == displayWidth && output.height == displayHeight && colorTexture.IsCreated() && output.IsCreated())
            {
                if (!texturesSent) SendTextures();
                return true;
            }

            ReleaseTextures();
            if (material == null) material = new Material(ShaderLoader.Find("KSPRaytracing/FsrInputs"));
            colorTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.ARGBHalf, "KSPRaytracing upscaling color");
            depthTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RFloat, "KSPRaytracing upscaling depth");
            motionTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RGHalf, "KSPRaytracing upscaling motion");
            output = Make(displayWidth, displayHeight, 0, RenderTextureFormat.ARGBHalf, "KSPRaytracing upscaling output");
            oceanDepthTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RFloat, "KSPRaytracing upscaling ocean depth");
            Shader.SetGlobalTexture(FsrOceanDepthProperty, oceanDepthTexture);
            SendTextures();
            RemoveInputsBuffer(); // recorded with the previous textures
            DetachPresentBuffer();
            reset = true;
            Debug.Log($"[KSPRaytracing] Upscaling, {upscaler.Name} {scaling}: {renderWidth}x{renderHeight} -> {displayWidth}x{displayHeight}");
            return true;
        }

        void SendTextures()
        {
            var textures = new System.IntPtr[(int)TextureSlot.Count];
            textures[(int)TextureSlot.Color] = colorTexture.GetNativeTexturePtr();
            textures[(int)TextureSlot.Depth] = depthTexture.GetNativeTexturePtr();
            textures[(int)TextureSlot.Motion] = motionTexture.GetNativeTexturePtr();
            textures[(int)TextureSlot.Output] = output.GetNativeTexturePtr();
            if (partGlow.Color != null)
            {
                textures[(int)TextureSlot.Glow] = partGlow.Color.GetNativeTexturePtr();
                textures[(int)TextureSlot.GlowDepth] = partGlow.Depth.GetNativeTexturePtr();
            }
            if (layers.Before != null)
            {
                textures[(int)TextureSlot.BeforeLayers] = layers.Before.GetNativeTexturePtr();
                textures[(int)TextureSlot.AfterLayers] = layers.After.GetNativeTexturePtr();
                textures[(int)TextureSlot.WaterReflections] = layers.WaterReflections.GetNativeTexturePtr();
            }
            if (layers.Distortion != null) textures[(int)TextureSlot.Distortion] = layers.Distortion.GetNativeTexturePtr();
            NativePlugin.SetUpscaleTextures(textures);
            texturesSent = true;
        }

        void ReleaseTextures()
        {
            if (texturesSent) NativePlugin.ReleaseUpscaleTextures();
            texturesSent = false;
            foreach (RenderTexture texture in new[] { colorTexture, depthTexture, motionTexture, output, oceanDepthTexture })
                if (texture != null)
                {
                    texture.Release();
                    Destroy(texture);
                }
            colorTexture = depthTexture = motionTexture = output = oceanDepthTexture = null;
            partGlow.ReleaseTextures();
            layers.ReleaseTextures();
            WaterReflections = null;
        }

        // After the main camera (its image effects included): its depth and motion vectors (its own textures, at its
        // viewport's size); after the IVA camera, its depth and motion vectors over them where it drew
        void AttachInputBuffers()
        {
            if (buffersMain == mainCamera && buffersIva == ivaCamera && buffersColor == colorTexture && buffersBeforeEffects == beforeEffects) return;
            RemoveInputsBuffer();
            buffersBeforeEffects = beforeEffects;

            inputsBuffer = new CommandBuffer { name = "KSPRaytracing upscaling" };
            inputsBuffer.Blit(null, depthTexture, material, 0);
            inputsBuffer.Blit(null, motionTexture, material, 1);
            if (beforeEffects)
            {
                inputsBuffer.Blit(BuiltinRenderTextureType.CameraTarget, colorTexture);
                inputsBuffer.IssuePluginEvent(NativePlugin.RenderEventFunc, NativePlugin.RenderEventUpscale);
                inputsBuffer.Blit(output, BuiltinRenderTextureType.CameraTarget);
            }
            inputsEvent = beforeEffects ? CameraEvent.AfterForwardAlpha : CameraEvent.AfterEverything;
            mainCamera.AddCommandBuffer(inputsEvent, inputsBuffer);
            // Scatterer's ocean G-buffer depth, after the transparent pass (the ocean drawn, its temporary texture still there)
            oceanBuffer = new CommandBuffer { name = "KSPRaytracing upscaling (ocean depth)" };
            oceanBuffer.Blit(null, oceanDepthTexture, material, 5);
            mainCamera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, oceanBuffer);

            if (ivaCamera != null)
            {
                ivaBuffer = new CommandBuffer { name = "KSPRaytracing upscaling (IVA)" };
                ivaBuffer.Blit(null, depthTexture, material, 3);
                ivaBuffer.Blit(null, motionTexture, material, 4);
                ivaCamera.AddCommandBuffer(CameraEvent.AfterEverything, ivaBuffer);
            }
            buffersMain = mainCamera;
            buffersIva = ivaCamera;
            buffersColor = colorTexture;
        }

        void RemoveInputsBuffer()
        {
            if (buffersMain != null && inputsBuffer != null)
                buffersMain.RemoveCommandBuffer(inputsEvent, inputsBuffer);
            if (buffersMain != null && oceanBuffer != null)
                buffersMain.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, oceanBuffer);
            if (buffersIva != null && ivaBuffer != null)
                buffersIva.RemoveCommandBuffer(CameraEvent.AfterEverything, ivaBuffer);
            inputsBuffer = ivaBuffer = oceanBuffer = null;
            buffersMain = buffersIva = null;
            buffersColor = null;
        }

        // The depth and motion vectors the upscaler reads, the camera's own modes given back when it stops
        readonly Dictionary<Camera, DepthTextureMode> originalDepthModes = new Dictionary<Camera, DepthTextureMode>();

        void SetDepthModes(Camera camera, DepthTextureMode modes)
        {
            if (!originalDepthModes.TryGetValue(camera, out DepthTextureMode original))
                originalDepthModes[camera] = original = camera.depthTextureMode;
            camera.depthTextureMode = original | modes;
        }

        void RestoreDepthModes()
        {
            foreach (var pair in originalDepthModes)
                if (pair.Key != null) pair.Key.depthTextureMode = pair.Value;
            originalDepthModes.Clear();
        }

        void Deactivate()
        {
            if (Active || colorTexture != null)
                Debug.Log("[KSPRaytracing] Upscaling off");
            Active = false;
            StopRayReconstruction();
            RestoreCameras();
            ReinitEveCloudsOnSizeChange();
            RestoreUiHdr();
            RestorePostProcessAntialiasing();
            foreach (Behaviour behaviour in disabledAntialiasing)
                if (behaviour != null) behaviour.enabled = true;
            disabledAntialiasing.Clear();
            foreach (UpscalingJitterHook hook in hooks)
                if (hook != null) Destroy(hook);
            hooks.Clear();
            RemoveInputsBuffer();
            DetachPresentBuffer();
            outline.Stop();
            layers.Stop();
            beforeEffects = false;
            ReleaseTextures();
            RestoreDepthModes();
            RestoreMipBias();
            mainCamera = null;
            ivaCamera = null;
            upscaler = null;
        }

        // The textures sampled at the render resolution pick the mips for it: blurrier than the display once upscaled.
        // Unity 2019's built-in pipeline has no global mip bias: each mipmapped texture's own (Texture.mipMapBias, its
        // sampler's), its original given back when upscaling stops. The textures looked for again when their count changes
        // (new parts, scenes; at most once a second), the bias set again on all of them when it changes
        readonly Dictionary<Texture, float> originalMipBias = new Dictionary<Texture, float>();
        float mipBiasApplied;
        ulong mipBiasTextureCount = ulong.MaxValue;
        float mipBiasScanTime = -10f;

        void UpdateMipBias()
        {
            if (!MipBias)
            {
                RestoreMipBias();
                return;
            }
            float bias = Mathf.Log(RenderSize.x / (float)DisplaySize.x, 2f) + upscaler.MipBiasOffset;
            ulong count = Texture.nonStreamingTextureCount;
            bool scan = count != mipBiasTextureCount && Time.realtimeSinceStartup - mipBiasScanTime >= 1f;
            if (!scan && bias == mipBiasApplied) return;

            if (scan)
            {
                mipBiasScanTime = Time.realtimeSinceStartup;
                mipBiasTextureCount = count;
                foreach (Texture texture in Resources.FindObjectsOfTypeAll<Texture>())
                {
                    if (texture == null || texture is RenderTexture || texture.mipmapCount <= 1 || originalMipBias.ContainsKey(texture)) continue;
                    originalMipBias[texture] = texture.mipMapBias;
                    texture.mipMapBias += bias;
                }
                if (bias == mipBiasApplied) { BiasedTextures = originalMipBias.Count; return; }
            }

            var dead = new List<Texture>();
            foreach (var pair in originalMipBias)
            {
                if (pair.Key == null) { dead.Add(pair.Key); continue; }
                pair.Key.mipMapBias = pair.Value + bias;
            }
            foreach (Texture texture in dead) originalMipBias.Remove(texture);
            mipBiasApplied = AppliedMipBias = bias;
            BiasedTextures = originalMipBias.Count;
        }

        void RestoreMipBias()
        {
            foreach (var pair in originalMipBias)
                if (pair.Key != null) pair.Key.mipMapBias = pair.Value;
            originalMipBias.Clear();
            mipBiasApplied = AppliedMipBias = 0f;
            mipBiasTextureCount = ulong.MaxValue;
            mipBiasScanTime = -10f;
            BiasedTextures = 0;
        }

        // The jitter: Halton(2, 3) over the upscaler's phases, in render pixels (as ffxFsrGetJitterOffset)
        static float Halton(int index, int radix)
        {
            float result = 0f, fraction = 1f / radix;
            while (index > 0)
            {
                result += (index % radix) * fraction;
                index /= radix;
                fraction /= radix;
            }
            return result;
        }

        void AdvanceJitter()
        {
            if (jitterFrame == Time.frameCount) return;
            jitterFrame = Time.frameCount;
            float ratio = DisplaySize.x / (float)Mathf.Max(1, RenderSize.x);
            int phases = upscaler.JitterPhases(ratio);
            if (RayReconstructing) phases = Mathf.Max(phases, RayReconstructionJitterPhases);
            jitterIndex = (jitterIndex + 1) % phases;
            jitter = new Vector2(Halton(jitterIndex + 1, 2) - 0.5f, Halton(jitterIndex + 1, 3) - 0.5f);

            // The frame's parameters: Unity's motion vectors are current minus previous in UV, the upscaler's previous minus
            // current in pixels (both with y along the texture's rows on D3D)
            float fovY = mainCamera.fieldOfView * Mathf.Deg2Rad;
            NativePlugin.SetUpscaleFrame(upscaler.Type, scaling, upscaler.Model, jitter.x, jitter.y, -RenderSize.x, -RenderSize.y,
                                     mainCamera.nearClipPlane, mainCamera.farClipPlane, fovY, Time.unscaledDeltaTime * 1000f,
                                     upscaler.HasSharpening ? Sharpness : 0f, reset, upscaler.HasDebugView && DebugView);
            reset = false;
        }

        // The cameras scaled this frame, given back their viewport and projection once all of them are done (at the UI
        // camera, or the next LateUpdate). Their projection given back as it was: a projection of the camera's own (set
        // by KSP or a mod) kept, else reset to Unity's (ResetProjectionMatrix would throw a custom one away for good)
        readonly Dictionary<Camera, Rect> scaled = new Dictionary<Camera, Rect>();
        readonly HashSet<Camera> jittered = new HashSet<Camera>();
        readonly Dictionary<Camera, Matrix4x4> customProjections = new Dictionary<Camera, Matrix4x4>();
        float uiDepth;

        void RestoreCameras()
        {
            partGlow.Restore();
            layers.Restore();
            foreach (var pair in scaled)
                if (pair.Key != null)
                {
                    pair.Key.rect = pair.Value;
                    if (!jittered.Contains(pair.Key)) continue; // didn't render: its projection untouched
                    if (customProjections.TryGetValue(pair.Key, out Matrix4x4 custom))
                    {
                        pair.Key.projectionMatrix = custom;
                        pair.Key.nonJitteredProjectionMatrix = custom;
                    }
                    else
                        pair.Key.ResetProjectionMatrix();
                }
            scaled.Clear();
            jittered.Clear();
            customProjections.Clear();
            eveCloudCameras.Clear();
            eveCleanProjections.Clear();
        }

        // EVE's volumetric clouds (DeferredRaymarchedVolumetricCloudsRenderer, on the camera) raymarch with the camera's
        // non-jittered projection (in their OnPreRender, for their own temporal reprojection) and are composited into the
        // jittered image: unjittered among jittered pixels, the upscaler's un-jitter moves them about by the jitter each frame.
        // While EVE's OnPreRender runs, the camera's non-jittered projection is the jittered one (the clouds jittered
        // with the rest, their reprojection following the jitter as a camera motion), the clean one given back in the
        // hook's OnPreRender, after EVE's and before the render's motion vectors (which want the clean one)
        readonly HashSet<Camera> eveCloudCameras = new HashSet<Camera>();
        readonly Dictionary<Camera, Matrix4x4> eveCleanProjections = new Dictionary<Camera, Matrix4x4>();
        readonly HashSet<Camera> loggedEveClouds = new HashSet<Camera>();
        const string EveCloudsRendererName = "DeferredRaymarchedVolumetricCloudsRenderer";

        // Whether the camera has EVE's clouds renderer, and whether the hook (if any) comes before it
        static bool HookBeforeEveClouds(Camera camera, UpscalingJitterHook hook, out bool hasEveClouds)
        {
            hasEveClouds = false;
            bool hookSeen = false;
            foreach (MonoBehaviour behaviour in camera.GetComponents<MonoBehaviour>())
            {
                if (behaviour == null) continue;
                if (behaviour == hook) hookSeen = true;
                else if (behaviour.GetType().Name == EveCloudsRendererName)
                {
                    hasEveClouds = true;
                    if (hook != null && hookSeen) return true;
                }
            }
            return false;
        }

        internal void AfterPreRender(Camera camera)
        {
            if (Active && camera == outline.Camera) outline.Record(new Vector2(jitter.x / RenderSize.x, jitter.y / RenderSize.y));
            // Scatterer's ocean drawn by the main camera this frame (set in its culling, before the OnPreRenders)
            if (camera == mainCamera && Active && !beforeEffects) partGlow.Record(camera);
            if (camera == mainCamera && Active) layers.Record(camera);
            if (camera == mainCamera && Active && beforeEffects && buffersMain == camera)
            {
                // After everything drawn there, the transparent objects' copies last
                camera.RemoveCommandBuffer(inputsEvent, inputsBuffer);
                camera.AddCommandBuffer(inputsEvent, inputsBuffer);
            }
            if (camera == mainCamera)
            {
                ScattererOcean.Prepare(camera);
                Shader.SetGlobalFloat(FsrOceanOnProperty, ScattererOcean.DrawnBy(camera) ? 1f : 0f);
            }
            if (!eveCleanProjections.TryGetValue(camera, out Matrix4x4 clean)) return;
            camera.nonJitteredProjectionMatrix = clean;
            eveCleanProjections.Remove(camera);
        }

        // Before the jitter: whether the camera's projection is its own (not Unity's from its field of view)
        void SaveProjection(Camera camera)
        {
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 unity = Matrix4x4.Perspective(camera.fieldOfView, camera.aspect, camera.nearClipPlane, camera.farClipPlane);
            bool custom = false;
            // m02 and m12 (indices 8, 9) left out: a jitter (another mod's TAA, Scatterer's) isn't a projection of the camera's
            // own, given back it would be jittered again on top each frame (the view drifting)
            for (int i = 0; i < 16; i++)
                if (i != 8 && i != 9 && Mathf.Abs(projection[i] - unity[i]) > 1e-4f * Mathf.Max(1f, Mathf.Abs(unity[i]))) custom = true;
            if (custom) customProjections[camera] = projection;
        }

        // EVE's volumetric clouds size their buffers once, from the camera's active texture at their first OnPostRender:
        // made again (ReinitAll, as EVE does on a quality change) when the render size changes, upscaling on or off
        Vector2Int eveSize;
        static System.Reflection.MethodInfo eveReinitAll;
        static bool eveLookedUp;

        void ReinitEveCloudsOnSizeChange()
        {
            Vector2Int size = Active ? RenderSize : Vector2Int.zero;
            if (size == eveSize) return;
            eveSize = size;
            if (!eveLookedUp)
            {
                eveLookedUp = true;
                foreach (var assembly in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.GetName().Name != "Atmosphere") continue;
                    System.Type type = assembly.GetType("Atmosphere." + EveCloudsRendererName, false);
                    eveReinitAll = type?.GetMethod("ReinitAll", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    break;
                }
            }
            if (eveReinitAll == null) return;
            try
            {
                eveReinitAll.Invoke(null, null);
                Debug.Log($"[KSPRaytracing] Upscaling: EVE's volumetric clouds made again for the render size {size}");
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[KSPRaytracing] Upscaling: EVE's ReinitAll failed: {e.InnerException?.Message ?? e.Message}");
                eveReinitAll = null;
            }
        }

        // The 3D cameras: the ones drawing to the screen before the UI camera
        bool IsScaled(Camera camera) =>
            camera.targetTexture == null && camera.depth < uiDepth && camera.cameraType == CameraType.Game && camera != uiCamera;

        void OnCameraPreCull(Camera camera)
        {
            if (!Active || camera != uiCamera) return;
            if (!beforeEffects) partGlow.Draw();
            RestoreCameras();
        }

        // The jitter, from the camera's own OnPreCull (UpscalingJitterHook): Unity's post-processing stack (TUFX) resets the
        // projection in its OnPreCull on the camera, after the global pre-cull callback; the hook, added later, comes after
        internal void Jitter(Camera camera)
        {
            if (!Active || !scaled.ContainsKey(camera) || !jittered.Add(camera)) return;
            AdvanceJitter();
            SaveProjection(camera);
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 clean = projection;
            camera.nonJitteredProjectionMatrix = projection;
            // The jitter moves the image by +jitter pixels (the samples by -jitter) along the texture's columns and rows; on D3D Unity's
            // render textures have their rows along the projection's y (flipped for them), and clip.w = -z here: the
            // projection's m02 / m12 take minus the offset
            projection.m02 -= 2f * jitter.x / RenderSize.x;
            projection.m12 -= 2f * jitter.y / RenderSize.y;
            camera.projectionMatrix = projection;

            if (camera == ivaCamera)
            {
                // The cockpit's motion (FsrInputs pass 4): from the depth to internal space, into the previous frame's view
                Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, false) * camera.worldToCameraMatrix;
                if (ivaPreviousFrame != Time.frameCount - 1) ivaPreviousViewProj = viewProj;
                Shader.SetGlobalMatrix(FsrIvaInverseViewProjProperty, viewProj.inverse);
                Shader.SetGlobalMatrix(FsrIvaPreviousViewProjProperty, ivaPreviousViewProj);
                ivaPreviousViewProj = viewProj;
                ivaPreviousFrame = Time.frameCount;
            }

            if (camera == mainCamera)
            {
                // The ocean's and the sky's motion (FsrInputs pass 1): from the depth to world space, into the previous
                // frame's view; the sky with the camera's rotation alone
                Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(clean, false);
                Matrix4x4 view = camera.worldToCameraMatrix;
                Matrix4x4 rotation = view;
                rotation.m03 = rotation.m13 = rotation.m23 = 0f;
                Matrix4x4 viewProj = gpuProjection * view, skyViewProj = gpuProjection * rotation;
                if (motionReset || mainPreviousFrame != Time.frameCount - 1)
                {
                    mainPreviousViewProj = viewProj;
                    skyPreviousViewProj = skyViewProj;
                }
                motionReset = false;
                Shader.SetGlobalMatrix(FsrMainInverseViewProjProperty, viewProj.inverse);
                Shader.SetGlobalMatrix(FsrMainPreviousViewProjProperty, mainPreviousViewProj);
                Shader.SetGlobalMatrix(FsrSkyInverseViewProjProperty, skyViewProj.inverse);
                Shader.SetGlobalMatrix(FsrSkyPreviousViewProjProperty, skyPreviousViewProj);
                mainPreviousViewProj = viewProj;
                skyPreviousViewProj = skyViewProj;
                mainPreviousFrame = Time.frameCount;

                if (beforeEffects)
                {
                    partGlow.Record(camera);
                    partGlow.DrawBefore();
                }
            }

            if (eveCloudCameras.Contains(camera))
            {
                eveCleanProjections[camera] = camera.nonJitteredProjectionMatrix;
                camera.nonJitteredProjectionMatrix = projection;
            }
        }

        // The shaders' names (FsrInputs.shader, in the asset bundle) are from when FSR was the only upscaler: every one's
        static readonly int FsrMainInverseViewProjProperty = Shader.PropertyToID("_FsrMainInverseViewProj");
        static readonly int FsrMainPreviousViewProjProperty = Shader.PropertyToID("_FsrMainPreviousViewProj");
        static readonly int FsrSkyInverseViewProjProperty = Shader.PropertyToID("_FsrSkyInverseViewProj");
        static readonly int FsrSkyPreviousViewProjProperty = Shader.PropertyToID("_FsrSkyPreviousViewProj");
        static readonly int FsrOceanDepthProperty = Shader.PropertyToID("_FsrOceanDepth");
        static readonly int FsrOceanOnProperty = Shader.PropertyToID("_FsrOceanOn");
        Matrix4x4 mainPreviousViewProj, skyPreviousViewProj;
        int mainPreviousFrame = -10;
        bool motionReset = true;
        static readonly int FsrIvaInverseViewProjProperty = Shader.PropertyToID("_FsrIvaInverseViewProj");
        static readonly int FsrIvaPreviousViewProjProperty = Shader.PropertyToID("_FsrIvaPreviousViewProj");
        Matrix4x4 ivaPreviousViewProj;
        int ivaPreviousFrame = -10;

        // KSP's UI camera, before the UI: the 3D cameras' image (the screen's corner) to the upscaler, the upscale, its output
        // over the whole screen
        void AttachPresentBuffer(Camera ui)
        {
            Material outlineMaterial = ShownInput == InputView.Off ? outline.Material : null; // not over the inputs' view
            bool inputs = ShownInput != InputView.Off;
            if (ui == uiCamera && presentBufferOutput == output && ReferenceEquals(presentBufferOutline, outlineMaterial) &&
                presentBeforeEffects == beforeEffects && presentInputs == inputs) return;
            DetachPresentBuffer();
            presentBeforeEffects = beforeEffects;
            presentInputs = inputs;
            if (presentBuffer == null) presentBuffer = new CommandBuffer { name = "KSPRaytracing upscale" };
            presentBuffer.Clear();
            var corner = new Vector2(RenderSizeOf(output.width, colorTexture.width), RenderSizeOf(output.height, colorTexture.height));
            material.SetVector(FsrCornerProperty, new Vector4(corner.x, corner.y, 0f, 0f));
            if (beforeEffects)
            {
                // Upscaled in the main camera already, its image effects over it: only what goes over them
                if (inputs) presentBuffer.Blit(output, BuiltinRenderTextureType.CameraTarget);
                else if (outlineMaterial != null)
                {
                    presentBuffer.Blit(BuiltinRenderTextureType.CameraTarget, colorTexture, material, 2);
                    presentBuffer.Blit(colorTexture, BuiltinRenderTextureType.CameraTarget, outlineMaterial, 0);
                }
            }
            else
            {
                presentBuffer.Blit(BuiltinRenderTextureType.CameraTarget, colorTexture, material, 2);
                presentBuffer.IssuePluginEvent(NativePlugin.RenderEventFunc, NativePlugin.RenderEventUpscale);
                if (outlineMaterial != null) presentBuffer.Blit(output, BuiltinRenderTextureType.CameraTarget, outlineMaterial, 0);
                else presentBuffer.Blit(output, BuiltinRenderTextureType.CameraTarget);
            }
            presentBufferOutline = outlineMaterial;
            ui.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, presentBuffer);
            uiCamera = ui;
            presentBufferOutput = output;
        }

        readonly List<UpscalingJitterHook> hooks = new List<UpscalingJitterHook>();

        // Unity's post-processing stack (TUFX): its anti-aliasing (FXAA, SMAA, TAA) off on the scaled cameras while
        // upscaling (its input wants none, and TAA would jitter on top of ours), the camera's own mode given back after;
        // set again each frame (TUFX applies its profile again on scene and profile changes). By reflection: the stack's
        // assembly comes with TUFX, not KSP
        static System.Type postProcessLayerType;
        static System.Reflection.FieldInfo antialiasingField;
        static bool postProcessLookedUp;
        readonly Dictionary<Component, object> postProcessAntialiasing = new Dictionary<Component, object>();

        void DisablePostProcessAntialiasing(Camera camera)
        {
            if (!postProcessLookedUp)
            {
                postProcessLookedUp = true;
                foreach (var assembly in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    System.Type type;
                    try { type = assembly.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer", false); }
                    catch { continue; }
                    if (type == null) continue;
                    postProcessLayerType = type;
                    antialiasingField = type.GetField("antialiasingMode");
                    Debug.Log($"[KSPRaytracing] Upscaling: post-processing stack found ({assembly.GetName().Name}), its anti-aliasing off while upscaling");
                    break;
                }
            }
            if (antialiasingField == null) return;
            Component layer = camera.GetComponent(postProcessLayerType);
            if (layer == null) return;
            object mode = antialiasingField.GetValue(layer);
            if (System.Convert.ToInt32(mode) == 0) return;
            if (!postProcessAntialiasing.ContainsKey(layer)) postProcessAntialiasing[layer] = mode;
            antialiasingField.SetValue(layer, System.Enum.ToObject(antialiasingField.FieldType, 0));
        }

        // Other mods' anti-aliasing components on the scaled cameras (Scatterer's TAA and SMAA, Deferred's SMAA): off while
        // upscaling (a second jitter, or edges blurred before the upscale), on again after
        readonly List<Behaviour> disabledAntialiasing = new List<Behaviour>();
        readonly HashSet<System.Type> loggedAntialiasing = new HashSet<System.Type>();

        void DisableOtherAntialiasing(Camera camera)
        {
            foreach (Behaviour behaviour in camera.GetComponents<Behaviour>())
            {
                if (behaviour == null || !behaviour.enabled || behaviour is UpscalingJitterHook) continue;
                System.Type type = behaviour.GetType();
                if (type == postProcessLayerType || type.Name.IndexOf("antialias", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                behaviour.enabled = false;
                disabledAntialiasing.Add(behaviour);
                if (loggedAntialiasing.Add(type))
                    Debug.Log($"[KSPRaytracing] Upscaling: {type.FullName} ({type.Assembly.GetName().Name}) off on {camera.name} while upscaling");
            }
        }

        void RestorePostProcessAntialiasing()
        {
            foreach (var pair in postProcessAntialiasing)
                if (pair.Key != null) antialiasingField.SetValue(pair.Key, pair.Value);
            postProcessAntialiasing.Clear();
        }
        Camera hdrCamera;
        bool hdrOriginal;

        void RestoreUiHdr()
        {
            if (hdrCamera != null) hdrCamera.allowHDR = hdrOriginal;
            hdrCamera = null;
        }
        static readonly int FsrCornerProperty = Shader.PropertyToID("_FsrCorner");

        static float RenderSizeOf(int display, int render) => render / (float)display;

        void DetachPresentBuffer()
        {
            if (uiCamera != null && presentBuffer != null)
                uiCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, presentBuffer);
            uiCamera = null;
            presentBufferOutput = null;
        }

        void OnCameraPostRender(Camera camera)
        {
            if (Active && camera == mainCamera) layers.PostRender(camera);
            if (Active && camera == uiCamera && uiCamera != null)
                PresentedFrames++;
        }
    }

    // On each upscaled camera: the jitter from the camera's own OnPreCull, after the other components' (added later)
    public class UpscalingJitterHook : MonoBehaviour
    {
        internal Upscaling Owner;
        Camera cameraComponent;

        void OnPreCull()
        {
            if (Owner == null) return;
            if (cameraComponent == null) cameraComponent = GetComponent<Camera>();
            Owner.Jitter(cameraComponent);
        }

        // After the camera's other components' OnPreRender (EVE's clouds: the hook is kept after their renderer)
        void OnPreRender()
        {
            if (Owner == null || cameraComponent == null) return;
            Owner.AfterPreRender(cameraComponent);
        }
    }
}
