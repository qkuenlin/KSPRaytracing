using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // AMD FSR upscaling (native, Fsr.cpp, on the plugin's D3D12 device), with Unity's own render scale: while on, every
    // 3D camera (the ones drawing to the screen before KSP's UI: galaxy, scaled space, local, markers, the IVA, mods')
    // renders into the screen's lower left corner at the render resolution (its viewport, Camera.rect, scaled while it
    // renders: its G-buffer, depth and image effects at that size, the cameras stacking on the screen as without FSR),
    // its projection jittered (FSR's Halton sequence). The main camera (Camera 00, the editors' Main Camera, scaled
    // space in map view) gives its depth and motion vectors, the IVA camera its depth and motion over them where it drew;
    // KSP's UI camera, before the UI: the corner's color to the plugin, FSR upscales it, the output over the screen.
    // The viewports are full again from the UI camera on (and in Update): mouse picking and screen positions see the
    // screen. Unity's dynamic resolution (ScalableBufferManager) would do this natively, but is D3D12 only in 2019.4.
    // Late: the viewports are scaled at the end of LateUpdate (Unity takes a camera's viewport before its pre-cull),
    // after KSP's own camera work (screen positions, picking)
    [DefaultExecutionOrder(10000)]
    public class FsrUpscaler : MonoBehaviour
    {
        // The upscaler (more to come; only FSR for now) and its scaling, display over render size per axis
        public enum Upscaler { None, FSR }
        public enum Scaling { NativeAA, Quality, Balanced, Performance, UltraPerformance }
        public static Upscaler Mode = Upscaler.None;
        public static Scaling ScalingMode = Scaling.Quality;
        public static float Sharpness = 0.3f;
        // Textures' mip bias while upscaling (AMD's recommendation: log2(render / display size) - 1, the offset the -1)
        public static bool MipBias = true;
        public static float MipBiasOffset = -1f;
        public static float AppliedMipBias { get; private set; }
        public static int BiasedTextures { get; private set; }
        public static bool DebugView = false;
        public static bool FlipJitterX = false;  // checks: the signs of the jitter against FSR's
        public static bool FlipJitterY = false;
        public static bool JitterOff = false;    // check: no jitter (FSR as a spatial upscaler, blurry)
        public static bool OceanMotion = true;   // checks: Scatterer's ocean surface as FSR's depth and motion there
        public static bool SkyMotion = true;     // the sky's motion from the camera's rotation
        public static bool FlipInput = false;    // check: the corner's color read upside down on top of the automatic flip
        // Check: what the UI camera draws (FSR's output; its color input, the render resolution stretched; magenta)
        public enum PresentSource { FsrOutput, ColorInput, Magenta, RawScreen }
        public static PresentSource Present = PresentSource.FsrOutput;
        public static int PresentedFrames { get; private set; }
        public static bool Active { get; private set; }
        public static Vector2Int RenderSize { get; private set; }
        public static Vector2Int DisplaySize { get; private set; }

        static readonly string[] MainCameraNames = { "Camera 00", "Main Camera" };

        // Per dimension (FSR's FfxApiUpscaleQualityMode ratios)
        public static float Ratio(Scaling scaling)
        {
            switch (scaling)
            {
                case Scaling.NativeAA: return 1f;
                case Scaling.Quality: return 1.5f;
                case Scaling.Balanced: return 1.7f;
                case Scaling.Performance: return 2f;
                case Scaling.UltraPerformance: return 3f;
                default: return 1f;
            }
        }

        Camera mainCamera;
        Camera uiCamera;                // KSP's UI camera: the scaled cameras render before it, the upscale at its start
        CommandBuffer presentBuffer;
        PresentSource presentBufferSource;
        RenderTexture presentBufferOutput;
        Camera ivaCamera;               // the IVA camera (the cockpit over the outside), this frame, else null
        CommandBuffer inputsBuffer, ivaBuffer, oceanBuffer;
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

        // A floating origin shift: the history thrown away for a real recentering (the camera jumping in Unity's space,
        // KSP's threshold 500 m), not for the small ones of every physics frame while Krakensbane is on (from ~750 m/s, or
        // the continuous mode: the origin set on the vessel each step, the world moved by the frame's offset): those
        // the motion vectors already follow (the moved transforms' own), a reset every frame would leave FSR aliased
        const double OriginResetDistance = 100.0;

        void OnFloatingOriginShift(Vector3d offset, Vector3d nonFrame)
        {
            if (offset.magnitude < OriginResetDistance) return;
            reset = motionReset = true;
            Debug.Log($"[KSPRaytracing] FSR: history reset, floating origin shifted {offset.magnitude:F0} m");
        }

        // The frame's cameras and textures, after KSP's own camera work
        void LateUpdate()
        {
            if (frameLog != null && frameLogFrame < Time.frameCount)
            {
                Debug.Log($"[KSPRaytracing] FSR frame {frameLogFrame}: {frameLog} presented {PresentedFrames}");
                frameLog = null;
            }
            if (LogNextFrame)
            {
                LogNextFrame = false;
                frameLog = new System.Text.StringBuilder();
                frameLogFrame = Time.frameCount; // this frame's rendering, after LateUpdate
            }
            bool wanted = Mode == Upscaler.FSR && NativePlugin.FsrAvailable && !RaytracedShadows.Suspended &&
                          ShaderLoader.Find("KSPRaytracing/FsrInputs") != null;
            Camera main = wanted ? FindMainCamera() : null;
            RestoreCameras();
            if (main == null)
            {
                Deactivate();
                return;
            }

            int displayWidth = Screen.width, displayHeight = Screen.height;
            float ratio = Ratio(ScalingMode);
            int renderWidth = Mathf.Max(1, Mathf.RoundToInt(displayWidth / ratio)), renderHeight = Mathf.Max(1, Mathf.RoundToInt(displayHeight / ratio));
            if (!EnsureTextures(renderWidth, renderHeight, displayWidth, displayHeight))
            {
                Deactivate();
                return;
            }

            if (main != mainCamera)
            {
                RemoveInputsBuffer();
                mainCamera = main;
                motionReset = true;
                reset = true;
            }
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
            AttachInputBuffers();
            AttachPresentBuffer(ui);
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
            if (!Active)
            {
                reset = true;
                LogNextFrame = true;
            }
            Active = true;
            ScaleViewports();
            UpdateMipBias();
            if (eveSize != RenderSize) sizesLogFrame = Time.frameCount + 300;
            ReinitEveCloudsOnSizeChange();
            if (Time.frameCount == sizesLogFrame) LogOtherRendererSizes();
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
                FsrJitterHook hook = camera.GetComponent<FsrJitterHook>();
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
                    hook = camera.gameObject.AddComponent<FsrJitterHook>();
                    hooks.Add(hook);
                }
                hook.Owner = this;
                if (hasEveClouds && eveCloudCameras.Add(camera) && loggedEveClouds.Add(camera))
                    Debug.Log($"[KSPRaytracing] FSR: EVE's volumetric clouds on {camera.name}, given the jittered projection");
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
            colorTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.ARGBHalf, "KSPRaytracing FSR color");
            depthTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RFloat, "KSPRaytracing FSR depth");
            motionTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RGHalf, "KSPRaytracing FSR motion");
            output = Make(displayWidth, displayHeight, 0, RenderTextureFormat.ARGBHalf, "KSPRaytracing FSR output");
            oceanDepthTexture = Make(renderWidth, renderHeight, 0, RenderTextureFormat.RFloat, "KSPRaytracing FSR ocean depth");
            Shader.SetGlobalTexture(FsrOceanDepthProperty, oceanDepthTexture);
            SendTextures();
            RemoveInputsBuffer(); // recorded with the previous textures
            DetachPresentBuffer();
            reset = true;
            Debug.Log($"[KSPRaytracing] FSR {ScalingMode}: {renderWidth}x{renderHeight} -> {displayWidth}x{displayHeight}");
            return true;
        }

        void SendTextures()
        {
            NativePlugin.SetFsrTextures(colorTexture.GetNativeTexturePtr(), depthTexture.GetNativeTexturePtr(),
                                        motionTexture.GetNativeTexturePtr(), output.GetNativeTexturePtr());
            texturesSent = true;
        }

        void ReleaseTextures()
        {
            if (texturesSent) NativePlugin.SetFsrTextures(System.IntPtr.Zero, System.IntPtr.Zero, System.IntPtr.Zero, System.IntPtr.Zero);
            texturesSent = false;
            foreach (RenderTexture texture in new[] { colorTexture, depthTexture, motionTexture, output, oceanDepthTexture })
                if (texture != null)
                {
                    texture.Release();
                    Destroy(texture);
                }
            colorTexture = depthTexture = motionTexture = output = oceanDepthTexture = null;
        }

        // After the main camera (its image effects included): its depth and motion vectors (its own textures, at its
        // viewport's size); after the IVA camera, its depth and motion vectors over them where it drew
        void AttachInputBuffers()
        {
            if (buffersMain == mainCamera && buffersIva == ivaCamera && buffersColor == colorTexture) return;
            RemoveInputsBuffer();

            inputsBuffer = new CommandBuffer { name = "KSPRaytracing FSR" };
            inputsBuffer.Blit(null, depthTexture, material, 0);
            inputsBuffer.Blit(null, motionTexture, material, 1);
            mainCamera.AddCommandBuffer(CameraEvent.AfterEverything, inputsBuffer);
            // Scatterer's ocean G-buffer depth, after the transparent pass (the ocean drawn, its temporary texture still there)
            oceanBuffer = new CommandBuffer { name = "KSPRaytracing FSR (ocean depth)" };
            oceanBuffer.Blit(null, oceanDepthTexture, material, 6);
            mainCamera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, oceanBuffer);

            if (ivaCamera != null)
            {
                ivaBuffer = new CommandBuffer { name = "KSPRaytracing FSR (IVA)" };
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
                buffersMain.RemoveCommandBuffer(CameraEvent.AfterEverything, inputsBuffer);
            if (buffersMain != null && oceanBuffer != null)
                buffersMain.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, oceanBuffer);
            if (buffersIva != null && ivaBuffer != null)
                buffersIva.RemoveCommandBuffer(CameraEvent.AfterEverything, ivaBuffer);
            inputsBuffer = ivaBuffer = oceanBuffer = null;
            buffersMain = buffersIva = null;
            buffersColor = null;
        }

        // The depth and motion vectors FSR reads, the camera's own modes given back when FSR stops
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
                Debug.Log("[KSPRaytracing] FSR off");
            Active = false;
            RestoreCameras();
            ReinitEveCloudsOnSizeChange();
            RestoreUiHdr();
            RestorePostProcessAntialiasing();
            foreach (Behaviour behaviour in disabledAntialiasing)
                if (behaviour != null) behaviour.enabled = true;
            disabledAntialiasing.Clear();
            foreach (FsrJitterHook hook in hooks)
                if (hook != null) Destroy(hook);
            hooks.Clear();
            RemoveInputsBuffer();
            DetachPresentBuffer();
            ReleaseTextures();
            RestoreDepthModes();
            RestoreMipBias();
            mainCamera = null;
            ivaCamera = null;
        }

        // The textures sampled at the render resolution pick the mips for it: blurrier than the display once upscaled.
        // Unity 2019's built-in pipeline has no global mip bias: each mipmapped texture's own (Texture.mipMapBias, its
        // sampler's), its original given back when FSR stops. The textures looked for again when their count changes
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
            float bias = Mathf.Log(RenderSize.x / (float)DisplaySize.x, 2f) + MipBiasOffset;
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

        // FSR's jitter (ffxFsrGetJitterOffset): Halton(2, 3) over 8 x ratio² phases, in render pixels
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
            int phases = Mathf.Max(1, (int)(8f * ratio * ratio));
            jitterIndex = (jitterIndex + 1) % phases;
            jitter = JitterOff ? Vector2.zero : new Vector2(Halton(jitterIndex + 1, 2) - 0.5f, Halton(jitterIndex + 1, 3) - 0.5f);

            // The frame's parameters: Unity's motion vectors are current minus previous in UV, FSR's previous minus
            // current in pixels (both with y along the texture's rows on D3D, see FlipJitterY)
            float fovY = mainCamera.fieldOfView * Mathf.Deg2Rad;
            NativePlugin.SetFsrFrame(FlipJitterX ? -jitter.x : jitter.x, FlipJitterY ? -jitter.y : jitter.y, -RenderSize.x, -RenderSize.y,
                                     mainCamera.nearClipPlane, mainCamera.farClipPlane, fovY, Time.unscaledDeltaTime * 1000f,
                                     Sharpness, reset, DebugView);
            reset = false;
        }

        // The cameras scaled this frame, given back their viewport and projection once all of them are done (at the UI
        // camera, or the next LateUpdate). Their projection given back as it was: a projection of the camera's own (set
        // by KSP or a mod) kept, else reset to Unity's (ResetProjectionMatrix would throw a custom one away for good)
        readonly Dictionary<Camera, Rect> scaled = new Dictionary<Camera, Rect>();
        readonly HashSet<Camera> jittered = new HashSet<Camera>();
        readonly Dictionary<Camera, Matrix4x4> customProjections = new Dictionary<Camera, Matrix4x4>();
        readonly HashSet<Camera> loggedProjections = new HashSet<Camera>();
        float uiDepth;

        void RestoreCameras()
        {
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
        // jittered image: unjittered among jittered pixels, FSR's un-jitter moves them about by the jitter each frame.
        // While EVE's OnPreRender runs, the camera's non-jittered projection is the jittered one (the clouds jittered
        // with the rest, their reprojection following the jitter as a camera motion), the clean one given back in the
        // hook's OnPreRender, after EVE's and before the render's motion vectors (which want the clean one)
        readonly HashSet<Camera> eveCloudCameras = new HashSet<Camera>();
        readonly Dictionary<Camera, Matrix4x4> eveCleanProjections = new Dictionary<Camera, Matrix4x4>();
        readonly HashSet<Camera> loggedEveClouds = new HashSet<Camera>();
        const string EveCloudsRendererName = "DeferredRaymarchedVolumetricCloudsRenderer";

        // Whether the camera has EVE's clouds renderer, and whether the hook (if any) comes before it
        static bool HookBeforeEveClouds(Camera camera, FsrJitterHook hook, out bool hasEveClouds)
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
            // Scatterer's ocean drawn by the main camera this frame (set in its culling, before the OnPreRenders)
            if (camera == mainCamera)
                Shader.SetGlobalFloat(FsrOceanOnProperty, OceanMotion && Shader.GetGlobalInt(ScattererOceanActiveProperty) == 1 ? 1f : 0f);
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
            if (loggedProjections.Add(camera))
                Debug.Log($"[KSPRaytracing] FSR: {camera.name} projection {(custom ? "custom (kept)" : "Unity's")}: {projection.ToString("F4").Replace("\n", " ")}" +
                          (custom ? $" vs Unity's {unity.ToString("F4").Replace("\n", " ")}" : ""));
        }

        // Diagnostics: one frame's camera order, logged on activation
        System.Text.StringBuilder frameLog;
        int frameLogFrame = -1;
        public static bool LogNextFrame;

        void LogCamera(string what, Camera camera)
        {
            if (frameLog == null || frameLogFrame != Time.frameCount) return;
            RenderTexture active = camera.activeTexture;
            frameLog.Append($"{what} {camera.name} (depth {camera.depth}, target {(camera.targetTexture != null ? camera.targetTexture.name : "screen")}, rect {camera.rect}, pixels {camera.pixelWidth}x{camera.pixelHeight}, active {(active != null ? $"{active.name} {active.width}x{active.height}" : "none")}); ");
        }

        // Diagnostics: the sizes other mods' screen-space renderers on the scaled cameras took (EVE's clouds, Scatterer's
        // ocean and scattering size their buffers from the camera's active texture), logged a while after activation
        int sizesLogFrame = -1;

        void LogOtherRendererSizes()
        {
            var log = new System.Text.StringBuilder();
            foreach (Camera camera in scaled.Keys)
            {
                if (camera == null) continue;
                foreach (MonoBehaviour behaviour in camera.GetComponents<MonoBehaviour>())
                {
                    if (behaviour == null) continue;
                    System.Type type = behaviour.GetType();
                    string assembly = type.Assembly.GetName().Name;
                    if (assembly != "Atmosphere" && assembly != "Scatterer") continue;
                    var fields = new System.Text.StringBuilder();
                    foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    {
                        string name = field.Name.ToLowerInvariant();
                        if (field.FieldType == typeof(int) && (name.Contains("width") || name.Contains("height")))
                            fields.Append($" {field.Name}={field.GetValue(behaviour)}");
                        else if (typeof(RenderTexture).IsAssignableFrom(field.FieldType) && field.GetValue(behaviour) is RenderTexture rt && rt != null)
                            fields.Append($" {field.Name}={rt.width}x{rt.height}");
                    }
                    log.Append($"{camera.name}/{type.Name}:{fields}; ");
                }
            }
            Debug.Log($"[KSPRaytracing] FSR other renderers' sizes (render {RenderSize.x}x{RenderSize.y}, display {DisplaySize.x}x{DisplaySize.y}): {log}");
        }

        // EVE's volumetric clouds size their buffers once, from the camera's active texture at their first OnPostRender:
        // made again (ReinitAll, as EVE does on a quality change) when the render size changes, FSR on or off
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
                Debug.Log($"[KSPRaytracing] FSR: EVE's volumetric clouds made again for the render size {size}");
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[KSPRaytracing] FSR: EVE's ReinitAll failed: {e.InnerException?.Message ?? e.Message}");
                eveReinitAll = null;
            }
        }

        // The 3D cameras: the ones drawing to the screen before the UI camera
        bool IsScaled(Camera camera) =>
            camera.targetTexture == null && camera.depth < uiDepth && camera.cameraType == CameraType.Game && camera != uiCamera;

        void OnCameraPreCull(Camera camera)
        {
            LogCamera("pre-cull", camera);
            if (!Active) return;
            if (camera == uiCamera)
            {
                RestoreCameras();
                return;
            }
        }

        // The jitter, from the camera's own OnPreCull (FsrJitterHook): Unity's post-processing stack (TUFX) resets the
        // projection in its OnPreCull on the camera, after the global pre-cull callback; the hook, added later, comes after
        internal void Jitter(Camera camera)
        {
            if (!Active || !scaled.ContainsKey(camera) || !jittered.Add(camera)) return;
            AdvanceJitter();
            SaveProjection(camera);
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 clean = projection;
            camera.nonJitteredProjectionMatrix = projection;
            // FSR's jitter moves the samples by +jitter pixels along the texture's columns and rows; on D3D Unity's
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
                Shader.SetGlobalFloat(FsrSkyMotionOnProperty, SkyMotion ? 1f : 0f);
                Shader.SetGlobalMatrix(FsrMainInverseViewProjProperty, viewProj.inverse);
                Shader.SetGlobalMatrix(FsrMainPreviousViewProjProperty, mainPreviousViewProj);
                Shader.SetGlobalMatrix(FsrSkyInverseViewProjProperty, skyViewProj.inverse);
                Shader.SetGlobalMatrix(FsrSkyPreviousViewProjProperty, skyPreviousViewProj);
                mainPreviousViewProj = viewProj;
                skyPreviousViewProj = skyViewProj;
                mainPreviousFrame = Time.frameCount;
            }

            if (eveCloudCameras.Contains(camera) && !JitterOff)
            {
                eveCleanProjections[camera] = camera.nonJitteredProjectionMatrix;
                camera.nonJitteredProjectionMatrix = projection;
            }
        }

        static readonly int FsrMainInverseViewProjProperty = Shader.PropertyToID("_FsrMainInverseViewProj");
        static readonly int FsrMainPreviousViewProjProperty = Shader.PropertyToID("_FsrMainPreviousViewProj");
        static readonly int FsrSkyInverseViewProjProperty = Shader.PropertyToID("_FsrSkyInverseViewProj");
        static readonly int FsrSkyPreviousViewProjProperty = Shader.PropertyToID("_FsrSkyPreviousViewProj");
        static readonly int FsrOceanDepthProperty = Shader.PropertyToID("_FsrOceanDepth");
        static readonly int FsrOceanOnProperty = Shader.PropertyToID("_FsrOceanOn");
        static readonly int FsrSkyMotionOnProperty = Shader.PropertyToID("_FsrSkyMotionOn");
        static readonly int ScattererOceanActiveProperty = Shader.PropertyToID("ScattererOceanActiveOnCurrentCamera");
        Matrix4x4 mainPreviousViewProj, skyPreviousViewProj;
        int mainPreviousFrame = -10;
        bool motionReset = true;
        static readonly int FsrIvaInverseViewProjProperty = Shader.PropertyToID("_FsrIvaInverseViewProj");
        static readonly int FsrIvaPreviousViewProjProperty = Shader.PropertyToID("_FsrIvaPreviousViewProj");
        Matrix4x4 ivaPreviousViewProj;
        int ivaPreviousFrame = -10;

        // KSP's UI camera, before the UI: the 3D cameras' image (the screen's corner) to FSR, the upscale, its output
        // over the whole screen
        void AttachPresentBuffer(Camera ui)
        {
            if (ui == uiCamera && presentBufferSource == Present && presentBufferOutput == output && presentBufferFlip == FlipInput) return;
            DetachPresentBuffer();
            if (presentBuffer == null) presentBuffer = new CommandBuffer { name = "KSPRaytracing FSR upscale" };
            presentBuffer.Clear();
            var corner = new Vector2(RenderSizeOf(output.width, colorTexture.width), RenderSizeOf(output.height, colorTexture.height));
            material.SetVector(FsrCornerProperty, new Vector4(corner.x, corner.y, FlipInput ? 1f : 0f, 0f));
            presentBuffer.Blit(BuiltinRenderTextureType.CameraTarget, colorTexture, material, 2);
            presentBuffer.IssuePluginEvent(NativePlugin.RenderEventFunc, NativePlugin.RenderEventFsr);
            switch (Present)
            {
                case PresentSource.FsrOutput: presentBuffer.Blit(output, BuiltinRenderTextureType.CameraTarget); break;
                case PresentSource.ColorInput: presentBuffer.Blit(colorTexture, BuiltinRenderTextureType.CameraTarget); break;
                case PresentSource.RawScreen: break; // the screen as the scaled cameras left it (their corner)
                default:
                    presentBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                    presentBuffer.ClearRenderTarget(false, true, Color.magenta);
                    break;
            }
            ui.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, presentBuffer);
            uiCamera = ui;
            presentBufferSource = Present;
            presentBufferOutput = output;
            presentBufferFlip = FlipInput;
        }

        bool presentBufferFlip;
        readonly List<FsrJitterHook> hooks = new List<FsrJitterHook>();

        // Unity's post-processing stack (TUFX): its anti-aliasing (FXAA, SMAA, TAA) off on the scaled cameras while FSR
        // is on (FSR's input wants none, and TAA would jitter on top of FSR), the camera's own mode given back after;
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
                    Debug.Log($"[KSPRaytracing] FSR: post-processing stack found ({assembly.GetName().Name}), its anti-aliasing off while FSR is on");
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
        // FSR is on (a second jitter, or edges blurred before the upscale), on again after
        readonly List<Behaviour> disabledAntialiasing = new List<Behaviour>();
        readonly HashSet<System.Type> loggedAntialiasing = new HashSet<System.Type>();

        void DisableOtherAntialiasing(Camera camera)
        {
            foreach (Behaviour behaviour in camera.GetComponents<Behaviour>())
            {
                if (behaviour == null || !behaviour.enabled || behaviour is FsrJitterHook) continue;
                System.Type type = behaviour.GetType();
                if (type == postProcessLayerType || type.Name.IndexOf("antialias", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                behaviour.enabled = false;
                disabledAntialiasing.Add(behaviour);
                if (loggedAntialiasing.Add(type))
                    Debug.Log($"[KSPRaytracing] FSR: {type.FullName} ({type.Assembly.GetName().Name}) off on {camera.name} while FSR is on");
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
            LogCamera("post-render", camera);
            if (Active && camera == uiCamera && uiCamera != null)
                PresentedFrames++;
        }
    }

    // On each camera FSR scales: the jitter from the camera's own OnPreCull, after the other components' (added later)
    public class FsrJitterHook : MonoBehaviour
    {
        internal FsrUpscaler Owner;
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
