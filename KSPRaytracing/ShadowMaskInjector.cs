using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Writes the ray traced shadow mask into the sun's screen-space shadow mask (LightEvent.AfterScreenspaceMask),
    // which is what deferred lighting and forward opaque shaders read for the directional light's shadows.
    //
    // - The cascade shadow map itself is left untouched, so effects that sample it directly (e.g. Scatterer godrays and
    //   ocean) keep their regular shadows.
    // - Our command buffer is kept first on that event: other mods that combine into the mask afterwards
    //   (EVE-Redux cloud shadows and eclipses multiply, Scatterer caustics take the minimum) apply on top of ours, and
    //   Scatterer's copy of the mask includes the ray traced shadows. EVE adds its buffers every frame in OnPreCull,
    //   persistent ones (Scatterer) are moved after ours.
    // - The buffer is shared by every camera rendering the light: cameras without ray tracing (scaled space, IVA,
    //   reflection probes) leave the mask untouched, see _KSPRT_MaskActive.
    public static class ShadowMaskInjector
    {
        public const LightEvent MaskEvent = LightEvent.AfterScreenspaceMask;

        // Replace the cascades in the mask (true) or keep the darker of both (false)
        public static bool Replace = true;

        static readonly int ShadowMaskProperty = Shader.PropertyToID("_KSPRT_ShadowMask");
        static readonly int MaskActiveProperty = Shader.PropertyToID("_KSPRT_MaskActive");

        const int ReplacePass = 0, CombinePass = 1;

        static CommandBuffer buffer;
        static Material material;
        // The lights the buffer is on: the sun, and the light of the IVA camera if it's another one
        static readonly System.Collections.Generic.List<Light> lights = new System.Collections.Generic.List<Light>();
        static bool bufferReplaces;
        static Light warnedNoShadowsLight;

        // Called by a ray traced camera right before it renders, with its own mask
        public static void Activate(Light sun, RenderTexture mask)
        {
            if (!EnsureBuffer()) return;

            AttachTo(sun);
            EnsureFirst(sun);

            Shader.SetGlobalTexture(ShadowMaskProperty, mask);
            Shader.SetGlobalFloat(MaskActiveProperty, 1f);
        }

        // Called after the camera rendered, so other cameras leave the mask untouched
        public static void Deactivate()
        {
            Shader.SetGlobalFloat(MaskActiveProperty, 0f);
        }

        public static void Release()
        {
            Deactivate();

            foreach (Light light in lights)
                if (light != null && buffer != null)
                    light.RemoveCommandBuffer(MaskEvent, buffer);
            lights.Clear();

            buffer?.Release();
            buffer = null;

            if (material != null) Object.Destroy(material);
            material = null;
        }

        static bool EnsureBuffer()
        {
            Shader shader = ShaderLoader.Find("KSPRaytracing/ApplyShadowMask");
            if (shader == null) return false;

            if (material == null || material.shader != shader)
            {
                if (material != null) Object.Destroy(material);
                material = new Material(shader);
                buffer?.Clear();
                bufferReplaces = !Replace; // force re-recording below
            }

            if (buffer == null)
            {
                buffer = new CommandBuffer { name = "KSPRaytracing shadow mask" };
                bufferReplaces = !Replace;
            }

            if (bufferReplaces != Replace)
            {
                buffer.Clear();
                buffer.Blit(null, BuiltinRenderTextureType.CurrentActive, material, Replace ? ReplacePass : CombinePass);
                bufferReplaces = Replace;
            }

            return true;
        }

        static void AttachTo(Light light)
        {
            lights.RemoveAll(l => l == null);
            if (lights.Contains(light)) return;
            lights.Add(light);

            if (light.shadows == LightShadows.None && warnedNoShadowsLight != light)
            {
                // Without shadows Unity computes no screen-space mask and never fires the event
                warnedNoShadowsLight = light;
                Debug.LogWarning($"[KSPRaytracing] Light {light.name} has shadows disabled, ray traced shadows can't be applied");
            }
        }

        // GetCommandBuffers returns new managed wrappers of the native buffers, never our own instance: buffers are told
        // apart by name. (Comparing references re-added our buffer once more every frame: thousands of full screen blits.)
        static bool IsOurs(CommandBuffer cb) => cb != null && cb.name == buffer.name;

        static void EnsureFirst(Light light)
        {
            CommandBuffer[] buffers = light.GetCommandBuffers(MaskEvent);

            int ours = 0;
            foreach (var cb in buffers)
                if (IsOurs(cb)) ours++;
            if (ours == 1 && IsOurs(buffers[0])) return;

            foreach (var cb in buffers)
                light.RemoveCommandBuffer(MaskEvent, cb);

            light.AddCommandBuffer(MaskEvent, buffer);

            foreach (var cb in buffers)
                if (!IsOurs(cb)) light.AddCommandBuffer(MaskEvent, cb);
        }
    }
}
