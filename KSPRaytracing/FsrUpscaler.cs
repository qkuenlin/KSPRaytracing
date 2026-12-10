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
        public static bool DebugView = false;
        public static bool FlipJitterX = false;  // checks: the signs of the jitter against FSR's
        public static bool FlipJitterY = false;
        public static bool JitterOff = false;    // check: no jitter (FSR as a spatial upscaler, blurry)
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
        CommandBuffer inputsBuffer, ivaBuffer;
        Camera buffersMain, buffersIva; // the cameras the buffers are on
        RenderTexture buffersColor;     // the textures they were recorded with
        Material material;
        RenderTexture colorTexture, depthTexture, motionTexture, output;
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

        void OnFloatingOriginShift(Vector3d offset, Vector3d nonFrame) => reset = true;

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

            RenderSize = new Vector2Int(renderWidth, renderHeight);
            DisplaySize = new Vector2Int(displayWidth, displayHeight);
            if (!Active)
            {
                reset = true;
                LogNextFrame = true;
            }
            Active = true;
            ScaleViewports();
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
            foreach (RenderTexture texture in new[] { colorTexture, depthTexture, motionTexture, output })
                if (texture != null)
                {
                    texture.Release();
                    Destroy(texture);
                }
            colorTexture = depthTexture = motionTexture = output = null;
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
            if (buffersIva != null && ivaBuffer != null)
                buffersIva.RemoveCommandBuffer(CameraEvent.AfterEverything, ivaBuffer);
            inputsBuffer = ivaBuffer = null;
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
            RemoveInputsBuffer();
            DetachPresentBuffer();
            ReleaseTextures();
            RestoreDepthModes();
            mainCamera = null;
            ivaCamera = null;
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
        }

        // Before the jitter: whether the camera's projection is its own (not Unity's from its field of view)
        void SaveProjection(Camera camera)
        {
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 unity = Matrix4x4.Perspective(camera.fieldOfView, camera.aspect, camera.nearClipPlane, camera.farClipPlane);
            bool custom = false;
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(projection[i] - unity[i]) > 1e-4f * Mathf.Max(1f, Mathf.Abs(unity[i]))) custom = true;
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
            frameLog.Append($"{what} {camera.name} (depth {camera.depth}, target {(camera.targetTexture != null ? camera.targetTexture.name : "screen")}, rect {camera.rect}, pixels {camera.pixelWidth}x{camera.pixelHeight}); ");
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
            if (!scaled.ContainsKey(camera) || !jittered.Add(camera)) return;
            AdvanceJitter();
            SaveProjection(camera);
            Matrix4x4 projection = camera.projectionMatrix;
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
        }

        static readonly int FsrIvaInverseViewProjProperty = Shader.PropertyToID("_FsrIvaInverseViewProj");
        static readonly int FsrIvaPreviousViewProjProperty = Shader.PropertyToID("_FsrIvaPreviousViewProj");
        Matrix4x4 ivaPreviousViewProj;
        int ivaPreviousFrame = -10;

        // KSP's UI camera, before the UI: the 3D cameras' image (the screen's corner) to FSR, the upscale, its output
        // over the whole screen
        void AttachPresentBuffer(Camera ui)
        {
            if (ui == uiCamera && presentBufferSource == Present && presentBufferOutput == output) return;
            DetachPresentBuffer();
            if (presentBuffer == null) presentBuffer = new CommandBuffer { name = "KSPRaytracing FSR upscale" };
            presentBuffer.Clear();
            var corner = new Vector2(RenderSizeOf(output.width, colorTexture.width), RenderSizeOf(output.height, colorTexture.height));
            presentBuffer.Blit(BuiltinRenderTextureType.CameraTarget, colorTexture, corner, Vector2.zero);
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
        }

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
}
