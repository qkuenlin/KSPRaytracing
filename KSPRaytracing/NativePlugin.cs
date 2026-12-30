using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace KSPRaytracing
{
    // KSPRaytracingNative.dll: ray tracing on a separate D3D12 device while KSP renders with D3D11.
    // See docs/D3D12Interop.md.
    //
    // The DLL lives in GameData/KSPRaytracing/PluginData: KSP tries to load every .dll elsewhere in GameData as a C#
    // assembly (and breaks the loading on a native one), but skips PluginData folders.
    // Unity's Mono resolves [DllImport] with its own search paths and doesn't reuse a module loaded with LoadLibrary,
    // so the exports are called through GetProcAddress delegates instead.
    public static class NativePlugin
    {
        const string DllName = "KSPRaytracingNative";

        public static bool Loaded { get; private set; }
        public static bool Initialized { get; private set; }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibrary(string path);

        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        delegate bool InitializeFn(IntPtr d3d11Resource);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetStatusFn(StringBuilder buffer, int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void ShutdownFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int PopLogFn(StringBuilder buffer, int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetTimeFn(float time);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr GetRenderEventFuncFn();

        // Keep in sync with NativeStats in Plugin.cpp
        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            // GPU time per stage, last frame
            public float gpuTotalMs, gpuMeshBuildsMs, gpuSkinningMs, gpuTlasMs, gpuShadowsMs, gpuDebugMs, gpuDenoiseMs, gpuGIMs, gpuGIDenoiseMs, gpuGIUpsampleMs;
            public float gpuReflectionsMs, gpuReflectionsDenoiseMs, gpuReflectionsUpsampleMs, gpuGlassMs;
            public float gpuGITraceMs, gpuGIShadeMs, gpuReflectionsTraceMs, gpuReflectionsShadeMs; // split passes (the single pass: gpuGIMs, gpuReflectionsMs)
            public float gpuGIScreenMs, gpuReflectionsScreenMs; // the screen trace before the split passes' ray tracing
            public int staticMeshes, skinnedMeshes, skinnedInstances, tlasInstances, missingInstances, pendingReadbacks;
            public int blasBuilds, refits, rebuilds, posed; // last frame
            public long staticGeometryBytes, staticBlasBytes, skinnedBytes, tlasBytes, textureBytes;
            public long uploadBytes, scratchBytes; // NVRHI's chunk pools
            public long processCommitBytes;        // the whole KSP process
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        delegate bool GetStatsFn(out Stats stats, int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetDebugLayerFn([MarshalAs(UnmanagedType.I1)] bool enabled);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetSkinnedRefitFn([MarshalAs(UnmanagedType.I1)] bool enabled);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetViewFn(int view, IntPtr inputTexture, IntPtr maskTexture, IntPtr guideTexture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetViewCameraFn(int view, [In] float[] projection, [In] float[] cameraPos, [In] float[] cameraToWorld, [In] float[] viewProj);
        delegate void SetViewOceanFn(int view, float centerX, float centerY, float centerZ, float radius, float r, float g, float b);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGuideDebugModeFn(int mode);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetSigmaFn([MarshalAs(UnmanagedType.I1)] bool enabled);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetSigmaSettingsFn(float planeDistanceSensitivity, int maxStabilizedFrameNum, float disocclusionThreshold, float splitScreen);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetShadowParamsFn(int view, float lightX, float lightY, float lightZ, float maxDistance, float sunRadius, int samples);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void RegisterMeshFn(int id, IntPtr vertexBuffer, IntPtr indexBuffer, int vertexCount, int stride, int positionOffset,
                                     int positionFormat, int index32, int submeshCount, [In] int[] submeshes,
                                     int vertexData, [In] IntPtr[] attributeBuffers, [In] int[] attributeLayouts, [In] float[] bounds);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void RegisterTextureFn(int id, IntPtr texture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void ReplaceMeshFn(int replacement, int replaced);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetScatterMinSizeFn(float size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void RegisterScatterGroupFn(int id, IntPtr buffer, int count, int stride, int meshId, int materialSet, float scale,
                                             float normalX, float normalY, float normalZ, IntPtr vertexBuffer, int vertexCount,
                                             IntPtr indexBuffer, int indexCount, float cullDistance, [In] float[] worldRotation);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetCameraPositionFn(float x, float y, float z);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetClutterLimitFn(int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetClutterDistanceFn(float distance);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void RegisterMaterialSetFn(int id, [In] NativeScene.MaterialEntry[] entries, int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void ReleaseMeshFn(int id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void RegisterSkinnedMeshFn(int id, [In] float[] positions, [In] int[] boneIndices, [In] float[] boneWeights, int vertexCount,
                                            [In] int[] indices, int indexCount, [In] int[] submeshIndexCounts, int submeshCount,
                                            [In] float[] normals, [In] float[] uv0, [In] float[] uv1, [In] float[] colors);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void CreateSkinnedInstanceFn(int id, int meshId, int boneCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetSkinnedPoseFn(int id, [In] float[] matrices, int boneCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetDebugViewFn(int view, IntPtr outputTexture, IntPtr environmentTexture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetDebugParamsFn(int view, int enabled, int mode, [In] float[] projection, [In] float[] cameraPos, [In] float[] cameraToWorld,
                                       float lightX, float lightY, float lightZ, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGIViewFn(int view, IntPtr outputTexture, IntPtr environmentTexture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGIParamsFn(int view, int enabled, int mode, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGlassViewFn(int view, IntPtr outputTexture, IntPtr environmentTexture, IntPtr positionsTexture, IntPtr normalsTexture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGlassParamsFn(int view, int enabled, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGIDenoiserFn(int mode, int maxAccumulatedFrames, float prepassBlurRadius);
        delegate void SetGISpecularFn(int enabled);
        delegate void SetEonDiffuseFn(int enabled);
        delegate void SetMissAmbientFn(float ambient);
        delegate void SetSpecularResolveFn(int mode, float strength);
        delegate void SetSplitIndirectFn(int enabled);
        delegate void SetGICheckerboardFn(int mask);
        delegate void SetScreenTraceFn(int kind, int enabled, int steps, float maxDistance, float thickness, int emission);
        delegate void SetScreenMaterialFn(int view, IntPtr albedoTexture, IntPtr specularTexture);
        delegate void SetUpscaleTexturesFn(IntPtr[] textures, int count);
        delegate void SetUpscaleFrameFn(int type, int scaling, int model, float jitterX, float jitterY, float motionScaleX, float motionScaleY, float cameraNear,
                                    float cameraFar, float fovY, float frameTimeMs, float sharpness, int reset, int debugView);
        delegate float GetUpscaleGpuMsFn();
        delegate int GetUpscaleInfoFn(System.Text.StringBuilder buffer, int size);
        delegate int GetUpscaleErrorFn(int type, System.Text.StringBuilder buffer, int size);
        delegate void PrepareUpscalerFn(int type);
        delegate int GetUpscalerStateFn(int type);
        delegate int GetUpscaleRenderSizeFn(int type, int scaling, int displayWidth, int displayHeight, out int renderWidth, out int renderHeight);
        delegate void SetRayReconstructionFn(int enabled, int model, int mainView, int ivaView);
        delegate void SetUpscaleInputsViewFn(int view);
        delegate void SetHighlightGlowFn(float falloff);
        delegate void SetUpscaleLayersFn(int layers, int distortion, int raw);
        delegate int GetRayReconstructionErrorFn(int type, System.Text.StringBuilder buffer, int size);
        delegate int GetRayReconstructedFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetRelaxAntilagFn(int gi, int reflections);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetNrdValidationFn(int mode);
        delegate void SetGIScaleFn(int gi, int reflections);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetGILightsFn([In] float[] lights, int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetInstancesFn([In] NativeScene.Instance[] instances, int count);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetTlasInputFn(int tlasIndex, out long generation);

        static InitializeFn initialize;
        static GetStatusFn getStatus;
        static ShutdownFn shutdown;
        static PopLogFn popLog;
        static SetTimeFn setTime;
        static GetStatsFn getStats;
        static SetDebugLayerFn setDebugLayer;
        static SetSkinnedRefitFn setSkinnedRefit;
        static SetViewFn setView;
        static SetShadowParamsFn setShadowParams;
        static SetViewCameraFn setViewCamera;
        static SetViewOceanFn setViewOcean;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetViewRayMaskFn(int view, int mask);
        static SetViewRayMaskFn setViewRayMask;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr CommitOceanSurfaceFn([In] OceanSurfaceFrame frame, int size);
        static CommitOceanSurfaceFn commitOceanSurface;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetWaterViewFn(int view, IntPtr maskTexture);
        static SetWaterViewFn setWaterView;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetWaterParamsFn(int view, int samples);
        static SetWaterParamsFn setWaterParams;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CommitViewFrameFn(int view);
        static CommitViewFrameFn commitViewFrame;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetShadowStabilizationFn(int view, int frames);
        static SetShadowStabilizationFn setShadowStabilization;

        // SIGMA's stabilized frames for a view this frame (at most the setting), -1: the setting
        public static void SetShadowStabilization(int view, int frames)
        {
            if (Initialized && setShadowStabilization != null) setShadowStabilization(view, frames);
        }
        static SetGuideDebugModeFn setGuideDebugMode;
        static SetSigmaFn setSigma;
        static SetSigmaSettingsFn setSigmaSettings;
        static RegisterMeshFn registerMesh;
        static RegisterTextureFn registerTexture;
        static ReplaceMeshFn replaceMesh;
        static RegisterScatterGroupFn registerScatterGroup;
        static SetScatterMinSizeFn setScatterMinSize;
        static SetCameraPositionFn setCameraPosition;
        static SetClutterLimitFn setClutterLimit;
        static SetClutterDistanceFn setClutterDistance;
        static RegisterMaterialSetFn registerMaterialSet;
        static ReleaseMeshFn releaseMesh;
        static SetInstancesFn setInstances;
        static GetTlasInputFn getTlasInput;
        static RegisterSkinnedMeshFn registerSkinnedMesh;
        static CreateSkinnedInstanceFn createSkinnedInstance;
        static SetSkinnedPoseFn setSkinnedPose;
        static SetDebugViewFn setDebugView;
        static SetDebugParamsFn setDebugParams;
        static SetGIViewFn setGIView, setReflectionView;
        static SetGIParamsFn setGIParams, setReflectionParams;
        static SetGlassViewFn setGlassView;
        static SetGlassParamsFn setGlassParams;
        static SetGIDenoiserFn setGIDenoiser, setReflectionDenoiser;
        static SetRelaxAntilagFn setRelaxAntilag;
        static SetNrdValidationFn setNrdValidation;
        static SetGISpecularFn setGISpecular;
        static SetEonDiffuseFn setEonDiffuse;
        static SetMissAmbientFn setMissAmbient;
        static SetSpecularResolveFn setSpecularResolve;
        static SetSplitIndirectFn setSplitIndirect;
        static SetGICheckerboardFn setGICheckerboard;
        static SetScreenTraceFn setScreenTrace;
        static SetUpscaleTexturesFn setUpscaleTextures;
        static SetUpscaleFrameFn setUpscaleFrame;
        static GetUpscaleGpuMsFn getUpscaleGpuMs;
        static GetUpscaleInfoFn getUpscaleInfo;
        static GetUpscaleErrorFn getUpscaleError;
        static PrepareUpscalerFn prepareUpscaler;
        static GetUpscalerStateFn getUpscalerState;
        static GetUpscaleRenderSizeFn getUpscaleRenderSize;
        static SetRayReconstructionFn setRayReconstruction;
        static SetUpscaleInputsViewFn setUpscaleInputsView;
        static SetHighlightGlowFn setHighlightGlow;
        static SetUpscaleLayersFn setUpscaleLayers;
        static GetRayReconstructionErrorFn getRayReconstructionError;
        static GetRayReconstructedFn getRayReconstructed;
        static SetScreenMaterialFn setScreenMaterial;
        static SetGIScaleFn setGIScale;
        static SetGILightsFn setGILights;
        static readonly float[] debugProjection = new float[4], debugCameraPos = new float[4], debugCameraToWorld = new float[9];

        // For CommandBuffer.IssuePluginEvent / IssuePluginEventAndData (run on Unity's render thread)
        public static IntPtr RenderEventFunc { get; private set; }
        public static IntPtr RenderEventAndDataFunc { get; private set; }

        // Keep in sync with RenderEvent in Plugin.cpp
        public const int RenderEventView = 2; // with data: view index
        public const int RenderEventShutdown = 3;
        public const int RenderEventReloadShaders = 4;
        public const int RenderEventGlass = 5; // with data: view index (after its shadow event)
        public const int RenderEventUpscale = 6; // the upscale (Upscaling), after the main camera
        public const int RenderEventPrepareUpscaler = 7;
        public const int RenderEventOceanSurface = 8; // with data: CommitOceanSurface's

        // Keep in sync with OceanSurface.h's Frame
        public const int OceanSurfaceTextures = 9;
        public const uint OceanSurfacePassShade = 1; // size[2]: the pass, the surface 0
        // RenderEventGlass' data, with the view (Plugin.cpp): the water's G-buffer, its sun shadows traced, no mirrors
        public const int GlassEventWater = 0x100, GlassEventWaterShadows = 0x200, GlassEventNoMirrors = 0x400;
        [StructLayout(LayoutKind.Sequential)]
        public class OceanSurfaceFrame
        {
            // Ocean depth, scene depth, the waves' maps 1 to 4, slope variance; outputs: depth, normals
            // Shade: image, shadowed ocean, mask, positions; 7: output
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = OceanSurfaceTextures)] public IntPtr[] textures = new IntPtr[OceanSurfaceTextures];
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 44)] public float[] constants = new float[44];
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public uint[] size = new uint[4];
        }

        // The data of the frame's RenderEventOceanSurface, zero when it can't be made
        public static IntPtr CommitOceanSurface(OceanSurfaceFrame frame) =>
            Initialized && commitOceanSurface != null ? commitOceanSurface(frame, Marshal.SizeOf(typeof(OceanSurfaceFrame))) : IntPtr.Zero;

        // Reads the native shaders again (PluginData/Shaders/*.cso, embedded copies otherwise) on the render thread
        public static void ReloadShaders()
        {
            if (Initialized) GL.IssuePluginEvent(RenderEventFunc, RenderEventReloadShaders);
        }

        // Bumped by every successful Initialize: textures registered with an earlier device must be registered again
        public static int DeviceGeneration { get; private set; }

        // Frame of the last ShutdownOnRenderThread: the device is gone once the render thread got there
        static int shutdownFrame = -1000;
        const int ShutdownFrames = 10;
        public static bool ShuttingDown => !Initialized && Time.frameCount - shutdownFrame < ShutdownFrames;

        // Keep in sync with MaxViews in Plugin.cpp
        const int MaxViews = 8;
        static readonly bool[] shadowViewsUsed = new bool[MaxViews];

        public static bool Load()
        {
            if (Loaded) return true;

            string path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "..", "PluginData", DllName + ".dll"));

            if (!File.Exists(path))
            {
                Debug.LogError($"[KSPRaytracing] Native plugin not found at {path}");
                return false;
            }

            IntPtr module = LoadLibrary(path);
            if (module == IntPtr.Zero)
            {
                Debug.LogError($"[KSPRaytracing] Failed to load {path} (error {Marshal.GetLastWin32Error()})");
                return false;
            }

            initialize = GetExport<InitializeFn>(module, "KSPRT_Initialize");
            getStatus = GetExport<GetStatusFn>(module, "KSPRT_GetStatus");
            shutdown = GetExport<ShutdownFn>(module, "KSPRT_Shutdown");
            popLog = GetExport<PopLogFn>(module, "KSPRT_PopLog");
            setTime = GetExport<SetTimeFn>(module, "KSPRT_SetTime");
            getStats = GetExport<GetStatsFn>(module, "KSPRT_GetStats");
            setDebugLayer = GetExport<SetDebugLayerFn>(module, "KSPRT_SetDebugLayer");
            setSkinnedRefit = GetExport<SetSkinnedRefitFn>(module, "KSPRT_SetSkinnedRefit");
            setView = GetExport<SetViewFn>(module, "KSPRT_SetView");
            setShadowParams = GetExport<SetShadowParamsFn>(module, "KSPRT_SetShadowParams");
            setViewCamera = GetExport<SetViewCameraFn>(module, "KSPRT_SetViewCamera");
            setViewOcean = GetExport<SetViewOceanFn>(module, "KSPRT_SetViewOcean");
            setViewRayMask = GetExport<SetViewRayMaskFn>(module, "KSPRT_SetViewRayMask");
            commitOceanSurface = GetExport<CommitOceanSurfaceFn>(module, "KSPRT_CommitOceanSurface");
            setWaterView = GetExport<SetWaterViewFn>(module, "KSPRT_SetWaterView");
            setWaterParams = GetExport<SetWaterParamsFn>(module, "KSPRT_SetWaterParams");
            commitViewFrame = GetExport<CommitViewFrameFn>(module, "KSPRT_CommitViewFrame");
            setShadowStabilization = GetExport<SetShadowStabilizationFn>(module, "KSPRT_SetShadowStabilization");
            setGuideDebugMode = GetExport<SetGuideDebugModeFn>(module, "KSPRT_SetGuideDebugMode");
            setSigma = GetExport<SetSigmaFn>(module, "KSPRT_SetSigma");
            setSigmaSettings = GetExport<SetSigmaSettingsFn>(module, "KSPRT_SetSigmaSettings");
            registerMesh = GetExport<RegisterMeshFn>(module, "KSPRT_RegisterMesh");
            registerTexture = GetExport<RegisterTextureFn>(module, "KSPRT_RegisterTexture");
            replaceMesh = GetExport<ReplaceMeshFn>(module, "KSPRT_ReplaceMesh");
            registerScatterGroup = GetExport<RegisterScatterGroupFn>(module, "KSPRT_RegisterScatterGroup");
            setScatterMinSize = GetExport<SetScatterMinSizeFn>(module, "KSPRT_SetScatterMinSize");
            setCameraPosition = GetExport<SetCameraPositionFn>(module, "KSPRT_SetCameraPosition");
            setClutterLimit = GetExport<SetClutterLimitFn>(module, "KSPRT_SetClutterLimit");
            setClutterDistance = GetExport<SetClutterDistanceFn>(module, "KSPRT_SetClutterDistance");
            registerMaterialSet = GetExport<RegisterMaterialSetFn>(module, "KSPRT_RegisterMaterialSet");
            releaseMesh = GetExport<ReleaseMeshFn>(module, "KSPRT_ReleaseMesh");
            setInstances = GetExport<SetInstancesFn>(module, "KSPRT_SetInstances");
            getTlasInput = GetExport<GetTlasInputFn>(module, "KSPRT_GetTlasInput");
            registerSkinnedMesh = GetExport<RegisterSkinnedMeshFn>(module, "KSPRT_RegisterSkinnedMesh");
            createSkinnedInstance = GetExport<CreateSkinnedInstanceFn>(module, "KSPRT_CreateSkinnedInstance");
            setSkinnedPose = GetExport<SetSkinnedPoseFn>(module, "KSPRT_SetSkinnedPose");
            setDebugView = GetExport<SetDebugViewFn>(module, "KSPRT_SetDebugView");
            setDebugParams = GetExport<SetDebugParamsFn>(module, "KSPRT_SetDebugParams");
            setGIView = GetExport<SetGIViewFn>(module, "KSPRT_SetGIView");
            setGIParams = GetExport<SetGIParamsFn>(module, "KSPRT_SetGIParams");
            setReflectionView = GetExport<SetGIViewFn>(module, "KSPRT_SetReflectionView");
            setReflectionParams = GetExport<SetGIParamsFn>(module, "KSPRT_SetReflectionParams");
            setGlassView = GetExport<SetGlassViewFn>(module, "KSPRT_SetGlassView");
            setGlassParams = GetExport<SetGlassParamsFn>(module, "KSPRT_SetGlassParams");
            setGIDenoiser = GetExport<SetGIDenoiserFn>(module, "KSPRT_SetGIDenoiser");
            setReflectionDenoiser = GetExport<SetGIDenoiserFn>(module, "KSPRT_SetReflectionDenoiser");
            setRelaxAntilag = GetExport<SetRelaxAntilagFn>(module, "KSPRT_SetRelaxAntilag");
            setNrdValidation = GetExport<SetNrdValidationFn>(module, "KSPRT_SetNrdValidation");
            setGISpecular = GetExport<SetGISpecularFn>(module, "KSPRT_SetGISpecular");
            setEonDiffuse = GetExport<SetEonDiffuseFn>(module, "KSPRT_SetEonDiffuse");
            setMissAmbient = GetExport<SetMissAmbientFn>(module, "KSPRT_SetMissAmbient");
            setSpecularResolve = GetExport<SetSpecularResolveFn>(module, "KSPRT_SetSpecularResolve");
            setSplitIndirect = GetExport<SetSplitIndirectFn>(module, "KSPRT_SetSplitIndirect");
            setGICheckerboard = GetExport<SetGICheckerboardFn>(module, "KSPRT_SetGICheckerboard");
            setScreenTrace = GetExport<SetScreenTraceFn>(module, "KSPRT_SetScreenTrace");
            setUpscaleTextures = GetExport<SetUpscaleTexturesFn>(module, "KSPRT_SetUpscaleTextures");
            setUpscaleFrame = GetExport<SetUpscaleFrameFn>(module, "KSPRT_SetUpscaleFrame");
            getUpscaleGpuMs = GetExport<GetUpscaleGpuMsFn>(module, "KSPRT_GetUpscaleGpuMs");
            getUpscaleInfo = GetExport<GetUpscaleInfoFn>(module, "KSPRT_GetUpscaleInfo");
            getUpscaleError = GetExport<GetUpscaleErrorFn>(module, "KSPRT_GetUpscaleError");
            prepareUpscaler = GetExport<PrepareUpscalerFn>(module, "KSPRT_PrepareUpscaler");
            getUpscalerState = GetExport<GetUpscalerStateFn>(module, "KSPRT_GetUpscalerState");
            getUpscaleRenderSize = GetExport<GetUpscaleRenderSizeFn>(module, "KSPRT_GetUpscaleRenderSize");
            setRayReconstruction = GetExport<SetRayReconstructionFn>(module, "KSPRT_SetRayReconstruction");
            setUpscaleInputsView = GetExport<SetUpscaleInputsViewFn>(module, "KSPRT_SetUpscaleInputsView");
            setHighlightGlow = GetExport<SetHighlightGlowFn>(module, "KSPRT_SetHighlightGlow");
            setUpscaleLayers = GetExport<SetUpscaleLayersFn>(module, "KSPRT_SetUpscaleLayers");
            getRayReconstructionError = GetExport<GetRayReconstructionErrorFn>(module, "KSPRT_GetRayReconstructionError");
            getRayReconstructed = GetExport<GetRayReconstructedFn>(module, "KSPRT_GetRayReconstructed");
            setScreenMaterial = GetExport<SetScreenMaterialFn>(module, "KSPRT_SetScreenMaterial");
            setGIScale = GetExport<SetGIScaleFn>(module, "KSPRT_SetGIScale");
            setGILights = GetExport<SetGILightsFn>(module, "KSPRT_SetGILights");
            var getRenderEventFunc = GetExport<GetRenderEventFuncFn>(module, "KSPRT_GetRenderEventFunc");
            var getRenderEventAndDataFunc = GetExport<GetRenderEventFuncFn>(module, "KSPRT_GetRenderEventAndDataFunc");

            Loaded = initialize != null && getStatus != null && shutdown != null && popLog != null &&
                     setTime != null && getStats != null && setDebugLayer != null && setSkinnedRefit != null && setView != null && setShadowParams != null && setViewCamera != null && setGuideDebugMode != null && setSigma != null && setSigmaSettings != null &&
                     registerMesh != null && registerTexture != null && replaceMesh != null && registerMaterialSet != null && registerScatterGroup != null && setScatterMinSize != null && setCameraPosition != null && setClutterLimit != null && setClutterDistance != null && releaseMesh != null && setInstances != null && getTlasInput != null && setDebugView != null && setDebugParams != null && setGIView != null && setGIParams != null &&
                     registerSkinnedMesh != null && createSkinnedInstance != null && setSkinnedPose != null &&
                     getRenderEventFunc != null && getRenderEventAndDataFunc != null;

            if (Loaded)
            {
                RenderEventFunc = getRenderEventFunc();
                RenderEventAndDataFunc = getRenderEventAndDataFunc();
            }

            return Loaded;
        }

        static T GetExport<T>(IntPtr module, string name) where T : class
        {
            IntPtr function = GetProcAddress(module, name);
            if (function == IntPtr.Zero)
            {
                Debug.LogError($"[KSPRaytracing] Native plugin export {name} not found");
                return null;
            }

            return Marshal.GetDelegateForFunctionPointer(function, typeof(T)) as T;
        }

        // Creates the D3D12 device next to Unity's D3D11 device (taken from any texture's native pointer)
        public static bool Initialize(bool debugLayer)
        {
            if (Initialized) return true;
            if (!Load()) return false;

            setDebugLayer(debugLayer);

            Initialized = initialize(Texture2D.whiteTexture.GetNativeTexturePtr());
            if (Initialized) DeviceGeneration++;
            Debug.Log($"[KSPRaytracing] Native D3D12: {GetStatus()}");
            return Initialized;
        }

        public static string GetStatus()
        {
            if (!Loaded) return "not loaded";

            int length = getStatus(null, 0);
            var buffer = new StringBuilder(length + 1);
            getStatus(buffer, buffer.Capacity);
            return buffer.ToString();
        }

        // Copies the native plugin's messages (including NVRHI's) into KSP.log, call once per frame
        public static void DrainLog()
        {
            if (!Loaded) return;

            var buffer = new StringBuilder(256);
            for (int i = 0; i < 100; i++)
            {
                int length = popLog(null, 0);
                if (length < 0) break;

                buffer.Capacity = Math.Max(buffer.Capacity, length + 1);
                buffer.Length = 0;
                popLog(buffer, buffer.Capacity);
                Debug.Log($"[KSPRaytracing] Native: {buffer}");
            }
        }

        // Shadow views: one per camera, -1 when all are taken
        public static int AllocateView()
        {
            for (int i = 0; i < MaxViews; i++)
            {
                if (!shadowViewsUsed[i])
                {
                    shadowViewsUsed[i] = true;
                    return i;
                }
            }
            return -1;
        }

        public static void FreeView(int view)
        {
            if (view < 0 || view >= MaxViews) return;
            SetView(view, null, null, null);
            SetDebugView(view, null, null);
            SetGIView(view, null, null);
            SetReflectionView(view, null, null);
            SetGlassView(view, null, null, null, null);
            shadowViewsUsed[view] = false;
        }

        // Ray origins (ARGBFloat) and mask (R8) of a view, picked up at its next shadow event. Call again when they're
        // recreated.
        public static void SetView(int view, RenderTexture input, RenderTexture mask, RenderTexture guide)
        {
            if (!Initialized) return;
            setView(view, input != null ? input.GetNativeTexturePtr() : IntPtr.Zero, mask != null ? mask.GetNativeTexturePtr() : IntPtr.Zero,
                          guide != null ? guide.GetNativeTexturePtr() : IntPtr.Zero);
        }

        // World debug view of a shadow view: output texture (ARGBFloat, for KSPRaytracing/WorldDebug), call again when
        // it's recreated. environment: the GI's or the reflections', for the Lit mode (null: flat ambient)
        public static void SetDebugView(int view, RenderTexture output, RenderTexture environment)
        {
            if (Initialized) setDebugView(view, output != null ? output.GetNativeTexturePtr() : IntPtr.Zero,
                                          environment != null ? environment.GetNativeTexturePtr() : IntPtr.Zero);
        }

        // GI debug view of a shadow view: output (ARGBHalf, the size of the view's input) and environment (lat-long
        // ARGBHalf), picked up at its next shadow event. Call again when they're recreated.
        public static void SetGIView(int view, RenderTexture output, RenderTexture environment)
        {
            if (Initialized) setGIView(view, output != null ? output.GetNativeTexturePtr() : IntPtr.Zero,
                                       environment != null ? environment.GetNativeTexturePtr() : IntPtr.Zero);
        }

        // Per frame: traced at the view's shadow events while enabled. sun: the light's color * intensity.
        public static void SetGIParams(int view, bool enabled, int mode, Color sun, float maxDistance, float shadowMaxDistance)
        {
            if (Initialized) setGIParams(view, enabled ? 1 : 0, mode, sun.r, sun.g, sun.b, maxDistance, shadowMaxDistance);
        }

        // RT reflections of a shadow view, as its GI view (same sizes and formats): rgb = the radiance averaged over the
        // pixel's GGX lobe, w = 1, 0 on sky
        public static void SetReflectionView(int view, RenderTexture output, RenderTexture environment)
        {
            if (Initialized && setReflectionView != null)
                setReflectionView(view, output != null ? output.GetNativeTexturePtr() : IntPtr.Zero,
                                  environment != null ? environment.GetNativeTexturePtr() : IntPtr.Zero);
        }

        public static void SetReflectionParams(int view, bool enabled, int mode, Color sun, float maxDistance, float shadowMaxDistance)
        {
            if (Initialized && setReflectionParams != null) setReflectionParams(view, enabled ? 1 : 0, mode, sun.r, sun.g, sun.b, maxDistance, shadowMaxDistance);
        }

        static IntPtr NativeTexture(RenderTexture texture) => texture != null ? texture.GetNativeTexturePtr() : IntPtr.Zero;

        // Glass mirror reflections of a view (KSPRT_SetGlassView): output (ARGBHalf), the reflections' sharp environment,
        // the glass G-buffer (positions ARGBFloat, normals ARGBHalf), all but the environment the same size
        public static void SetGlassView(int view, RenderTexture output, RenderTexture environment, RenderTexture positions, RenderTexture normals)
        {
            if (Initialized && setGlassView != null)
                setGlassView(view, NativeTexture(output), NativeTexture(environment), NativeTexture(positions), NativeTexture(normals));
        }

        // The sun's shadows traced from the water of a glass view: their mask (R8, random write, the glass G-buffer's size),
        // null: none
        public static void SetWaterView(int view, RenderTexture mask)
        {
            if (Initialized && setWaterView != null) setWaterView(view, NativeTexture(mask));
        }

        public static void SetWaterParams(int view, int samples)
        {
            if (Initialized && setWaterParams != null) setWaterParams(view, samples);
        }

        public static void SetGlassParams(int view, bool enabled, Color sun, float maxDistance, float shadowMaxDistance)
        {
            if (Initialized && setGlassParams != null) setGlassParams(view, enabled ? 1 : 0, sun.r, sun.g, sun.b, maxDistance, shadowMaxDistance);
        }

        // ReLAX's antilag for the RTGI and the reflections (off: NRD's recommendation to start with)
        public static void SetRelaxAntilag(bool gi, bool reflections)
        {
            if (Initialized && setRelaxAntilag != null) setRelaxAntilag(gi ? 1 : 0, reflections ? 1 : 0);
        }

        // NRD's validation overlay over a GI output: 0 off, 1 the RTGI's ReLAX, 2 the reflections'
        public static void SetNrdValidation(int mode)
        {
            if (Initialized && setNrdValidation != null) setNrdValidation(mode);
        }

        // RT reflections' denoiser, every view: RaytracingCamera.ReflectionsDenoiserMode (off, ReLAX, ReLAX SH, ReBLUR, ReBLUR SH)
        public static void SetReflectionDenoiser(int mode, int maxAccumulatedFrames, float prepassBlurRadius)
        {
            if (Initialized && setReflectionDenoiser != null) setReflectionDenoiser(mode, maxAccumulatedFrames, prepassBlurRadius);
        }

        // GI denoiser, every view: RaytracingCamera.GIDenoiserMode (off, ReLAX, ReLAX SH, ReBLUR, ReBLUR SH)
        public static void SetGIDenoiser(int mode, int maxAccumulatedFrames, float prepassBlurRadius)
        {
            if (Initialized) setGIDenoiser(mode, maxAccumulatedFrames, prepassBlurRadius);
        }

        // Specular highlights (sun and lights) at the GI hits
        // A grey added to the RTGI's and reflections' misses (gamma space, 0: off)
        public static void SetMissAmbient(float ambient)
        {
            if (Initialized && setMissAmbient != null) setMissAmbient(ambient);
        }

        // The reflections' SH resolve (GIResolve.hlsl): 0 NRD's, 1 the SG warp, 2 the anisotropic SG warp
        public static void SetSpecularResolve(int mode, float strength)
        {
            if (Initialized && setSpecularResolve != null) setSpecularResolve(mode, strength);
        }

        // EON diffuse at the rays' hits (else Lambert)
        public static void SetEonDiffuse(bool enabled)
        {
            if (Initialized && setEonDiffuse != null) setEonDiffuse(enabled ? 1 : 0);
        }

        public static void SetGISpecular(bool enabled)
        {
            if (Initialized && setGISpecular != null) setGISpecular(enabled ? 1 : 0);
        }

        // RTGI and RT reflections as two dispatches (trace, then shade the hits) or the single pass, each its own
        public static void SetSplitIndirect(bool gi, bool reflections)
        {
            if (Initialized && setSplitIndirect != null) setSplitIndirect((gi ? 1 : 0) | (reflections ? 2 : 0));
        }

        // Checkerboard rays (denoised only): half the pixels traced each frame, NRD reconstructs the others
        public static void SetGICheckerboard(bool gi, bool reflections)
        {
            if (Initialized && setGICheckerboard != null) setGICheckerboard((gi ? 1 : 0) | (reflections ? 2 : 0));
        }

        // Screen space trace before the ray tracing (the split trace pass) of the RTGI or the reflections
        public static void SetScreenTrace(bool reflections, RaytracingCamera.IndirectRays rays)
        {
            if (Initialized && setScreenTrace != null)
                setScreenTrace(reflections ? 1 : 0, rays.ScreenTrace ? 1 : 0, rays.ScreenTraceSteps, rays.ScreenTraceMaxDistance,
                               rays.ScreenTraceThickness, rays.ScreenTraceEmission ? 1 : 0);
        }

        // Upscaling: Unity's color, depth, motion vectors (render resolution) and output (display resolution), in
        // Upscaler.h's order (Slot)
        public static void SetUpscaleTextures(IntPtr[] textures)
        {
            if (Initialized && setUpscaleTextures != null) setUpscaleTextures(textures, textures.Length);
        }

        public static void ReleaseUpscaleTextures()
        {
            if (Initialized && setUpscaleTextures != null) setUpscaleTextures(new IntPtr[0], 0);
        }

        public static bool UpscaleAvailable => Initialized && setUpscaleTextures != null && setUpscaleFrame != null &&
                                               prepareUpscaler != null && getUpscalerState != null;

        // Loads an upscaler in the background, until UpscalerStateOf is Ready or Failed (asked for each frame until then)
        public enum UpscalerState { None, Loading, Ready, Failed }
        public static UpscalerState UpscalerStateOf(UpscalerType type) =>
            UpscaleAvailable ? (UpscalerState)getUpscalerState((int)type) : UpscalerState.None;
        public static void PrepareUpscaler(UpscalerType type)
        {
            if (!UpscaleAvailable) return;
            prepareUpscaler((int)type);
            GL.IssuePluginEvent(RenderEventFunc, RenderEventPrepareUpscaler);
        }

        // The render size an upscaler, once ready, wants for a scaling and a display size; false: it has none of its own
        public static bool UpscaleRenderSize(UpscalerType type, UpscalerScaling scaling, int displayWidth, int displayHeight, out Vector2Int size)
        {
            size = Vector2Int.zero;
            if (!Initialized || getUpscaleRenderSize == null ||
                getUpscaleRenderSize((int)type, (int)scaling, displayWidth, displayHeight, out int width, out int height) == 0) return false;
            size = new Vector2Int(width, height);
            return true;
        }

        public static void SetUpscaleFrame(UpscalerType type, UpscalerScaling scaling, int model, float jitterX, float jitterY, float motionScaleX, float motionScaleY, float cameraNear,
                                       float cameraFar, float fovY, float frameTimeMs, float sharpness, bool reset, bool debugView)
        {
            if (Initialized && setUpscaleFrame != null)
                setUpscaleFrame((int)type, (int)scaling, model, jitterX, jitterY, motionScaleX, motionScaleY, cameraNear, cameraFar, fovY, frameTimeMs, sharpness, reset ? 1 : 0, debugView ? 1 : 0);
        }

        // The last upscale's GPU time (ms)
        public static float UpscaleGpuMs => Initialized && getUpscaleGpuMs != null ? getUpscaleGpuMs() : 0f;

        // Why an upscaler can't run here, empty when it can or wasn't tried yet
        public static string UpscaleError(UpscalerType type)
        {
            if (!Initialized || getUpscaleError == null) return "";
            if (getUpscaleError((int)type, null, 0) == 0) return "";
            var buffer = new System.Text.StringBuilder(1024);
            getUpscaleError((int)type, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        // Ray reconstruction (DLSS RR) in the upscaler's place, from the ray traced views of the main and IVA cameras (-1:
        // none; without the main one the frame is upscaled): their denoisers off and one ray per pixel meanwhile. model:
        // the upscaler's number for it, 0 its choice
        public static void SetRayReconstruction(bool enabled, int model, int mainView, int ivaView)
        {
            if (Initialized && setRayReconstruction != null) setRayReconstruction(enabled ? 1 : 0, model, mainView, ivaView);
        }

        // KSP's glow on the highlighted parts, over Ray Reconstruction's output (PartGlow): its falloff, 0: none this frame
        public static void SetHighlightGlow(float falloff)
        {
            if (Initialized && setHighlightGlow != null) setHighlightGlow(falloff);
        }

        // This frame's textures of the transparent objects, for Ray Reconstruction (TransparentLayers)
        public static void SetUpscaleLayers(bool layers, bool distortion, bool raw, bool waterReflections)
        {
            if (Initialized && setUpscaleLayers != null) setUpscaleLayers((layers ? 1 : 0) | (waterReflections ? 2 : 0), distortion ? 1 : 0, raw ? 1 : 0);
        }

        // The upscale's inputs on the screen in place of its output (Upscaling.InputView)
        public static void SetUpscaleInputsView(int view)
        {
            if (Initialized && setUpscaleInputsView != null) setUpscaleInputsView(view);
        }

        // Why an upscaler, once loaded, can't ray reconstruct, empty when it can
        public static string RayReconstructionError(UpscalerType type)
        {
            if (!Initialized || setRayReconstruction == null || getRayReconstructionError == null) return "plugin without it";
            if (getRayReconstructionError((int)type, null, 0) == 0) return "";
            var buffer = new System.Text.StringBuilder(1024);
            getRayReconstructionError((int)type, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        // Whether the last upscale was one
        public static bool RayReconstructed => Initialized && getRayReconstructed != null && getRayReconstructed() != 0;

        // The active upscaler ("FSR 4.1.2"...), the versions offered, the upscales dispatched and the last result
        public static string[] UpscaleInfo()
        {
            if (!Initialized || getUpscaleInfo == null) return new[] { "plugin without upscaling", "", "0", "-1" };
            var buffer = new System.Text.StringBuilder(1024);
            getUpscaleInfo(buffer, buffer.Capacity);
            string[] parts = buffer.ToString().Split('|');
            return parts.Length == 4 ? parts : new[] { buffer.ToString(), "", "0", "-1" };
        }

        // A shadow view's G-buffer albedo and specular copies for the screen trace's hits (null: none, a forward camera)
        public static void SetScreenMaterial(int view, RenderTexture albedo, RenderTexture specular)
        {
            if (!Initialized || setScreenMaterial == null) return;
            setScreenMaterial(view, albedo != null ? albedo.GetNativeTexturePtr() : IntPtr.Zero, specular != null ? specular.GetNativeTexturePtr() : IntPtr.Zero);
        }

        // RTGI and RT reflections resolutions: render pixels per traced pixel, per axis (1 full resolution)
        public static void SetGIScale(int gi, int reflections)
        {
            if (Initialized && setGIScale != null) setGIScale(gi, reflections);
        }

        // Point and spot lights for the GI hits, 12 floats each (see GILights)
        public static void SetGILights(float[] lights, int count)
        {
            if (Initialized) setGILights(lights, count);
        }

        // Per frame: traced at the view's shadow events while enabled
        public static void SetDebugParams(int view, bool enabled, int mode, Vector4 projection, Vector4 cameraPos, Matrix4x4 cameraToWorld,
                                          Vector3 lightDir, Color sun, float maxDistance, float shadowMaxDistance)
        {
            if (!Initialized) return;

            for (int i = 0; i < 4; i++)
            {
                debugProjection[i] = projection[i];
                debugCameraPos[i] = cameraPos[i];
            }
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 3; column++)
                    debugCameraToWorld[row * 3 + column] = cameraToWorld[row, column];

            setDebugParams(view, enabled ? 1 : 0, mode, debugProjection, debugCameraPos, debugCameraToWorld,
                           lightDir.x, lightDir.y, lightDir.z, sun.r, sun.g, sun.b, maxDistance, shadowMaxDistance);
        }

        // Camera of a shadow view for the denoiser guides, every frame
        static readonly float[] cameraProjection = new float[4], cameraPosition = new float[4], cameraRotation = new float[9], cameraViewProj = new float[16];
        public static void SetViewCamera(int view, Camera camera) => SetViewCamera(view, camera, Matrix4x4.identity);

        // The data of this frame's RenderEventView: the view, with a snapshot of the parameters and camera set so far
        // (read on the render thread, possibly after the main thread set the next frame's)
        public static System.IntPtr CommitViewFrame(int view)
        {
            int slot = Initialized && commitViewFrame != null ? commitViewFrame(view) : -1;
            return (System.IntPtr)(view + (slot >= 0 ? (slot + 1) << 8 : 0));
        }

        // Scatterer's ocean hit by the view's rays (Ocean.hlsli): the body's center in the ray traced world, the sea level
        // radius (0: none), the water's albedo (gamma space)
        // The instances the view's rays see (RaytracingScene.Mask*), 0xFF everything
        public static void SetViewRayMask(int view, uint mask)
        {
            if (!Initialized || setViewRayMask == null) return;
            setViewRayMask(view, (int)(mask & 0xFF));
        }

        public static void SetViewOcean(int view, Vector3 center, float radius, Color albedo)
        {
            if (!Initialized || setViewOcean == null) return;
            setViewOcean(view, center.x, center.y, center.z, radius, albedo.r, albedo.g, albedo.b);
        }

        // spaceToWorld: from the camera's space to the world (IVA: KSP's internal space), identity otherwise
        public static void SetViewCamera(int view, Camera camera, Matrix4x4 spaceToWorld)
        {
            if (!Initialized) return;

            Matrix4x4 p = camera.projectionMatrix;
            cameraProjection[0] = p.m00; cameraProjection[1] = p.m11; cameraProjection[2] = p.m02; cameraProjection[3] = p.m12;
            Vector3 position = spaceToWorld.MultiplyPoint3x4(camera.transform.position);
            cameraPosition[0] = position.x; cameraPosition[1] = position.y; cameraPosition[2] = position.z; cameraPosition[3] = camera.nearClipPlane;
            Matrix4x4 c = spaceToWorld * camera.cameraToWorldMatrix;
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 3; column++)
                    cameraRotation[row * 3 + column] = c[row, column];
            Matrix4x4 vp = p * camera.worldToCameraMatrix * spaceToWorld.inverse;
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++)
                    cameraViewProj[row * 4 + column] = vp[row, column];

            setViewCamera(view, cameraProjection, cameraPosition, cameraRotation, cameraViewProj);
        }

        // Shadow rays in SIGMA mode: one ray per pixel, closest occluder, penumbra for the denoiser
        static bool sigma = true;
        public static bool Sigma
        {
            get => sigma;
            set
            {
                sigma = value;
                if (Loaded) setSigma(value);
            }
        }

        // SIGMA tuning (NRD's defaults), sent with SendSigmaSettings
        public static float SigmaPlaneDistanceSensitivity = 0.02f;
        public static int SigmaMaxStabilizedFrames = 7;
        public static float SigmaDisocclusionThreshold = 0.01f;
        public static float SigmaSplitScreen = 0f;

        public static void SendSigmaSettings()
        {
            if (Loaded) setSigmaSettings(SigmaPlaneDistanceSensitivity, SigmaMaxStabilizedFrames, SigmaDisocclusionThreshold, SigmaSplitScreen);
        }

        // Denoiser guide debug view replacing the shadow mask: 0 off, 1 motion, 2 normals, 3 depth, 4 primary ray hit,
        // 5 penumbra (SIGMA mode)
        static int guideDebugMode;
        public static int GuideDebugMode
        {
            get => guideDebugMode;
            set
            {
                guideDebugMode = value;
                if (Loaded) setGuideDebugMode(value);
            }
        }

        // sunRadius: the sun's apparent angular radius (radians, 0 = hard shadows), samples: rays per pixel over its disc
        public static void SetShadowParams(int view, Vector3 lightDir, float maxDistance, float sunRadius, int samples)
        {
            if (Initialized) setShadowParams(view, lightDir.x, lightDir.y, lightDir.z, maxDistance, sunRadius, samples);
        }

        // Scene (see NativeScene): Unity's GPU buffers of a mesh and its layout, read back by the plugin into a BLAS
        // vertexData: UVs, normals and colors stored per triangle (alpha testing, RTGI). attributeBuffers: the UV0, normal
        // and color streams' buffers (IntPtr.Zero without), attributeLayouts: stride, offset and format of each
        // (NativeScene.Format*)
        public static void RegisterMesh(int id, IntPtr vertexBuffer, IntPtr indexBuffer, int vertexCount, int stride, int positionOffset,
                                        int positionFormat, bool index32, int[] submeshes, bool vertexData,
                                        IntPtr[] attributeBuffers, int[] attributeLayouts, Bounds bounds)
        {
            // bounds: Mesh.bounds, the plugin reads the buffers again until their positions match (Unity uploads modified
            // meshes lazily, a readback before that gets the previous content)
            if (Initialized)
                registerMesh(id, vertexBuffer, indexBuffer, vertexCount, stride, positionOffset, positionFormat, index32 ? 1 : 0, submeshes.Length / 3, submeshes,
                             vertexData ? 1 : 0, attributeBuffers, attributeLayouts,
                             new[] { bounds.center.x, bounds.center.y, bounds.center.z, bounds.extents.x, bounds.extents.y, bounds.extents.z });
        }

        // A mesh registered again: its instances keep using the replaced mesh until the new one is built, the plugin then
        // releases the replaced one
        public static void ReplaceMesh(int replacement, int replaced)
        {
            if (Initialized) replaceMesh(replacement, replaced);
        }

        // Alpha testing: a texture of alpha cut materials (read back once), and the materials of a renderer
        // Parallax scatter group: its per quad instance buffer (PositionData), read back once, see NativeScene.Parallax
        // cullDistance: instances farther from the camera are left out (ground clutter), 0 = none
        // vertices / triangles: Parallax's source mesh buffers (float3, int) for scatters aligned to the terrain, null otherwise
        // worldRotation: older Parallax only, the quad's rotation (3x3 row major), its orientation is built in world space
        public static void RegisterScatterGroup(int id, IntPtr buffer, int count, int stride, int meshId, int materialSet, float scale,
                                                Vector3 localNormal, ComputeBuffer vertices, ComputeBuffer triangles, float cullDistance,
                                                float[] worldRotation)
        {
            if (Initialized)
                registerScatterGroup(id, buffer, count, stride, meshId, materialSet, scale, localNormal.x, localNormal.y, localNormal.z,
                                     vertices != null ? vertices.GetNativeBufferPtr() : IntPtr.Zero, vertices?.count ?? 0,
                                     triangles != null ? triangles.GetNativeBufferPtr() : IntPtr.Zero, triangles?.count ?? 0, cullDistance, worldRotation);
        }

        // The camera position for culling scatter instances, every frame
        public static void SetCameraPosition(Vector3 position)
        {
            if (Initialized) setCameraPosition(position.x, position.y, position.z);
        }

        public static void SetClutterLimit(int count)
        {
            if (Loaded) setClutterLimit(count);
        }

        // Ground clutter instances farther from the camera are left out
        public static void SetClutterDistance(float distance)
        {
            if (Loaded) setClutterDistance(distance);
        }

        public static void SetScatterMinSize(float size)
        {
            if (Loaded) setScatterMinSize(size);
        }

        public static void RegisterTexture(int id, IntPtr texture)
        {
            if (Initialized) registerTexture(id, texture);
        }

        public static void RegisterMaterialSet(int id, NativeScene.MaterialEntry[] entries)
        {
            if (Initialized) registerMaterialSet(id, entries, entries.Length);
        }

        public static void ReleaseMesh(int id)
        {
            if (Initialized) releaseMesh(id);
        }

        // indices: every submesh's back to back (submeshIndexCounts each). Vertex data per vertex, each null when the mesh
        // has none: normals (xyz), UV0 and UV1 (xy), colors (rgba)
        public static void RegisterSkinnedMesh(int id, float[] positions, int[] boneIndices, float[] boneWeights, int vertexCount, int[] indices,
                                               int[] submeshIndexCounts, float[] normals, float[] uv0, float[] uv1, float[] colors)
        {
            if (Initialized)
                registerSkinnedMesh(id, positions, boneIndices, boneWeights, vertexCount, indices, indices.Length,
                                    submeshIndexCounts, submeshIndexCounts?.Length ?? 0, normals, uv0, uv1, colors);
        }

        public static void CreateSkinnedInstance(int id, int meshId, int boneCount)
        {
            if (Initialized) createSkinnedInstance(id, meshId, boneCount);
        }

        public static void SetSkinnedPose(int id, float[] matrices, int boneCount)
        {
            if (Initialized) setSkinnedPose(id, matrices, boneCount);
        }

        // Number of SetInstances calls, the plugin's instance list generation
        public static long InstancesGeneration { get; private set; }

        public static void SetInstances(NativeScene.Instance[] instances, int count)
        {
            if (!Initialized) return;
            setInstances(instances, count);
            InstancesGeneration++;

        }

        // Pick tool: index in the instance list of a TLAS instance, and that list's generation
        public static int GetTlasInput(int tlasIndex, out long generation)
        {
            generation = -1;
            return Initialized ? getTlasInput(tlasIndex, out generation) : -1;
        }

        // Last complete frame: GPU time per stage, scene sizes, memory
        public static bool GetStats(out Stats stats)
        {
            stats = default(Stats);
            return Initialized && getStats(out stats, Marshal.SizeOf(typeof(Stats)));
        }

        // Skinned BLASes refit every frame, or fully rebuilt (diagnostics)
        static bool skinnedRefit = true;
        public static bool SkinnedRefit
        {
            get => skinnedRefit;
            set
            {
                skinnedRefit = value;
                if (Loaded) setSkinnedRefit(value);
            }
        }

        public static void SetTime(float time)
        {
            if (Initialized) setTime(time);
        }

        public static void Shutdown()
        {
            if (!Loaded) return;
            shutdown();
            Initialized = false;
        }

        // Releases everything, the D3D12 device included, on Unity's render thread after the work already queued there
        // (a main thread shutdown could pull the device from under a frame being rendered). Initialize again only once
        // ShuttingDown is false.
        public static void ShutdownOnRenderThread()
        {
            if (!Initialized) return;
            GL.IssuePluginEvent(RenderEventFunc, RenderEventShutdown);
            Initialized = false;
            shutdownFrame = Time.frameCount;
        }
    }
}
