using System.Collections.Generic;
using UnityEngine;

namespace KSPRaytracing
{
    // The IVA's baked lightmap, dimmed while the ray traced GI lights the IVA. KSP's InternalSpace materials (and
    // Deferred's replacements of them) emit lightmap.r * _LightColor1 + lightmap.g * _LightColor2: both colors are scaled
    // by the fraction kept (RaytracingCamera.GIIVALightmap) on the interiors' materials, and put back one frame after the
    // GI stops lighting the IVA. The materials can be shared with KSP's prefabs: their original colors are kept until
    // they're restored, so nothing stays dimmed.
    public static class IVALightmap
    {
        const int RefreshFrames = 60; // interiors spawn and change: their materials are collected again this often

        static readonly int LightColor1 = Shader.PropertyToID("_LightColor1");
        static readonly int LightColor2 = Shader.PropertyToID("_LightColor2");
        static readonly int LightMap = Shader.PropertyToID("_LightMap");

        struct Original { public Color color1, color2; }
        static readonly Dictionary<Material, Original> originals = new Dictionary<Material, Original>();
        static readonly List<Renderer> renderers = new List<Renderer>();
        static float applied = 1f; // the fraction the materials in originals are at
        static int lastApplyFrame = -10, refreshFrame = -RefreshFrames;

        public static int MaterialCount => originals.Count;

        // While the GI lights the IVA this frame (before its G-buffer pass): the fraction of the lightmap kept
        public static void Apply(float kept)
        {
            lastApplyFrame = Time.frameCount;
            kept = Mathf.Clamp01(kept);

            bool added = false;
            if (Time.frameCount - refreshFrame >= RefreshFrames)
            {
                refreshFrame = Time.frameCount;
                added = Collect();
            }
            if (!added && Mathf.Approximately(kept, applied)) return;

            applied = kept;
            foreach (var entry in originals)
            {
                if (entry.Key == null) continue;
                entry.Key.SetColor(LightColor1, entry.Value.color1 * kept);
                entry.Key.SetColor(LightColor2, entry.Value.color2 * kept);
            }
        }

        // Once per frame: the lightmap as baked again when the GI no longer lights the IVA
        public static void Update()
        {
            if (originals.Count > 0 && Time.frameCount - lastApplyFrame > 1)
                Restore();
        }

        public static void Restore()
        {
            foreach (var entry in originals)
            {
                if (entry.Key == null) continue;
                entry.Key.SetColor(LightColor1, entry.Value.color1);
                entry.Key.SetColor(LightColor2, entry.Value.color2);
            }
            originals.Clear();
            applied = 1f;
            refreshFrame = -RefreshFrames;
        }

        // The lightmapped materials of the interiors, their colors as baked. True if any is new.
        static bool Collect()
        {
            bool added = false;
            foreach (InternalModel model in Object.FindObjectsOfType<InternalModel>())
            {
                model.GetComponentsInChildren(true, renderers);
                foreach (Renderer renderer in renderers)
                {
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (material == null || originals.ContainsKey(material) ||
                            !material.HasProperty(LightMap) || !material.HasProperty(LightColor1) || !material.HasProperty(LightColor2))
                            continue;
                        originals[material] = new Original { color1 = material.GetColor(LightColor1), color2 = material.GetColor(LightColor2) };
                        added = true;
                    }
                }
            }
            renderers.Clear();

            // New ones are at their baked colors: bring every material to the current fraction again
            if (added) applied = -1f;
            return added;
        }
    }
}
