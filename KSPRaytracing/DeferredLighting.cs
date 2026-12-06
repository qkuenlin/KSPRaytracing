using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Our own deferred reflections pass (KSPRaytracing/Internal-DeferredReflections, where the ambient and the ray traced
    // GI go into the image) in place of Deferred's while the GI is applied to the render. Only over Deferred's: it reads
    // the globals Deferred sets. Unity's custom deferred shaders are global settings: checked every frame, since Deferred
    // installs its own again (scene loads), and given back to Deferred when the GI is off.
    public static class DeferredLighting
    {
        const string OurShader = "KSPRaytracing/Internal-DeferredReflections";
        const string DeferredShader = "Deferred/Internal-DeferredReflections";

        static Shader previous; // Deferred's, while ours is installed
        static int frame = -1;

        public static bool Installed { get; private set; }

        // Once per frame (before the cameras render). want: the GI is applied to the render.
        public static void Update(bool want)
        {
            if (frame == Time.frameCount) return;
            frame = Time.frameCount;

            Shader current = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredReflections) == BuiltinShaderMode.UseCustom
                ? GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredReflections) : null;
            bool currentIsOurs = current != null && current.name == OurShader;
            Shader ours = ShaderLoader.Find(OurShader);

            if (want && ours != null)
            {
                if (current == ours) { Installed = true; return; }
                // Over Deferred's only (or our own, reloaded by the debug window's Reload shaders)
                if (!currentIsOurs && (current == null || current.name != DeferredShader)) { Installed = false; return; }
                if (!currentIsOurs) previous = current;
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, ours);
                if (!Installed) Debug.Log($"[KSPRaytracing] Deferred reflections pass: {OurShader} installed over {DeferredShader}");
                Installed = true;
            }
            else
            {
                if (currentIsOurs && previous != null)
                {
                    GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredReflections, previous);
                    Debug.Log($"[KSPRaytracing] Deferred reflections pass: {DeferredShader} back");
                }
                Installed = false;
            }
        }
    }
}
