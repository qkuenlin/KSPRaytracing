using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Layers blended over parts (SceneSources.Helper.Overlay: Procedural Tiled Heatshields' soot and ash over its tiles),
    // blended into the G-buffer instead of over the lit image. Their transparent shader draws them after the deferred
    // lighting: lit by KSP's flat ambient, without the ray traced shadows, GI and reflections of the surface under them, and
    // missing from the albedo Ray Reconstruction gets, which then takes them for light on the part and blurs them. In the
    // G-buffer they're the surface itself, as in the RT world (Overlays.hlsli): the albedo blended by their alpha, the
    // specular and smoothness under them faded out (soot and ash are matt), the normal kept.
    // One per camera: taken in its OnPreCull (not drawn by Unity while it renders), given back in its OnPostRender.
    public class SurfaceLayers
    {
        public static bool Enabled = true;

        // Before the passes that read the G-buffer: RaytracingCamera moves its own after this one
        const CameraEvent Event = CameraEvent.BeforeReflections;

        // Soot and ash take the gloss away well before they hide the color: the specular and smoothness fade this many times
        // faster than the albedo. Overlays.hlsli OverlayGlossFade
        const float GlossFade = 2.5f;

        static readonly int MainTexProperty = Shader.PropertyToID("_MainTex");
        static readonly int MainTexSTProperty = Shader.PropertyToID("_MainTex_ST");
        static readonly int ColorProperty = Shader.PropertyToID("_Color");
        static readonly int OpacityProperty = Shader.PropertyToID("_Opacity");

        static Material material;
        static Material fade; // all four channels times 1 - alpha (GBuffer1: specular, smoothness), null: not found (yet)
        static bool loggedMissing, loggedUsed, fadeSearched;

        readonly List<Renderer> taken = new List<Renderer>();
        readonly List<Material> materials = new List<Material>();
        readonly Plane[] frustum = new Plane[6];
        MaterialPropertyBlock block;
        CommandBuffer buffer;
        Camera attached;

        // The plain alpha blended ones lit by Unity: what the G-buffer can hold (no glow, no additive blending)
        static bool Supported(Material layer)
        {
            if (layer == null || layer.shader == null) return false;
            string name = layer.shader.name;
            return (name == "KSP/Alpha/Translucent" || name == "Legacy Shaders/Transparent/Diffuse") &&
                   layer.HasProperty(ColorProperty) && layer.HasProperty(MainTexProperty);
        }

        // Unity's UI shader: a texture times a color, alpha blended, with settable depth test and color mask
        static bool EnsureMaterial()
        {
            if (material != null) return true;
            Shader shader = Shader.Find("UI/Default");
            if (shader == null)
            {
                if (!loggedMissing) Debug.LogWarning("[KSPRaytracing] UI/Default not found: the layers over parts stay lit by KSP");
                loggedMissing = true;
                return false;
            }
            material = new Material(shader) { name = "KSPRaytracing surface layers" };
            material.SetInt("unity_GUIZTestMode", (int)CompareFunction.LessEqual);
            material.SetInt("_ColorMask", (int)(ColorWriteMask.Red | ColorWriteMask.Green | ColorWriteMask.Blue)); // occlusion, smoothness kept
            return true;
        }

        // The smoothness is in GBuffer1's alpha: fading it takes a shader with a texture whose blending can be set to
        // (zero, 1 - source alpha), as Unity's Standard with its transparent variants. KSP's build may not have those: drawn
        // once into a small texture each, read back without waiting, the first one giving the right value is used. Until
        // then, or without any: the specular alone is faded (material).
        public static void FindFade()
        {
            if (fadeSearched) return;
            fadeSearched = true;

            var layer = new Texture2D(1, 1, TextureFormat.RGBA32, false, true) { name = "KSPRaytracing layer test" };
            layer.SetPixel(0, 0, new Color(1f, 1f, 1f, 0.5f));
            layer.Apply();
            var mesh = new Mesh { name = "KSPRaytracing layer test" }; // over the whole target, both sides
            mesh.vertices = new[] { new Vector3(-1f, -1f, 0f), new Vector3(-1f, 3f, 0f), new Vector3(3f, -1f, 0f) };
            mesh.uv = new[] { Vector2.zero, Vector2.zero, Vector2.zero };
            mesh.normals = new[] { Vector3.back, Vector3.back, Vector3.back };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 1 };

            RenderTexture active = RenderTexture.active;
            int waiting = 0;
            foreach (string name in new[] { "Standard", "Standard (Specular setup)" })
                foreach (string keyword in new[] { "_ALPHABLEND_ON", "_ALPHAPREMULTIPLY_ON" })
                {
                    Shader shader = Shader.Find(name);
                    if (shader == null) continue;
                    var candidate = new Material(shader) { name = "KSPRaytracing surface layers fade" };
                    candidate.EnableKeyword(keyword);
                    candidate.SetInt("_SrcBlend", (int)BlendMode.Zero);
                    candidate.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                    candidate.SetInt("_ZWrite", 0);
                    candidate.SetTexture(MainTexProperty, layer);
                    candidate.SetColor(ColorProperty, new Color(0f, 0f, 0f, 0.5f));

                    var target = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                    target.Create();
                    using (var test = new CommandBuffer { name = "KSPRaytracing layer test" })
                    {
                        test.SetRenderTarget(target);
                        test.ClearRenderTarget(false, true, Color.white);
                        test.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                        test.DrawMesh(mesh, Matrix4x4.identity, candidate, 0, 0);
                        Graphics.ExecuteCommandBuffer(test);
                    }
                    waiting++;
                    AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32, request =>
                    {
                        Color32 result = request.hasError ? default : request.GetData<Color32>()[5];
                        // 1 - 0.5 * 0.5 in every channel
                        bool right = Near(result.r) && Near(result.g) && Near(result.b) && Near(result.a);
                        if (right && fade == null)
                        {
                            fade = candidate;
                            Debug.Log($"[KSPRaytracing] Layers over parts: roughness from {name} {keyword}");
                        }
                        else Object.Destroy(candidate);
                        target.Release();
                        Object.Destroy(target);
                        if (--waiting > 0) return;
                        Object.Destroy(layer);
                        Object.Destroy(mesh);
                        if (fade == null) Debug.LogWarning($"[KSPRaytracing] Layers over parts: no shader to change the roughness (last {result})");
                    });
                }
            RenderTexture.active = active;
        }

        static bool Near(byte value) => Mathf.Abs(value - 191) <= 3;

        // The camera's OnPreCull. active: the ray tracing draws this camera, deferred
        public void Take(Camera camera, bool active)
        {
            Restore();
            buffer?.Clear();
            if (!active || !Enabled || NativeScene.Overlays.Count == 0 || !EnsureMaterial()) return;

            GeometryUtility.CalculateFrustumPlanes(camera, frustum);
            foreach (Renderer renderer in NativeScene.Overlays)
            {
                if (renderer == null || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
                    (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0 || !GeometryUtility.TestPlanesAABB(frustum, renderer.bounds)) continue;
                renderer.GetSharedMaterials(materials);
                if (materials.Count > 0 && materials.TrueForAll(Supported)) taken.Add(renderer);
            }
            if (taken.Count == 0) return;

            taken.Sort((a, b) => a.sharedMaterial.renderQueue.CompareTo(b.sharedMaterial.renderQueue));
            if (buffer == null) buffer = new CommandBuffer { name = "KSPRaytracing surface layers" };
            if (block == null) block = new MaterialPropertyBlock();
            // The specular first: its fade doesn't depend on the albedo
            Record(BuiltinRenderTextureType.GBuffer1, false);
            Record(BuiltinRenderTextureType.GBuffer0, true);
            if (attached != camera)
            {
                Detach();
                camera.AddCommandBuffer(Event, buffer);
                attached = camera;
            }
            foreach (Renderer renderer in taken) renderer.forceRenderingOff = true;

            if (loggedUsed) return;
            loggedUsed = true;
            Debug.Log($"[KSPRaytracing] {camera.name}: {taken.Count} layers over parts drawn into the G-buffer, e.g. {taken[0].name} ({taken[0].sharedMaterial.shader.name})");
        }

        void Record(BuiltinRenderTextureType target, bool albedo)
        {
            Material draw = !albedo && fade != null ? fade : material;
            buffer.SetRenderTarget(target, BuiltinRenderTextureType.CameraTarget);
            foreach (Renderer renderer in taken)
            {
                Mesh mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null) continue;
                Matrix4x4 matrix = renderer.localToWorldMatrix;
                renderer.GetSharedMaterials(materials);
                for (int i = 0; i < Mathf.Min(mesh.subMeshCount, materials.Count); i++)
                {
                    Material layer = materials[i];
                    Color color = layer.GetColor(ColorProperty);
                    if (layer.HasProperty(OpacityProperty)) color.a *= layer.GetFloat(OpacityProperty);
                    if (color.a <= 0.001f || mesh.GetIndexCount(i) == 0) continue;

                    Texture texture = layer.GetTexture(MainTexProperty);
                    Vector2 scale = layer.GetTextureScale(MainTexProperty), offset = layer.GetTextureOffset(MainTexProperty);
                    block.SetTexture(MainTexProperty, texture != null ? texture : Texture2D.whiteTexture);
                    block.SetVector(MainTexSTProperty, new Vector4(scale.x, scale.y, offset.x, offset.y));
                    // Black over the specular: what's under the layer times 1 - its alpha (over 1: clamped, the G-buffer's format)
                    block.SetColor(ColorProperty, albedo ? color : new Color(0f, 0f, 0f, color.a * GlossFade));
                    buffer.DrawMesh(mesh, matrix, draw, i, 0, block);
                }
            }
        }

        // The camera's OnPostRender: drawn by the other cameras as before
        public void Restore()
        {
            foreach (Renderer renderer in taken)
                if (renderer != null) renderer.forceRenderingOff = false;
            taken.Clear();
        }

        void Detach()
        {
            if (attached != null && buffer != null) attached.RemoveCommandBuffer(Event, buffer);
            attached = null;
        }

        public void Release()
        {
            Restore();
            Detach();
            buffer?.Release();
            buffer = null;
        }
    }
}
