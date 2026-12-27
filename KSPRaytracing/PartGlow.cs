using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // KSP's glow on the parts pointed at or selected (their shaders' rim light, its color in the renderers' property
    // blocks), over DLSS Ray Reconstruction's output instead of in its input, as KSP's outline (SelectionOutline): Ray
    // Reconstruction takes it for light on the part. Each frame, the color is turned off for the 3D cameras' rendering, then
    // the same renderers are drawn in their flat colors, with their depth, for the native side to compute the rim light
    // from the ray tracing's normals (HighlightGlow.hlsl). Transparent parts keep theirs: they aren't in its normals.
    public class PartGlow
    {
        static readonly int RimColorProperty = Shader.PropertyToID("_RimColor");
        static readonly int RimFalloffProperty = Shader.PropertyToID("_RimFalloff");
        static readonly int ColorProperty = Shader.PropertyToID("_Color");
        const int TransparentQueue = 2500;
        static bool loggedTaken, loggedMissing;

        struct Entry
        {
            public Renderer renderer;
            public MaterialPropertyBlock block; // KSP's, as it was
            public Color color;
            public int submeshes;
        }

        readonly List<Entry> entries = new List<Entry>(); // the first count are this frame's, their blocks kept
        readonly List<Material> materials = new List<Material>();
        int count;
        float falloff;
        MaterialPropertyBlock drawBlock;
        CommandBuffer buffer;
        Material flat;
        RenderTexture depthBuffer;
        Matrix4x4 view, projection;
        bool recorded;

        // Render resolution: the parts' colors and depth, null until needed
        public RenderTexture Color { get; private set; }
        public RenderTexture Depth { get; private set; }

        // As Draw, before the main camera renders: its glow is kept off for it
        public void DrawBefore()
        {
            Draw();
            for (int i = 0; i < count; i++)
            {
                Entry entry = entries[i];
                if (entry.renderer == null) continue;
                Color rim = entry.block.GetColor(RimColorProperty);
                entry.block.SetColor(RimColorProperty, UnityEngine.Color.clear);
                entry.renderer.SetPropertyBlock(entry.block);
                entry.block.SetColor(RimColorProperty, rim);
            }
        }

        // True when they were made (again): to be handed over
        public bool EnsureTextures(int width, int height)
        {
            if (Color != null && Color.width == width && Color.height == height && Color.IsCreated() && Depth.IsCreated() && depthBuffer.IsCreated()) return false;
            ReleaseTextures();
            Color = Make(width, height, 0, RenderTextureFormat.ARGB32, "KSPRaytracing glow");
            Depth = Make(width, height, 0, RenderTextureFormat.RFloat, "KSPRaytracing glow depth");
            depthBuffer = Make(width, height, 32, RenderTextureFormat.Depth, "KSPRaytracing glow depth buffer");
            return true;
        }

        static RenderTexture Make(int width, int height, int depth, RenderTextureFormat format, string name)
        {
            var texture = new RenderTexture(width, height, depth, format, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point };
            texture.Create();
            return texture;
        }

        // Before the cameras render: the glowing parts' color turned off. Returns its falloff, 0 when nothing glows
        public float Take()
        {
            Restore();
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ready)
            {
                foreach (Vessel vessel in FlightGlobals.VesselsLoaded)
                    if (vessel != null) Take(vessel.parts);
            }
            else if (HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null)
            {
                if (EditorLogic.fetch.ship != null) Take(EditorLogic.fetch.ship.parts);
                Take(SceneRenderers.DetachedParts);
                TakeTree(EditorLogic.SelectedPart); // held, with the parts on it
            }
            return count > 0 ? falloff : 0f;
        }

        void Take(List<Part> parts)
        {
            for (int i = 0; i < parts.Count; i++) Take(parts[i]);
        }

        void TakeTree(Part part)
        {
            if (part == null) return;
            Take(part);
            foreach (Part child in part.children) TakeTree(child);
        }

        void Take(Part part)
        {
            if (part == null) return;
            if (!part.HighlightActive && (part.mpb == null || !Glows(part.mpb.GetColor(RimColorProperty)))) return;

            int before = count;
            List<Renderer> renderers = part.HighlightRenderer ?? part.FindModelRenderersCached();
            if (renderers == null) return;
            foreach (Renderer renderer in renderers)
                if (renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy) Take(renderer);
            if (count > before)
            {
                if (!loggedTaken) Debug.Log("[KSPRaytracing] Upscaling: KSP's glow on the highlighted parts drawn after Ray Reconstruction");
                loggedTaken = true;
            }
            else if (part.HighlightActive && !loggedMissing)
            {
                loggedMissing = true;
                Debug.Log($"[KSPRaytracing] Upscaling: {part.name} is highlighted, without a glow to move after Ray Reconstruction");
            }
        }

        static bool Glows(Color rim) => rim.a > 0f && rim.maxColorComponent > 0f;

        void Take(Renderer renderer)
        {
            Mesh mesh = renderer is MeshRenderer ? renderer.GetComponent<MeshFilter>()?.sharedMesh : (renderer as SkinnedMeshRenderer)?.sharedMesh;
            if (mesh == null || !renderer.HasPropertyBlock()) return;

            if (count == entries.Count) entries.Add(new Entry { block = new MaterialPropertyBlock() });
            Entry entry = entries[count];
            renderer.GetPropertyBlock(entry.block);
            Color rim = entry.block.GetColor(RimColorProperty);
            if (!Glows(rim)) return; // or taken already
            renderer.GetSharedMaterials(materials);
            foreach (Material material in materials)
                if (material != null && material.renderQueue >= TransparentQueue) return;

            if (count == 0)
            {
                falloff = entry.block.GetFloat(RimFalloffProperty);
                if (falloff <= 0f) falloff = Part.defaultHighlightFalloff;
                if (falloff <= 0f) falloff = 2f;
            }
            entry.renderer = renderer;
            entry.color = new Color(rim.r * rim.a, rim.g * rim.a, rim.b * rim.a, 1f);
            entry.submeshes = Mathf.Min(mesh.subMeshCount, materials.Count);
            entries[count++] = entry;

            entry.block.SetColor(RimColorProperty, UnityEngine.Color.clear);
            renderer.SetPropertyBlock(entry.block);
            entry.block.SetColor(RimColorProperty, rim); // KSP's again, for Restore
        }

        // The main camera's OnPreRender: what it renders with, the jitter included
        public void Record(Camera camera)
        {
            view = camera.worldToCameraMatrix;
            projection = camera.projectionMatrix;
            recorded = true;
        }

        // Once the 3D cameras are done, before the upscale: the glowing renderers into the textures. Then Restore
        public void Draw()
        {
            if (count == 0 || Color == null) return;
            if (flat == null)
            {
                flat = new Material(Shader.Find("Hidden/Internal-Colored")) { name = "KSPRaytracing glow" };
                flat.SetInt("_SrcBlend", (int)BlendMode.One);
                flat.SetInt("_DstBlend", (int)BlendMode.Zero);
                flat.SetInt("_ZWrite", 1);
                flat.SetInt("_ZTest", (int)CompareFunction.LessEqual);
                flat.SetInt("_Cull", (int)CullMode.Off);
                flat.SetColor(ColorProperty, UnityEngine.Color.black);
            }
            if (buffer == null) buffer = new CommandBuffer { name = "KSPRaytracing glow" };
            if (drawBlock == null) drawBlock = new MaterialPropertyBlock();
            buffer.Clear();
            buffer.SetRenderTarget(Color, depthBuffer);
            buffer.ClearRenderTarget(true, true, UnityEngine.Color.clear);
            if (recorded)
            {
                buffer.SetViewProjectionMatrices(view, projection);
                for (int i = 0; i < count; i++)
                {
                    Entry entry = entries[i];
                    if (entry.renderer == null) continue;
                    // In the renderer's own block, which goes before the material: KSP's may have a _Color
                    drawBlock.SetColor(ColorProperty, entry.color);
                    entry.renderer.SetPropertyBlock(drawBlock);
                    for (int submesh = 0; submesh < entry.submeshes; submesh++) buffer.DrawRenderer(entry.renderer, flat, submesh, 0);
                }
            }
            buffer.Blit(depthBuffer, Depth);
            Graphics.ExecuteCommandBuffer(buffer);
        }

        // KSP's colors again
        public void Restore()
        {
            for (int i = 0; i < count; i++)
            {
                Entry entry = entries[i];
                if (entry.renderer != null) entry.renderer.SetPropertyBlock(entry.block);
                entry.renderer = null;
                entries[i] = entry;
            }
            count = 0;
            recorded = false;
        }

        // Before the native side's textures are released or replaced
        public void ReleaseTextures()
        {
            foreach (RenderTexture texture in new[] { Color, Depth, depthBuffer })
                if (texture != null)
                {
                    texture.Release();
                    Object.Destroy(texture);
                }
            Color = Depth = depthBuffer = null;
        }
    }
}
