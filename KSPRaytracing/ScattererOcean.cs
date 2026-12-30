using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KSPRaytracing
{
    // Scatterer's own ocean reflections off while the RT water reflections replace them (RaytracingCamera.OceanReflections),
    // and its ocean SSR also while Deferred's SSR is off (DeferredSSR),
    // through reflection on Scatterer's (and Deferred's) internals, Scatterer's settings untouched (nothing saved):
    // - its sky reflections: the ocean material's SKY_REFLECTIONS_ON keyword, swapped for SKY_REFLECTIONS_OFF;
    // - its screen space reflections, Deferred's SSR on the ocean: Scatterer's DeferredReflectionHandler told Deferred's
    //   SSR isn't installed, the ocean unregistered from Deferred's SSR, and Scatterer's ocean command buffers rebuilt (its
    //   OceanCommandBuffer's width cleared: rebuilt at its next frame, asking Deferred again, which now says no).
    // All given back when the RT water reflections are off. Nothing happens without Scatterer (or a version without these
    // members: logged once).
    // Scatterer 0.0878 (the last public one) knows nothing of Deferred's SSR: only its sky reflections to turn off, and no
    // ocean G-buffer, which is made for it (ScattererOceanSurface).
    public static class ScattererOcean
    {
        const string SkyOn = "SKY_REFLECTIONS_ON", SkyOff = "SKY_REFLECTIONS_OFF";
        const int ScanInterval = 30; // frames between looking for Scatterer's ocean command buffers (new cameras, scenes)

        static readonly int ActiveProperty = Shader.PropertyToID("ScattererOceanActiveOnCurrentCamera");
        static bool resolved, available;
        static bool hasSsr; // available, with Deferred's SSR on its ocean
        static Type oceanBufferType;
        static PropertyInfo handlerInstance;
        static FieldInfo ssrInstalledField, widthField, materialField, cameraField;
        static MethodInfo deferredUnregister;

        static bool ssrReplaced, skyReplaced;
        static bool savedSsrInstalled;
        static int frame = -1, lastScan = -1000;
        static readonly List<Component> buffers = new List<Component>();
        static readonly HashSet<Material> skyDisabled = new HashSet<Material>();

        static Type FindType(string name)
        {
            foreach (AssemblyLoader.LoadedAssembly loaded in AssemblyLoader.loadedAssemblies)
            {
                Type type = loaded.assembly.GetType(name, false);
                if (type != null) return type;
            }
            return null;
        }

        static void Resolve()
        {
            if (resolved) return;
            resolved = true;
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            Type handlerType = FindType("Scatterer.DeferredReflectionHandler");
            oceanBufferType = FindType("Scatterer.OceanCommandBuffer");
            if (handlerType == null && oceanBufferType == null) return; // no Scatterer

            handlerInstance = handlerType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public);
            ssrInstalledField = handlerType?.GetField("deferredSSRInstalled", instance);
            widthField = oceanBufferType?.GetField("width", instance);
            materialField = oceanBufferType?.GetField("targetMaterial", instance);
            cameraField = oceanBufferType?.GetField("targetCamera", instance);
            deferredUnregister = FindType("Deferred.ScreenSpaceReflections")?.GetMethod("UnregisterScattererOceanForCamera", BindingFlags.Static | BindingFlags.Public);

            bool members = widthField != null && materialField != null && cameraField != null;
            hasSsr = members && handlerInstance != null && ssrInstalledField != null;
            if (handlerType == null) ScattererOceanSurface.Resolve(oceanBufferType);
            available = hasSsr || members && ScattererOceanSurface.Available;
            Debug.Log(hasSsr ? "[KSPRaytracing] Scatterer's ocean reflections can be replaced by the RT water reflections"
                : available ? "[KSPRaytracing] Scatterer's ocean reflections can be replaced by the RT water reflections, its ocean surface made for them (this version doesn't give it)"
                : "[KSPRaytracing] Scatterer found, but not the members the RT water reflections need: its ocean keeps its own");
        }

        // Before the camera renders, after its culling (its OnPreRender): the ocean surface when Scatterer doesn't give it
        public static void Prepare(Camera camera)
        {
            Resolve();
            ScattererOceanSurface.Prepare(camera);
        }

        // Scatterer's ocean drawn by this camera this frame, its surface known (its OnPreRender, after Prepare)
        public static bool DrawnBy(Camera camera) =>
            ScattererOceanSurface.Available ? ScattererOceanSurface.DrawnBy(camera) : Shader.GetGlobalInt(ActiveProperty) == 1;

        static void Scan()
        {
            buffers.Clear();
            foreach (UnityEngine.Object found in UnityEngine.Object.FindObjectsOfType(oceanBufferType))
                if (found is Component component && component != null)
                    buffers.Add(component);
        }

        // The water's albedo for the ray traced world's ocean (gamma space): Scatterer's upwelling color (_Ocean_Color,
        // linear) of its ocean material, a deep blue without it. Looked up with the scans.
        public static Color WaterAlbedo { get; private set; } = new Color(0.08f, 0.15f, 0.22f);

        static void UpdateWaterAlbedo()
        {
            foreach (Component buffer in buffers)
            {
                if (!(materialField.GetValue(buffer) is Material material) || material == null || !material.HasProperty("_Ocean_Color")) continue;
                Vector4 c = material.GetVector("_Ocean_Color");
                WaterAlbedo = new Color(Mathf.Pow(Mathf.Clamp01(c.x), 1f / 2.2f), Mathf.Pow(Mathf.Clamp01(c.y), 1f / 2.2f), Mathf.Pow(Mathf.Clamp01(c.z), 1f / 2.2f));
                return;
            }
        }

        // Rebuilt at Scatterer's next frame for the camera, its SSR asked for again
        static void Rebuild(Component buffer, bool unregister)
        {
            if (unregister && deferredUnregister != null && cameraField.GetValue(buffer) is Camera camera && camera != null)
                deferredUnregister.Invoke(null, new object[] { camera });
            widthField.SetValue(buffer, 0);
        }

        // Once per frame. ssrOff: Scatterer's ocean SSR off (the RT water reflections replace it, or DeferredSSR turned
        // Deferred's SSR off: Scatterer's ocean would keep reading its last, frozen output); skyOff: its sky reflections
        // off (the RT water reflections replace them)
        public static void Update(bool ssrOff, bool skyOff)
        {
            if (frame == Time.frameCount) return;
            frame = Time.frameCount;
            Resolve();
            if (!available) return;

            object handler = hasSsr ? handlerInstance.GetValue(null, null) : null;
            if (hasSsr && handler == null) return;
            if (!hasSsr) ssrOff = false; // none to turn off

            bool scanned = false;
            if (ssrOff != ssrReplaced || skyOff != skyReplaced || Time.frameCount - lastScan >= ScanInterval)
            {
                Scan();
                UpdateWaterAlbedo();
                lastScan = Time.frameCount;
                scanned = true;
            }

            if (ssrOff && !ssrReplaced)
            {
                savedSsrInstalled = (bool)ssrInstalledField.GetValue(handler);
                ssrInstalledField.SetValue(handler, false);
                foreach (Component buffer in buffers) Rebuild(buffer, true);
                ssrReplaced = true;
                Debug.Log($"[KSPRaytracing] Scatterer's ocean SSR off ({buffers.Count} ocean command buffers rebuilt)");
            }
            else if (ssrOff && scanned)
            {
                ssrInstalledField.SetValue(handler, false); // a new handler (scene change)
            }
            else if (!ssrOff && ssrReplaced)
            {
                ssrInstalledField.SetValue(handler, savedSsrInstalled);
                foreach (Component buffer in buffers) Rebuild(buffer, false);
                ssrReplaced = false;
                Debug.Log("[KSPRaytracing] Scatterer's ocean SSR back");
            }

            if (skyOff && scanned)
            {
                foreach (Component buffer in buffers)
                {
                    if (!(materialField.GetValue(buffer) is Material material) || material == null) continue;
                    if (material.IsKeywordEnabled(SkyOn))
                    {
                        material.DisableKeyword(SkyOn);
                        material.EnableKeyword(SkyOff);
                        skyDisabled.Add(material);
                    }
                }
            }
            else if (!skyOff && skyReplaced)
            {
                RestoreSky();
            }
            skyReplaced = skyOff;
        }

        static void RestoreSky()
        {
            foreach (Material material in skyDisabled)
            {
                if (material == null) continue;
                material.DisableKeyword(SkyOff);
                material.EnableKeyword(SkyOn);
            }
            skyDisabled.Clear();
        }

        // Everything given back (the mod going away)
        public static void Restore()
        {
            ScattererOceanSurface.Release();
            if (!available) return;
            object handler = hasSsr ? handlerInstance.GetValue(null, null) : null;
            if (ssrReplaced && handler != null)
            {
                ssrInstalledField.SetValue(handler, savedSsrInstalled);
                Scan();
                foreach (Component buffer in buffers) Rebuild(buffer, false);
            }
            ssrReplaced = false;
            RestoreSky();
            skyReplaced = false;
        }
    }
}
