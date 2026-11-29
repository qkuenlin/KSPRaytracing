using System.Linq;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Hardware ray traced shadows for the main directional light. Works with forward rendering (stock KSP) and
    // deferred rendering (Deferred mod). Two backends:
    // - D3D12 (-force-d3d12): Unity 2019.4's experimental DXR API, scene in RaytracingScene.
    // - D3D11 (native mode): the native plugin's own D3D12 device (docs/D3D12Interop.md), scene in NativeScene.
    //
    // Per camera: ray origins are reconstructed from the depth buffer, one shadow ray per pixel is traced, and the
    // resulting mask is written into the sun's screen-space shadow mask by ShadowMaskInjector.
    // Also hosts the ray tracing world debug view (primary rays from the camera into the ray tracing world).
    public class RaytracedShadows : MonoBehaviour
    {
        public static bool Enabled = true;

        // Master switch off (debug window): nothing traced, nothing updated, the native device released
        public static bool Suspended = false;

        // Replaces the screen with primary rays traced from the camera into the ray tracing world
        public static bool WorldDebugView = false;

        // Shows this camera's ray traced shadow mask as is (before it goes into the sun's screen-space shadow mask)
        public static bool ShowRawMask = false;

        // Keep in sync with WorldDebug.shader
        public enum WorldDebugMode { Shaded, Normals, Distance, SunShadow, Categories, InstanceIds }

        static WorldDebugMode worldDebugMode = WorldDebugMode.Shaded;

        public static WorldDebugMode DebugMode
        {
            get => worldDebugMode;
            set
            {
                worldDebugMode = value;

                // Instance ids need the scene rebuilt with hashed masks instead of categories
                RaytracingScene.MaskMode = value == WorldDebugMode.InstanceIds
                    ? RaytracingScene.InstanceMaskMode.InstanceIds
                    : RaytracingScene.InstanceMaskMode.Categories;
            }
        }

        // Pick tool (native mode, world debug view): identifies the object at the screen center
        // Soft shadows (native mode): rays spread over the sun's disc, its apparent size times SunSizeScale (0 = hard)
        public static float SunSizeScale = 1f;
        public static int ShadowSamples = 4;

        // The sun's apparent angular radius seen from the camera (radians), 0 when unknown
        public static float SunAngularRadius { get; private set; }

        public static bool PickRequested;
        public static bool PickShadowRequested; // the object casting the sun shadow at the center instead
        public static string LastPick = "";
        static bool pickingShadow;
        const int PickShadowCasterFlag = 256; // WorldDebugRays.hlsl

        // Latest debug view recorded this frame, so cameras rendering afterwards (IVA InternalCamera) can display it again
        public static Material LatestDebugMaterial { get; private set; }
        public static int LatestDebugFrame { get; private set; } = -1;

        // D3D11 with the native plugin's D3D12 device
        public static bool NativeMode => SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && NativePlugin.Initialized;

        public static bool IsSupported()
        {
            return NativeMode || (SystemInfo.supportsRayTracing && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12);
        }

        const string ShadowRayGenName = "ShadowRayGen";
        const string DebugRayGenName = "DebugRayGen";
        const CameraEvent DebugCameraEvent = CameraEvent.AfterImageEffects;
        const CameraEvent ForwardFadeCameraEvent = CameraEvent.BeforeForwardOpaque;
        const float DebugMaxDistance = 100000f;

        static readonly int RTShadowMaskProperty = Shader.PropertyToID("_RTShadowMask");
        static readonly int RTShadowInputProperty = Shader.PropertyToID("_RTShadowInput");
        static readonly int RTShadowLightDirProperty = Shader.PropertyToID("_RTShadowLightDir");
        static readonly int RTShadowMaxDistanceProperty = Shader.PropertyToID("_RTShadowMaxDistance");
        static readonly int RTShadowAccelerationStructureProperty = Shader.PropertyToID("_RTShadowAccelerationStructure");
        static readonly int RTShadowDynamicAccelerationStructureProperty = Shader.PropertyToID("_RTShadowDynamicAccelerationStructure");
        static readonly int RTShadowHasDynamicProperty = Shader.PropertyToID("_RTShadowHasDynamic");
        static readonly int RTShadowProjectionProperty = Shader.PropertyToID("_RTShadowProjection");
        static readonly int RTShadowCameraToWorldProperty = Shader.PropertyToID("_RTShadowCameraToWorld");
        static readonly int RTShadowBiasProperty = Shader.PropertyToID("_RTShadowBias");
        static readonly int RTShadowUseGBufferNormalsProperty = Shader.PropertyToID("_RTShadowUseGBufferNormals");

        static readonly int RTDebugOutputProperty = Shader.PropertyToID("_RTDebugOutput");
        static readonly int RTDebugTextureProperty = Shader.PropertyToID("_RTDebugTexture");
        static readonly int RTDebugTextureSizeProperty = Shader.PropertyToID("_RTDebugTexture_Size");
        static readonly int RTDebugProjectionProperty = Shader.PropertyToID("_RTDebugProjection");
        static readonly int RTDebugCameraToWorldProperty = Shader.PropertyToID("_RTDebugCameraToWorld");
        static readonly int RTDebugCameraPosProperty = Shader.PropertyToID("_RTDebugCameraPos");
        static readonly int RTDebugMaxDistanceProperty = Shader.PropertyToID("_RTDebugMaxDistance");
        static readonly int RTDebugModeProperty = Shader.PropertyToID("_RTDebugMode");

        static readonly int ShadowFadeCenterAndTypeProperty = Shader.PropertyToID("unity_ShadowFadeCenterAndType");

        static int activeComponents = 0;

        Camera targetCamera;
        RayTracingShader rayTracingShader;
        Material inputsMaterial, debugMaterial;
        RenderTexture inputTexture, shadowMask, debugTexture;
        RenderTexture guideTexture; // denoiser guides (native mode): world normals

        // Shadow rays: before lighting in deferred, after the depth texture in forward (both before the sun's
        // screen-space shadow mask is computed). The event follows the camera's rendering path.
        CommandBuffer shadowCommandBuffer, debugCommandBuffer, forwardFadeCommandBuffer;
        CameraEvent shadowCameraEvent;
        bool shadowBufferAttached, forwardFadeAttached;

        // Native mode: this camera's shadow view in the native plugin, and the textures it was given
        int nativeView = -1;
        int nativeGeneration = -1; // NativePlugin.DeviceGeneration the textures were registered with
        RenderTexture nativeInput, nativeMask, nativeDebug;

        Light mainLight;
        int lastLightSearchFrame = -1000;
        bool loggedCameraInfo = false;

        int layerMask = Settings.DefaultLayerMask;
        float maxDistance = 10000f;
        Vector4 bias = new Vector4(0.01f, 0.001f, 0.0005f, 0f);

        public void Init(int layerMask, float maxDistance)
        {
            this.layerMask = layerMask;
            this.maxDistance = maxDistance;
        }

        RayTracingAccelerationStructure accelerationStructure => RaytracingScene.AccelerationStructure;

        void Start()
        {
            targetCamera = GetComponent<Camera>();

            if (!IsSupported())
            {
                Debug.Log("[KSPRaytracing] Ray traced shadows not supported (needs DXR and -force-d3d12, or the native plugin on D3D11)");
                Destroy(this);
                return;
            }

            bool hasRayTracingShader = ShaderLoader.RayTracingShaders.TryGetValue("RaytracedShadows", out rayTracingShader);
            if ((!NativeMode && !hasRayTracingShader) || ShaderLoader.Find("KSPRaytracing/ShadowInputs") == null)
            {
                Debug.LogError("[KSPRaytracing] Shaders not found in the bundle");
                Destroy(this);
                return;
            }

            if (NativeMode)
            {
                nativeView = NativePlugin.AllocateShadowView();
                if (nativeView < 0)
                {
                    Debug.LogError($"[KSPRaytracing] No native shadow view left for camera {targetCamera.name}");
                    Destroy(this);
                    return;
                }
            }

            inputsMaterial = new Material(ShaderLoader.Find("KSPRaytracing/ShadowInputs"));

            shadowCommandBuffer = new CommandBuffer { name = "KSPRaytracing shadow rays" };
            debugCommandBuffer = new CommandBuffer { name = "KSPRaytracing world debug view" };
            targetCamera.AddCommandBuffer(DebugCameraEvent, debugCommandBuffer);

            // Forward shaders fade the sun's shadows out at the shadow distance, ray traced shadows go beyond it
            forwardFadeCommandBuffer = new CommandBuffer { name = "KSPRaytracing remove shadow fade" };
            forwardFadeCommandBuffer.SetGlobalVector(ShadowFadeCenterAndTypeProperty,
                new Vector4(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, -1f));

            if (NativeMode)
                NativeScene.AddUser();
            else
                RaytracingScene.AddUser();
            activeComponents++;

            Debug.Log($"[KSPRaytracing] Ray traced shadows enabled on camera {targetCamera.name}" + (NativeMode ? $" (native, view {nativeView})" : ""));
        }

        void UpdateCameraEvents()
        {
            bool deferred = targetCamera.actualRenderingPath == RenderingPath.DeferredShading;
            CameraEvent wanted = deferred ? CameraEvent.BeforeLighting : CameraEvent.AfterDepthTexture;

            if (!shadowBufferAttached || wanted != shadowCameraEvent)
            {
                if (shadowBufferAttached) targetCamera.RemoveCommandBuffer(shadowCameraEvent, shadowCommandBuffer);
                targetCamera.AddCommandBuffer(wanted, shadowCommandBuffer);
                shadowCameraEvent = wanted;
                shadowBufferAttached = true;
            }

            if (!deferred)
                targetCamera.depthTextureMode |= DepthTextureMode.Depth;

            if (!deferred && !forwardFadeAttached)
            {
                targetCamera.AddCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                forwardFadeAttached = true;
            }
            else if (deferred && forwardFadeAttached)
            {
                targetCamera.RemoveCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                forwardFadeAttached = false;
            }
        }

        void EnsureTextures()
        {
            Utils.GetCameraRenderDimensions(targetCamera, out int width, out int height);

            if (shadowMask == null || shadowMask.width != width || shadowMask.height != height)
            {
                Utils.ReleaseRenderTexture(ref inputTexture);
                Utils.ReleaseRenderTexture(ref shadowMask);
                Utils.ReleaseRenderTexture(ref guideTexture);

                inputTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBFloat, false);
                shadowMask = Utils.CreateRenderTexture(width, height, RenderTextureFormat.R8, true);
                if (NativeMode)
                    guideTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, false);
            }
        }

        // asin(radius / distance) of the star, in world space (CelestialBody.position is relative to the floating origin)
        static float ComputeSunAngularRadius(Vector3 cameraPosition)
        {
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (sun == null) return 0f;

            double distance = (sun.position - (Vector3d)cameraPosition).magnitude;
            if (distance <= sun.Radius) return 0f;
            return (float)System.Math.Asin(sun.Radius / distance);
        }

        Light FindMainLight()
        {
            if (mainLight != null && mainLight.isActiveAndEnabled && Time.frameCount - lastLightSearchFrame < 60)
                return mainLight;

            lastLightSearchFrame = Time.frameCount;

            int cameraMask = targetCamera.cullingMask;

            mainLight = FindObjectsOfType<Light>()
                .Where(l => l.type == LightType.Directional && l.isActiveAndEnabled && (l.cullingMask & cameraMask & 1) != 0)
                .OrderByDescending(l => l.intensity)
                .FirstOrDefault();

            return mainLight;
        }

        // Picks up new shader instances after ShaderLoader.Load() (debug window "Reload shaders")
        void RefreshShaders()
        {
            if (ShaderLoader.RayTracingShaders.TryGetValue("RaytracedShadows", out RayTracingShader rts) && rts != null)
                rayTracingShader = rts;

            Shader inputsShader = ShaderLoader.Find("KSPRaytracing/ShadowInputs");
            if (inputsShader != null && inputsMaterial.shader != inputsShader)
                inputsMaterial.shader = inputsShader;

            Shader debugShader = ShaderLoader.Find("KSPRaytracing/WorldDebug");
            if (debugShader != null)
            {
                if (debugMaterial == null) debugMaterial = new Material(debugShader);
                else if (debugMaterial.shader != debugShader) debugMaterial.shader = debugShader;
            }
        }

        void OnPreRender()
        {
            if (shadowCommandBuffer == null) return;

            shadowCommandBuffer.Clear();
            debugCommandBuffer.Clear();

            RefreshShaders();
            UpdateCameraEvents();

            Light light = Enabled && !Suspended ? FindMainLight() : null;

            // A new native device (master switch off and on again): register the textures with it again
            if (NativeMode && nativeGeneration != NativePlugin.DeviceGeneration)
            {
                nativeGeneration = NativePlugin.DeviceGeneration;
                nativeInput = nativeMask = nativeDebug = null;
            }

            // Shared between cameras (near + far camera when KSP doesn't merge them): updated and built once per frame
            if (light == null || (!NativeMode && !RaytracingScene.Update(layerMask, maxDistance, targetCamera)))
            {
                ShadowMaskInjector.Deactivate();
                return;
            }

            if (NativeMode)
                NativeScene.Update(layerMask, maxDistance, targetCamera);

            EnsureTextures();

            Vector3 lightDir = -light.transform.forward;
            bool deferred = targetCamera.actualRenderingPath == RenderingPath.DeferredShading;

            if (!NativeMode && RaytracingScene.ClaimBuildThisFrame())
            {
                shadowCommandBuffer.BuildRayTracingAccelerationStructure(accelerationStructure);
                if (RaytracingScene.DynamicStructure != null)
                    shadowCommandBuffer.BuildRayTracingAccelerationStructure(RaytracingScene.DynamicStructure);
            }

            // Ray origins: world positions from depth, pushed along the normal and towards the light
            inputsMaterial.SetMatrix(RTShadowProjectionProperty, targetCamera.projectionMatrix);
            inputsMaterial.SetMatrix(RTShadowCameraToWorldProperty, targetCamera.cameraToWorldMatrix);
            inputsMaterial.SetVector(RTShadowLightDirProperty, lightDir);
            inputsMaterial.SetVector(RTShadowBiasProperty, bias);
            inputsMaterial.SetFloat(RTShadowUseGBufferNormalsProperty, deferred ? 1f : 0f);
            shadowCommandBuffer.Blit(null, inputTexture, inputsMaterial, 0);
            if (NativeMode && guideTexture != null && inputsMaterial.passCount > 1)
                shadowCommandBuffer.Blit(null, guideTexture, inputsMaterial, 1);

            if (NativeMode)
            {
                // The native plugin copies the ray origins to its D3D12 device and the mask back, on the render thread
                if (nativeInput != inputTexture || nativeMask != shadowMask)
                {
                    NativePlugin.SetShadowView(nativeView, inputTexture, shadowMask, inputsMaterial.passCount > 1 ? guideTexture : null);
                    nativeInput = inputTexture;
                    nativeMask = shadowMask;
                }

                SunAngularRadius = ComputeSunAngularRadius(targetCamera.transform.position);
                NativePlugin.SetShadowParams(nativeView, lightDir, maxDistance, SunAngularRadius * SunSizeScale, ShadowSamples);
                NativePlugin.SetShadowCamera(nativeView, targetCamera);
                shadowCommandBuffer.IssuePluginEventAndData(NativePlugin.RenderEventAndDataFunc, NativePlugin.RenderEventShadows, (System.IntPtr)nativeView);
            }
            else
            {
                shadowCommandBuffer.SetRayTracingShaderPass(rayTracingShader, "KSPRaytracing");
                BindStructures(shadowCommandBuffer);
                shadowCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTShadowInputProperty, inputTexture);
                shadowCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTShadowMaskProperty, shadowMask);
                shadowCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTShadowLightDirProperty, lightDir);
                shadowCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTShadowMaxDistanceProperty, maxDistance);
                shadowCommandBuffer.DispatchRays(rayTracingShader, ShadowRayGenName, (uint)shadowMask.width, (uint)shadowMask.height, 1, targetCamera);
            }

            ShadowMaskInjector.Activate(light, shadowMask);

            if (!loggedCameraInfo)
            {
                loggedCameraInfo = true;
                Debug.Log($"[KSPRaytracing] {targetCamera.name}: {targetCamera.actualRenderingPath}, mask {shadowMask.width}x{shadowMask.height}, " +
                          $"camera {targetCamera.pixelWidth}x{targetCamera.pixelHeight}, target {(targetCamera.targetTexture != null ? targetCamera.targetTexture.width + "x" + targetCamera.targetTexture.height : "screen")}, " +
                          $"MSAA {(targetCamera.allowMSAA ? QualitySettings.antiAliasing : 0)}, HDR {targetCamera.allowHDR}, depth texture {targetCamera.depthTextureMode}");
            }

            if (ShowRawMask)
                debugCommandBuffer.Blit(shadowMask, BuiltinRenderTextureType.CameraTarget);

            if (WorldDebugView && debugMaterial != null)
                RecordWorldDebugView(lightDir);
            else if (NativeMode)
                NativePlugin.SetDebugParams(nativeView, false, 0, Vector4.zero, Vector4.zero, Matrix4x4.identity, Vector3.zero, 0f, 0f);
        }

        static void OnPickReadback(AsyncGPUReadbackRequest request, bool shadow)
        {
            string prefix = shadow ? "Shadow caster: " : "Pick: ";
            if (request.hasError)
            {
                LastPick = prefix + "readback failed";
                return;
            }

            Vector4 data = request.GetData<Vector4>()[0];
            float hit = data.w;
            if (hit < 0.5f)
            {
                LastPick = prefix + (shadow ? (data.z <= 0f ? "no shadow ray at the center (sky)" : "none, lit at the center") : "nothing at the center");
                Debug.Log("[KSPRaytracing] " + LastPick);
                return;
            }

            // Shadow caster: traced from the shadow pass's own ray origin at the center, x = distance (negative: back face)
            if (shadow)
                prefix += $"hit at {Mathf.Abs(data.x):F3} m, {(data.x < 0f ? "back" : "front")} face, ";

            int input = NativePlugin.GetTlasInput((int)hit - 1, out long generation);
            LastPick = prefix + (input < 0 ? "instance no longer known, pick again" : NativeScene.DescribeInstance(generation, input));
            Debug.Log("[KSPRaytracing] " + LastPick.Replace("\n", " | "));
        }

        void OnPostRender()
        {
            // Other cameras (scaled space, IVA, reflection probes) keep their regular shadows
            ShadowMaskInjector.Deactivate();
        }

        // The skinned-only structure is bound to its own slot, or the static one again when there is none
        // (the slot must stay bound)
        void BindStructures(CommandBuffer cmd)
        {
            var dynamic = RaytracingScene.DynamicStructure;
            cmd.SetRayTracingAccelerationStructure(rayTracingShader, RTShadowAccelerationStructureProperty, accelerationStructure);
            cmd.SetRayTracingAccelerationStructure(rayTracingShader, RTShadowDynamicAccelerationStructureProperty, dynamic ?? accelerationStructure);
            cmd.SetRayTracingFloatParam(rayTracingShader, RTShadowHasDynamicProperty, dynamic != null ? 1f : 0f);
        }

        void RecordWorldDebugView(Vector3 lightDir)
        {
            Utils.GetCameraRenderDimensions(targetCamera, out int width, out int height);

            if (debugTexture == null || debugTexture.width != width || debugTexture.height != height)
            {
                Utils.ReleaseRenderTexture(ref debugTexture);
                debugTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBFloat, true);
            }

            Matrix4x4 proj = targetCamera.projectionMatrix;
            var projParams = new Vector4(proj[0, 0], proj[1, 1], proj[0, 2], proj[1, 2]);
            Vector3 camPos = targetCamera.transform.position;
            var camPosParam = new Vector4(camPos.x, camPos.y, camPos.z, targetCamera.nearClipPlane);
            Matrix4x4 cameraToWorld = targetCamera.cameraToWorldMatrix;

            if (NativeMode)
            {
                // Traced by the plugin at this camera's shadow event (issued above), right after the shadow rays
                if (nativeDebug != debugTexture)
                {
                    NativePlugin.SetDebugView(nativeView, debugTexture);
                    nativeDebug = debugTexture;
                }

                pickingShadow = PickShadowRequested && NativeMode;
                NativePlugin.SetDebugParams(nativeView, true, (int)worldDebugMode | (pickingShadow ? PickShadowCasterFlag : 0), projParams, camPosParam, cameraToWorld, lightDir, DebugMaxDistance, maxDistance);
            }
            else
            {
                BindStructures(shadowCommandBuffer);
                shadowCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTDebugOutputProperty, debugTexture);
                shadowCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTDebugProjectionProperty, projParams);
                shadowCommandBuffer.SetRayTracingMatrixParam(rayTracingShader, RTDebugCameraToWorldProperty, cameraToWorld);
                shadowCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTDebugCameraPosProperty, camPosParam);
                shadowCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTDebugMaxDistanceProperty, DebugMaxDistance);
                shadowCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTShadowLightDirProperty, lightDir);
                shadowCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTShadowMaxDistanceProperty, maxDistance);
                shadowCommandBuffer.DispatchRays(rayTracingShader, DebugRayGenName, (uint)width, (uint)height, 1, targetCamera);
            }

            debugMaterial.SetTexture(RTDebugTextureProperty, debugTexture);
            debugMaterial.SetVector(RTDebugTextureSizeProperty, new Vector4(width, height, 0, 0));
            debugMaterial.SetVector(RTDebugProjectionProperty, projParams);
            debugMaterial.SetMatrix(RTDebugCameraToWorldProperty, cameraToWorld);
            debugMaterial.SetVector(RTDebugCameraPosProperty, camPosParam);
            debugMaterial.SetInt(RTDebugModeProperty, (int)worldDebugMode);
            debugMaterial.SetVector(RTShadowLightDirProperty, lightDir);

            debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, debugMaterial, 0);

            // The debug texture's w is the TLAS instance index + 1 of the hit (native backend)
            if ((PickRequested || pickingShadow) && NativeMode)
            {
                bool shadow = pickingShadow;
                PickRequested = PickShadowRequested = pickingShadow = false;
                debugCommandBuffer.RequestAsyncReadback(debugTexture, 0, width / 2, 1, height / 2, 1, 0, 1,
                                                        r => OnPickReadback(r, shadow));
            }

            LatestDebugMaterial = debugMaterial;
            LatestDebugFrame = Time.frameCount;
        }

        void OnDestroy()
        {
            if (shadowCommandBuffer == null) return; // destroyed in Start (unsupported)

            ShadowMaskInjector.Deactivate();

            if (targetCamera != null)
            {
                if (shadowBufferAttached) targetCamera.RemoveCommandBuffer(shadowCameraEvent, shadowCommandBuffer);
                if (forwardFadeAttached) targetCamera.RemoveCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                targetCamera.RemoveCommandBuffer(DebugCameraEvent, debugCommandBuffer);
            }

            shadowCommandBuffer.Release();
            debugCommandBuffer.Release();
            forwardFadeCommandBuffer.Release();
            shadowCommandBuffer = null;

            if (nativeView >= 0)
            {
                NativePlugin.FreeShadowView(nativeView);
                nativeView = -1;
                NativeScene.RemoveUser();
            }
            else
            {
                RaytracingScene.RemoveUser();
            }

            if (--activeComponents == 0)
                ShadowMaskInjector.Release();

            Utils.ReleaseRenderTexture(ref inputTexture);
            Utils.ReleaseRenderTexture(ref shadowMask);
            Utils.ReleaseRenderTexture(ref guideTexture);
            Utils.ReleaseRenderTexture(ref debugTexture);

            if (debugMaterial != null) Destroy(debugMaterial);
            if (inputsMaterial != null) Destroy(inputsMaterial);
        }
    }
}
