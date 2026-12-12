using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Our own deferred passes in place of Deferred's, only over Deferred's (they read the globals Deferred sets). Unity's
    // custom deferred shaders are global settings: checked every frame, since Deferred installs its own again (scene
    // loads), and given back to Deferred when ours aren't wanted.
    // - The reflections pass (KSPRaytracing/Internal-DeferredReflections, where the ambient and the ray traced GI and
    //   reflections go into the image) while the GI or the reflections are applied to the render.
    // - The lighting pass (KSPRaytracing/Internal-DeferredShading: the ray traced passes' GGX for the sun and the lights,
    //   and the EON diffuse) while GGXLights or EonDiffuse is on (EON alone: with Unity's specular, as Deferred's pass).
    public static class DeferredLighting
    {
        // The ray traced passes' GGX in the render's lights (else Unity's BRDF, as Deferred has it)
        public static bool GGXLights = true;
        // EON diffuse (energy preserving Oren-Nayar, its roughness from the GGX's) in the render's lights (EonDiffuse.cginc;
        // the glass with GGXLights only) and at the rays' hits (Lights.hlsli), else Lambert
        public static bool EonDiffuse = true;
        static readonly int RTEonDiffuseProperty = Shader.PropertyToID("_RTEonDiffuse");
        static readonly int RTGGXLightsProperty = Shader.PropertyToID("_RTGGXLights");

        class Slot
        {
            readonly BuiltinShaderType type;
            readonly string ourShader, deferredShader;
            Shader previous; // Deferred's, while ours is installed
            public bool Installed { get; private set; }

            public Slot(BuiltinShaderType type, string ourShader, string deferredShader)
            {
                this.type = type;
                this.ourShader = ourShader;
                this.deferredShader = deferredShader;
            }

            public void Update(bool want)
            {
                Shader current = GraphicsSettings.GetShaderMode(type) == BuiltinShaderMode.UseCustom ? GraphicsSettings.GetCustomShader(type) : null;
                bool currentIsOurs = current != null && current.name == ourShader;
                Shader ours = ShaderLoader.Find(ourShader);

                if (want && ours != null)
                {
                    if (current == ours) { Installed = true; return; }
                    // Over Deferred's only (or our own, reloaded by the debug window's Reload shaders)
                    if (!currentIsOurs && (current == null || current.name != deferredShader)) { Installed = false; return; }
                    if (!currentIsOurs) previous = current;
                    GraphicsSettings.SetCustomShader(type, ours);
                    if (!Installed) Debug.Log($"[KSPRaytracing] {type} pass: {ourShader} installed over {deferredShader}");
                    Installed = true;
                }
                else
                {
                    if (currentIsOurs && previous != null)
                    {
                        GraphicsSettings.SetCustomShader(type, previous);
                        Debug.Log($"[KSPRaytracing] {type} pass: {deferredShader} back");
                    }
                    Installed = false;
                }
            }
        }

        static readonly Slot reflections = new Slot(BuiltinShaderType.DeferredReflections,
            "KSPRaytracing/Internal-DeferredReflections", "Deferred/Internal-DeferredReflections");
        static readonly Slot shading = new Slot(BuiltinShaderType.DeferredShading,
            "KSPRaytracing/Internal-DeferredShading", "Deferred/Internal-DeferredShading");
        static int frame = -1;

        // The glass (NativeScene.GlassRenderers) of Unity's Standard (Specular setup), the kerbals' visors: forward
        // shaded, out of the lighting pass, so their shader is swapped for KSPRaytracing/GlassGGX (the same GGX) while
        // GGXLights is on, the material's own shader and queue given back afterwards
        public const string GlassShader = "KSPRaytracing/GlassGGX";
        const string SwappedShader = "Standard (Specular setup)";
        static readonly Dictionary<Material, KeyValuePair<Shader, int>> swapped = new Dictionary<Material, KeyValuePair<Shader, int>>();
        static readonly List<Material> gone = new List<Material>();

        static void UpdateGlass(bool want)
        {
            Shader ggx = ShaderLoader.Find(GlassShader);
            if (want && ggx != null)
            {
                foreach (Renderer renderer in NativeScene.GlassRenderers)
                {
                    if (renderer == null) continue;
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (material == null || material.shader == null) continue;
                        if (material.shader.name == SwappedShader && !swapped.ContainsKey(material))
                        {
                            swapped[material] = new KeyValuePair<Shader, int>(material.shader, material.renderQueue);
                            int queue = material.renderQueue;
                            material.shader = ggx;
                            material.renderQueue = queue;
                        }
                        else if (material.shader != ggx && material.shader.name == GlassShader)
                        {
                            material.shader = ggx; // reloaded shaders
                        }
                    }
                }

                gone.Clear();
                foreach (var entry in swapped)
                    if (entry.Key == null) gone.Add(entry.Key);
                foreach (Material material in gone) swapped.Remove(material);
            }
            else if (swapped.Count > 0)
            {
                foreach (var entry in swapped)
                {
                    if (entry.Key == null || entry.Value.Key == null) continue;
                    entry.Key.shader = entry.Value.Key;
                    entry.Key.renderQueue = entry.Value.Value;
                }
                swapped.Clear();
            }
        }

        // The reflections pass is ours
        public static bool Installed => reflections.Installed;
        // The lighting pass is ours
        public static bool ShadingInstalled => shading.Installed;

        // Once per frame (before the cameras render). want: the GI or the reflections are applied to the render.
        public static void Update(bool want)
        {
            if (frame == Time.frameCount) return;
            frame = Time.frameCount;
            reflections.Update(want);
            bool ggx = GGXLights && RaytracingCamera.Active;
            Shader.SetGlobalFloat(RTEonDiffuseProperty, EonDiffuse ? 1f : 0f);
            Shader.SetGlobalFloat(RTGGXLightsProperty, GGXLights ? 1f : 0f);
            shading.Update(ggx || (EonDiffuse && RaytracingCamera.Active));
            UpdateGlass(ggx);
        }
    }
}
