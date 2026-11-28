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

        static InitializeFn initialize;
        static GetStatusFn getStatus;
        static ShutdownFn shutdown;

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

            Loaded = initialize != null && getStatus != null && shutdown != null;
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
        public static bool Initialize()
        {
            if (Initialized) return true;
            if (!Load()) return false;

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

        public static void Shutdown()
        {
            if (!Loaded) return;
            shutdown();
            Initialized = false;
        }
    }
}
