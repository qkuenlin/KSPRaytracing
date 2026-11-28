using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace KSPRaytracing
{
    // Loads the shader bundle built by the Unity project (shaders/KSPRaytracingShaders) from
    // GameData/KSPRaytracing/Shaders/raytracingshaders
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class ShaderLoader : MonoBehaviour
    {
        const string BundleName = "raytracingshaders";

        public static Dictionary<string, Shader> Shaders { get; } = new Dictionary<string, Shader>();
        public static Dictionary<string, RayTracingShader> RayTracingShaders { get; } = new Dictionary<string, RayTracingShader>();

        void Start()
        {
            DontDestroyOnLoad(this);
            Load();
        }

        public static void Load()
        {
            string path = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "..", "Shaders", BundleName);

            if (!File.Exists(path))
            {
                Debug.LogError($"[KSPRaytracing] Shader bundle not found at {path}");
                return;
            }

            AssetBundle bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
            {
                Debug.LogError($"[KSPRaytracing] Failed to load shader bundle {path}");
                return;
            }

            Shaders.Clear();
            foreach (Shader shader in bundle.LoadAllAssets<Shader>())
                Shaders[shader.name] = shader;

            RayTracingShaders.Clear();
            foreach (RayTracingShader shader in bundle.LoadAllAssets<RayTracingShader>())
                RayTracingShaders[shader.name] = shader;

            // Keep the loaded assets, allow loading the bundle again (shader reload button)
            bundle.Unload(false);

            Debug.Log($"[KSPRaytracing] Loaded {Shaders.Count} shaders and {RayTracingShaders.Count} ray tracing shaders");
        }

        public static Shader Find(string name)
        {
            return Shaders.TryGetValue(name, out Shader shader) ? shader : null;
        }
    }
}
