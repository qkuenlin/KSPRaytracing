using System.Reflection;
using Highlighting;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // KSP's outline around the parts pointed at or selected (its HighlightingSystem, on the flight and editor cameras), drawn
    // over the upscaled image instead of into the upscaler's input (Upscaling): it has no surface, depth nor motion of its
    // own, which Ray Reconstruction takes for the scene's. The component draws the outlines into a buffer of its own before
    // the opaque image effects, and puts it over the image in its OnRenderImage: between the two, the buffer is copied and
    // left empty (it then adds nothing there), the copy goes over the upscaled image with the component's own shader.
    // The parts' own glow (their shader's rim color): PartGlow.
    public class SelectionOutline
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly FieldInfo BufferField = typeof(HighlightingSystem).GetField("highlightingBuffer", Fields);
        static readonly FieldInfo CompositeField = typeof(HighlightingSystem).GetField("compMaterial", Fields);
        static readonly int BufferProperty = Shader.PropertyToID("_HighlightingBuffer"); // the composite shader's
        static bool loggedUnavailable;

        HighlightingSystem system;
        CommandBuffer buffer;
        Camera attached;
        RenderTexture copy;    // the outlines, at the render resolution, jittered
        RenderTexture overlay; // at the display resolution, without the jitter

        // The camera whose outlines are taken this frame, null: none
        public Camera Camera { get; private set; }
        // Puts them over the image it copies (_MainTex); null while there are none to put
        public Material Material { get; private set; }

        // Before the cameras render: takes the main camera's outlines
        public void Update(Camera main, int displayWidth, int displayHeight)
        {
            HighlightingSystem found = main != null ? main.GetComponent<HighlightingSystem>() : null;
            if (found == null || !found.isActiveAndEnabled)
            {
                Stop();
                return;
            }
            var composite = CompositeField?.GetValue(null) as Material;
            if (BufferField == null || CompositeField == null)
            {
                if (!loggedUnavailable) Debug.LogWarning("[KSPRaytracing] Upscaling: KSP's outline can't be drawn after the upscale (its component differs)");
                loggedUnavailable = true;
            }
            if (BufferField == null || composite == null || composite.shader == null) // null too until its first use
            {
                Stop();
                return;
            }

            system = found;
            if (attached != main) Detach();
            Camera = main;
            if (Material == null) Material = new Material(composite.shader) { name = "KSPRaytracing outline" };
            if (overlay == null || overlay.width != displayWidth || overlay.height != displayHeight || !overlay.IsCreated())
            {
                Release(ref overlay);
                overlay = Make(displayWidth, displayHeight, RenderTextureFormat.ARGB32, "KSPRaytracing outline (display)");
                Material.SetTexture(BufferProperty, overlay);
            }
        }

        // The camera's OnPreRender, after the component's own (which makes its buffer): jitter, the frame's in UV
        public void Record(Vector2 jitter)
        {
            var source = system != null ? BufferField.GetValue(system) as RenderTexture : null;
            if (buffer == null) buffer = new CommandBuffer { name = "KSPRaytracing outline" };
            buffer.Clear();
            if (source != null)
            {
                if (copy == null || copy.width != source.width || copy.height != source.height || !copy.IsCreated())
                {
                    Release(ref copy);
                    copy = Make(source.width, source.height, RenderTextureFormat.ARGB32, "KSPRaytracing outline (render)");
                }
                buffer.Blit(source, copy);
                buffer.SetRenderTarget(source);
                buffer.ClearRenderTarget(false, true, Color.clear);
                // The image is moved by +jitter: back
                buffer.Blit(copy, overlay, Vector2.one, jitter);
            }
            else
            {
                buffer.SetRenderTarget(overlay);
                buffer.ClearRenderTarget(false, true, Color.clear);
            }
            buffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            if (attached == Camera) return;
            // The component fills its buffer at BeforeImageEffectsOpaque
            Camera.AddCommandBuffer(CameraEvent.AfterImageEffectsOpaque, buffer);
            attached = Camera;
        }

        // The outlines where KSP draws them again
        public void Stop()
        {
            Detach();
            Camera = null;
            system = null;
            Release(ref copy);
            Release(ref overlay);
            if (Material != null) Object.Destroy(Material);
            Material = null;
        }

        void Detach()
        {
            if (attached != null && buffer != null) attached.RemoveCommandBuffer(CameraEvent.AfterImageEffectsOpaque, buffer);
            attached = null;
        }

        // KSP's own is one of these too: its colors as they are
        static RenderTexture Make(int width, int height, RenderTextureFormat format, string name)
        {
            var texture = new RenderTexture(width, height, 0, format, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            texture.Create();
            return texture;
        }

        static void Release(ref RenderTexture texture)
        {
            if (texture == null) return;
            texture.Release();
            Object.Destroy(texture);
            texture = null;
        }
    }
}
