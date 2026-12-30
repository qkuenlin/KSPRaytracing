using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // What DLSS Ray Reconstruction is told of the transparent objects over the main camera's image (clouds, plumes,
    // particles), which have no depth, motion nor material in its inputs:
    // - the image before and after they're drawn, for the native side to make the one without them (NVIDIA's color before
    //   transparency, RayReconstructionInputs.hlsl);
    // - what the ray traced reflections on the water added to the one before (RaytracingCamera draws it), its specular albedo;
    // - the engines' heat haze (Waterfall's distortion shader: the image behind it, read a bit further) isn't drawn into the
    //   noisy image, whose pixels it moves away from their surface's depth, motion and material. It is drawn with a ramp of
    //   the screen's UV as the image behind it: the UV each of its pixels shows, for the clean image (RayReconstructionOutput.hlsl)
    public class TransparentLayers
    {
        static readonly int BackgroundProperty = Shader.PropertyToID("_BackgroundTexture"); // the haze shader's grab pass
        static readonly int HighlightProperty = Shader.PropertyToID("_Highlight");          // its debug tint
        const RenderTextureFormat DistortionFormat = RenderTextureFormat.ARGBFloat; // two channels would do, but can't be shared with D3D12
        const int RampStep = 4; // render pixels per texel: read bilinearly, to 1/64th of a pixel
        static bool loggedHaze, loggedTarget;

        readonly List<MeshRenderer> candidates = new List<MeshRenderer>();
        readonly List<MeshRenderer> hidden = new List<MeshRenderer>(); // this frame's haze
        readonly Plane[] frustum = new Plane[6];
        MaterialPropertyBlock block;
        CommandBuffer beforeBuffer, afterBuffer;
        Camera attached;
        Vector2Int renderSize, targetSize; // targetSize: the camera's target's, zero until known
        Texture2D ramp;
        RenderTexture target; // the haze at the target's size, when it isn't the render size

        // Render resolution; null until needed
        public RenderTexture Before { get; private set; }
        public RenderTexture After { get; private set; }
        public RenderTexture Distortion { get; private set; }
        public RenderTexture WaterReflections { get; private set; }

        // This frame's
        public bool HasLayers { get; private set; }
        public bool HasDistortion => hidden.Count > 0;
        // The camera's image is its whole target, at the display's size: Ray Reconstruction can take its place in it
        public bool Whole(Vector2Int display) => HasLayers && targetSize == renderSize && renderSize == display;

        // Before the cameras render, their viewports set. withHaze: false in the cockpit, drawn over the haze.
        // True when textures were made (again): to be handed over
        public bool Update(Camera camera, Vector2Int render, Vector2Int display, bool withHaze)
        {
            Restore();
            if (camera != attached || render != renderSize) targetSize = Vector2Int.zero;
            Attach(camera);
            renderSize = render;

            // The camera's viewport is its target's corner, or its whole target
            HasLayers = targetSize == render || targetSize == display;
            if (!HasLayers)
            {
                if (targetSize != Vector2Int.zero && !loggedTarget)
                {
                    loggedTarget = true;
                    Debug.LogWarning($"[KSPRaytracing] Upscaling: transparent objects not told to Ray Reconstruction, the camera's target is {targetSize}");
                }
                return false;
            }

            bool made = Ensure(ref layersMade, render, () =>
            {
                Before = Make(render, RenderTextureFormat.RGB111110Float, "KSPRaytracing before transparent");
                After = Make(render, RenderTextureFormat.RGB111110Float, "KSPRaytracing after transparent");
                WaterReflections = Make(render, RenderTextureFormat.ARGBHalf, "KSPRaytracing water reflections");
            }, Before, After, WaterReflections);
            if (made) Debug.Log($"[KSPRaytracing] Upscaling: transparent objects told apart for Ray Reconstruction, the camera's target is {targetSize}");

            if (withHaze) SceneRenderers.CollectHaze(candidates);
            else candidates.Clear();
            if (candidates.Count > 0)
            {
                // With the first engine that has one, not when it starts
                made |= Ensure(ref hazeMade, render, () =>
                {
                    Distortion = Make(render, DistortionFormat, "KSPRaytracing distortion");
                    MakeRamp(render);
                }, Distortion);
                Take(camera);
            }
            return made;
        }

        Vector2Int layersMade, hazeMade;

        static bool Ensure(ref Vector2Int made, Vector2Int size, System.Action make, params RenderTexture[] textures)
        {
            bool there = made == size;
            foreach (RenderTexture texture in textures) there &= texture != null && texture.IsCreated();
            if (there) return false;
            foreach (RenderTexture texture in textures) Release(texture);
            make();
            made = size;
            return true;
        }

        void Take(Camera camera)
        {
            GeometryUtility.CalculateFrustumPlanes(camera, frustum);
            foreach (MeshRenderer renderer in candidates)
            {
                if (renderer == null || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
                    (camera.cullingMask & 1 << renderer.gameObject.layer) == 0) continue;
                Material material = renderer.sharedMaterial;
                if (material == null || material.GetFloat(HighlightProperty) > 0f) continue;
                if (!GeometryUtility.TestPlanesAABB(frustum, renderer.bounds)) continue;
                renderer.forceRenderingOff = true;
                hidden.Add(renderer);
            }
            if (hidden.Count > 0 && !loggedHaze)
            {
                loggedHaze = true;
                Debug.Log("[KSPRaytracing] Upscaling: the engines' heat haze drawn after Ray Reconstruction");
            }
        }

        // The camera's OnPreRender
        public void Record(Camera camera)
        {
            if (camera != attached) return;
            beforeBuffer.Clear();
            afterBuffer.Clear();
            // After everyone else's there (the ray traced reflections on the glass)
            camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, afterBuffer);
            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, afterBuffer);
            if (!HasLayers) return;
            bool whole = targetSize == renderSize;
            Vector2 corner = whole ? Vector2.one : new Vector2(renderSize.x / (float)targetSize.x, renderSize.y / (float)targetSize.y);
            beforeBuffer.Blit(BuiltinRenderTextureType.CameraTarget, Before, corner, Vector2.zero);
            beforeBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            afterBuffer.Blit(BuiltinRenderTextureType.CameraTarget, After, corner, Vector2.zero);
            if (hidden.Count > 0) RecordHaze(camera, whole, corner);
            afterBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        void RecordHaze(Camera camera, bool whole, Vector2 corner)
        {
            if (!whole && (target == null || target.width != targetSize.x || target.height != targetSize.y || !target.IsCreated()))
            {
                Release(target);
                target = Make(targetSize, DistortionFormat, "KSPRaytracing distortion (target)");
            }
            if (block == null) block = new MaterialPropertyBlock();
            RenderTexture drawn = whole ? Distortion : target;
            // Hidden by what is in front of it, as in the image
            afterBuffer.SetRenderTarget(drawn, BuiltinRenderTextureType.CameraTarget);
            afterBuffer.ClearRenderTarget(false, true, new Color(-1f, -1f, 0f, 0f));
            if (!whole) afterBuffer.SetViewport(new Rect(0f, 0f, renderSize.x, renderSize.y));
            afterBuffer.SetGlobalTexture(BackgroundProperty, ramp);
            foreach (MeshRenderer renderer in hidden)
            {
                if (renderer == null) continue;
                Mesh mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
                Material material = renderer.sharedMaterial;
                if (mesh == null || material == null) continue;
                renderer.GetPropertyBlock(block); // cleared without one
                // Its inside then its outside, the last two passes (after the grab pass, if that counts as one)
                for (int pass = Mathf.Max(0, material.passCount - 2); pass < material.passCount; pass++)
                    for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                        afterBuffer.DrawMesh(mesh, renderer.localToWorldMatrix, material, submesh, pass, block);
            }
            if (!whole) afterBuffer.Blit(target, Distortion, corner, Vector2.zero);
        }

        // After the camera's render: its target
        public void PostRender(Camera camera)
        {
            if (camera != attached) return;
            RenderTexture texture = camera.activeTexture;
            targetSize = texture != null ? new Vector2Int(texture.width, texture.height) : Vector2Int.zero;
        }

        // The haze as it was, once the cameras are done
        public void Restore()
        {
            foreach (MeshRenderer renderer in hidden)
                if (renderer != null) renderer.forceRenderingOff = false;
            hidden.Clear();
        }

        public void Stop()
        {
            Restore();
            Detach();
            HasLayers = false;
            targetSize = Vector2Int.zero;
        }

        // Before the native side's textures are released or replaced
        public void ReleaseTextures()
        {
            Release(Before);
            Release(After);
            Release(Distortion);
            Release(WaterReflections);
            Release(target);
            Before = After = Distortion = WaterReflections = target = null;
            if (ramp != null) Object.Destroy(ramp);
            ramp = null;
            HasLayers = false;
        }

        void Attach(Camera camera)
        {
            if (camera == attached) return;
            Detach();
            if (beforeBuffer == null)
            {
                beforeBuffer = new CommandBuffer { name = "KSPRaytracing before transparent" };
                afterBuffer = new CommandBuffer { name = "KSPRaytracing after transparent" };
            }
            beforeBuffer.Clear();
            afterBuffer.Clear();
            camera.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, beforeBuffer);
            camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, afterBuffer);
            attached = camera;
        }

        void Detach()
        {
            if (attached != null)
            {
                attached.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, beforeBuffer);
                attached.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, afterBuffer);
            }
            attached = null;
        }

        // Each texel its own UV
        void MakeRamp(Vector2Int size)
        {
            if (ramp != null) Object.Destroy(ramp);
            int width = Mathf.Max(1, size.x / RampStep), height = Mathf.Max(1, size.y / RampStep);
            ramp = new Texture2D(width, height, TextureFormat.RGFloat, false, true)
                { name = "KSPRaytracing distortion ramp", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            NativeArray<Vector2> texels = ramp.GetRawTextureData<Vector2>();
            for (int y = 0, i = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    texels[i++] = new Vector2((x + 0.5f) / width, (y + 0.5f) / height);
            ramp.Apply(false, true);
        }

        static RenderTexture Make(Vector2Int size, RenderTextureFormat format, string name)
        {
            var texture = new RenderTexture(size.x, size.y, 0, format, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point };
            texture.Create();
            return texture;
        }

        static void Release(RenderTexture texture)
        {
            if (texture == null) return;
            texture.Release();
            Object.Destroy(texture);
        }
    }
}
