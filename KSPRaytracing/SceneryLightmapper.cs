using System.Collections.Generic;
using UnityEngine;

namespace KSPRaytracing
{
    // The VAB's and the SPH's scenery (layer 15: the building, its interior, the KSC outside) is drawn by KSP's own forward
    // camera (sceneryCam, under Main Camera, the deferred one, which draws the vessel, the props and the kerbals over it
    // without clearing): no G-buffer, so the ray traced GI and reflections (applied in Main Camera's deferred reflections
    // pass) couldn't reach it, and the RT passes read a cleared normal there. While the GI is applied in the editors:
    // - Main Camera draws layer 15 too (its far plane at least sceneryCam's), sceneryCam draws nothing (it still clears
    //   to the sky, under Main Camera);
    // - the interiors' KSP/Scenery/Emissive/Lightmapper (and _Specular) materials, forward only, and Deferred's KSP/Scenery/*
    //   on the lightmapped renderers (the props: Deferred's bundle has no lightmap variants) get
    //   KSPRaytracing/SceneryLightmapper (deferred, the same properties, the baked lightmap scaled by the GI's setting).
    // All back otherwise (the materials are the scene's: they go with it).
    public static class SceneryLightmapper
    {
        public const string OurShader = "KSPRaytracing/SceneryLightmapper";
        static readonly string[] SwappedShaders = { "KSP/Scenery/Emissive/Lightmapper", "KSP/Scenery/Emissive/Lightmapper_Specular" };
        // Deferred's scenery replacements, given ours on the lightmapped renderers only (its bundle has no lightmap variants)
        static readonly string[] LightmappedSwappedShaders = { "KSP/Scenery/Specular", "KSP/Scenery/Diffuse", "KSP/Scenery/Bumped", "KSP/Scenery/Bumped Specular" };
        const int CollectFrames = 120; // renderers spawn (scene loads): collected again this often

        static readonly Dictionary<Material, KeyValuePair<Shader, int>> swapped = new Dictionary<Material, KeyValuePair<Shader, int>>();
        static readonly List<Material> gone = new List<Material>();
        static int collectFrame = -CollectFrames;
        static bool loggedProperties;
        const int SceneryLayer = 15;
        static Camera sceneryCamera, mainCamera;
        static int sceneryMask, mainMask;
        static float mainFar;

        // Main Camera draws the scenery instead of sceneryCam, every frame (KSP may set the masks again)
        static void MergeCameras()
        {
            if (sceneryCamera == null || mainCamera == null)
            {
                RestoreCameras();
                foreach (Camera camera in Camera.allCameras)
                {
                    if (camera.name == "sceneryCam") sceneryCamera = camera;
                    else if (camera.name == "Main Camera") mainCamera = camera;
                }
                if (sceneryCamera == null || mainCamera == null || (sceneryCamera.cullingMask & (1 << SceneryLayer)) == 0)
                {
                    sceneryCamera = mainCamera = null;
                    return;
                }
                sceneryMask = sceneryCamera.cullingMask;
                mainMask = mainCamera.cullingMask;
                mainFar = mainCamera.farClipPlane;
                Debug.Log($"[KSPRaytracing] Scenery lightmapper: layer {SceneryLayer} drawn by {mainCamera.name} (mask 0x{mainMask:X8}, near {mainCamera.nearClipPlane}, far {mainFar}, {mainCamera.actualRenderingPath}) instead of {sceneryCamera.name} (mask 0x{sceneryMask:X8}, near {sceneryCamera.nearClipPlane}, far {sceneryCamera.farClipPlane})");
            }
            mainCamera.cullingMask |= sceneryMask;
            sceneryCamera.cullingMask = 0;
            if (mainCamera.farClipPlane < sceneryCamera.farClipPlane) mainCamera.farClipPlane = sceneryCamera.farClipPlane;
        }

        static void RestoreCameras()
        {
            if (sceneryCamera != null) sceneryCamera.cullingMask = sceneryMask;
            if (mainCamera != null)
            {
                mainCamera.cullingMask = mainMask;
                mainCamera.farClipPlane = mainFar;
            }
            if (sceneryCamera != null || mainCamera != null) Debug.Log("[KSPRaytracing] Scenery lightmapper: scenery back to its own camera");
            sceneryCamera = mainCamera = null;
        }

        public static int Count => swapped.Count;

        public static bool IsOurs(Material material) => material != null && material.shader != null && material.shader.name == OurShader;

        // Once per frame. want: the GI is applied to the render (the editors only)
        public static void Update(bool want)
        {
            Shader ours = want && HighLogic.LoadedSceneIsEditor ? ShaderLoader.Find(OurShader) : null;
            if (ours == null)
            {
                Restore();
                return;
            }

            MergeCameras();

            if (Time.frameCount - collectFrame >= CollectFrames)
            {
                collectFrame = Time.frameCount;
                foreach (Renderer renderer in Object.FindObjectsOfType<Renderer>())
                {
                    bool lightmapped = renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 0xFFFE;
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (material == null || material.shader == null) continue;
                        string name = material.shader.name;
                        if (name == OurShader)
                        {
                            if (material.shader != ours) material.shader = ours; // reloaded shaders
                            continue;
                        }
                        bool swap = System.Array.IndexOf(SwappedShaders, name) >= 0 ||
                                    lightmapped && System.Array.IndexOf(LightmappedSwappedShaders, name) >= 0;
                        if (!swap || swapped.ContainsKey(material)) continue;

                        LogProperties(material.shader);
                        Debug.Log($"[KSPRaytracing] Scenery lightmapper: {material.name} ({name}): {Describe(material, "_Color")}, {Describe(material, "_EmissiveColor")}, {Describe(material, "_Emission")}, {Describe(material, "_Illum")}, {Describe(material, "_Emissive")}, {Describe(material, "_MainTex")}, keywords [{string.Join(" ", material.shaderKeywords)}]");
                        swapped[material] = new KeyValuePair<Shader, int>(material.shader, material.renderQueue);
                        int queue = material.renderQueue;
                        material.shader = ours;
                        // From the geometry queues only (Unity draws queues >= 2500 forward, even on a deferred camera:
                        // no G-buffer, no GI applied)
                        material.renderQueue = queue < 2450 ? queue : (int)UnityEngine.Rendering.RenderQueue.Geometry;
                        Debug.Log($"[KSPRaytracing] Scenery lightmapper: {material.name} ({renderer.name}) queue {queue} -> {material.renderQueue}, deferred pass {material.FindPass("DEFERRED")}, {material.passCount} passes");
                    }
                }

                gone.Clear();
                foreach (var entry in swapped)
                    if (entry.Key == null) gone.Add(entry.Key);
                foreach (Material material in gone) swapped.Remove(material);
            }
        }

        public static void Restore()
        {
            foreach (var entry in swapped)
            {
                if (entry.Key == null || entry.Value.Key == null) continue;
                entry.Key.shader = entry.Value.Key;
                entry.Key.renderQueue = entry.Value.Value;
            }
            RestoreCameras();
            if (swapped.Count > 0) Debug.Log($"[KSPRaytracing] Scenery lightmapper: {swapped.Count} materials given their own shader back");
            swapped.Clear();
            collectFrame = -CollectFrames;
        }

        static string Describe(Material material, string property)
        {
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0 || !material.HasProperty(property)) return property + " none";
            switch (material.shader.GetPropertyType(index))
            {
                case UnityEngine.Rendering.ShaderPropertyType.Texture:
                    Texture texture = material.GetTexture(property);
                    return texture != null ? $"{property} {texture.name} {texture.width}x{texture.height}" : property + " no texture";
                case UnityEngine.Rendering.ShaderPropertyType.Color:
                case UnityEngine.Rendering.ShaderPropertyType.Vector:
                    return $"{property} {material.GetVector(property)}";
                default:
                    return $"{property} {material.GetFloat(property)}";
            }
        }

        // KSP's shader's properties, once: what the stand-in reads from them (its source isn't available)
        static void LogProperties(Shader shader)
        {
            if (loggedProperties) return;
            loggedProperties = true;
            var names = new List<string>();
            for (int i = 0; i < shader.GetPropertyCount(); i++)
                names.Add($"{shader.GetPropertyName(i)} ({shader.GetPropertyType(i)})");
            Debug.Log($"[KSPRaytracing] Scenery lightmapper: {shader.name} replaced by {OurShader}, its properties: {string.Join(", ", names)}");
        }
    }
}
