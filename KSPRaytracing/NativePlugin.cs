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
        delegate void SetTestPatternTargetFn(IntPtr d3d11Texture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetTimeFn(float time);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr GetRenderEventFuncFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetDebugLayerFn([MarshalAs(UnmanagedType.I1)] bool enabled);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetShadowViewFn(int view, IntPtr inputTexture, IntPtr maskTexture);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SetShadowParamsFn(int view, float lightX, float lightY, float lightZ, float maxDistance);

        static InitializeFn initialize;
        static GetStatusFn getStatus;
        static ShutdownFn shutdown;
        static PopLogFn popLog;
        static SetTestPatternTargetFn setTestPatternTarget;
        static SetTimeFn setTime;
        static SetDebugLayerFn setDebugLayer;
        static SetShadowViewFn setShadowView;
        static SetShadowParamsFn setShadowParams;

        // For CommandBuffer.IssuePluginEvent / IssuePluginEventAndData (run on Unity's render thread)
        public static IntPtr RenderEventFunc { get; private set; }
        public static IntPtr RenderEventAndDataFunc { get; private set; }

        // Keep in sync with RenderEvent in Plugin.cpp
        public const int RenderEventTestPattern = 1;
        public const int RenderEventShadows = 2; // with data: shadow view index

        // Keep in sync with MaxShadowViews in Plugin.cpp
        const int MaxShadowViews = 8;
        static readonly bool[] shadowViewsUsed = new bool[MaxShadowViews];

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
            setTestPatternTarget = GetExport<SetTestPatternTargetFn>(module, "KSPRT_SetTestPatternTarget");
            setTime = GetExport<SetTimeFn>(module, "KSPRT_SetTime");
            setDebugLayer = GetExport<SetDebugLayerFn>(module, "KSPRT_SetDebugLayer");
            setShadowView = GetExport<SetShadowViewFn>(module, "KSPRT_SetShadowView");
            setShadowParams = GetExport<SetShadowParamsFn>(module, "KSPRT_SetShadowParams");
            var getRenderEventFunc = GetExport<GetRenderEventFuncFn>(module, "KSPRT_GetRenderEventFunc");
            var getRenderEventAndDataFunc = GetExport<GetRenderEventFuncFn>(module, "KSPRT_GetRenderEventAndDataFunc");

            Loaded = initialize != null && getStatus != null && shutdown != null && popLog != null &&
                     setTestPatternTarget != null && setTime != null && setDebugLayer != null && setShadowView != null && setShadowParams != null &&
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

        public static void SetTestPatternTarget(RenderTexture texture)
        {
            if (!Initialized) return;
            setTestPatternTarget(texture != null ? texture.GetNativeTexturePtr() : IntPtr.Zero);
        }

        // Shadow views: one per camera, -1 when all are taken
        public static int AllocateShadowView()
        {
            for (int i = 0; i < MaxShadowViews; i++)
            {
                if (!shadowViewsUsed[i])
                {
                    shadowViewsUsed[i] = true;
                    return i;
                }
            }
            return -1;
        }

        public static void FreeShadowView(int view)
        {
            if (view < 0 || view >= MaxShadowViews) return;
            SetShadowView(view, null, null);
            shadowViewsUsed[view] = false;
        }

        // Ray origins (ARGBFloat) and mask (R8) of a view, picked up at its next shadow event. Call again when they're
        // recreated.
        public static void SetShadowView(int view, RenderTexture input, RenderTexture mask)
        {
            if (!Initialized) return;
            setShadowView(view, input != null ? input.GetNativeTexturePtr() : IntPtr.Zero, mask != null ? mask.GetNativeTexturePtr() : IntPtr.Zero);
        }

        public static void SetShadowParams(int view, Vector3 lightDir, float maxDistance)
        {
            if (Initialized) setShadowParams(view, lightDir.x, lightDir.y, lightDir.z, maxDistance);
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
    }
}
