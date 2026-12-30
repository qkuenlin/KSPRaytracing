using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // The ocean surface (depth, waves' normals) made by the native plugin (OceanSurface.h) with a Scatterer that doesn't
    // give its own: 0.0878, the last public version. The newer ones make an ocean G-buffer for Deferred's SSR, which the
    // RT water reflections (GlassInputs.shader) and the upscalers (FsrInputs.shader) read; this gives them the same
    // textures under the same names. From what Scatterer draws its ocean with, read through reflection: its copy of the
    // camera's depth with the ocean in it, and its waves' FFT maps. Nothing of Scatterer's is changed, but its copy of the
    // image, made again with the RT water reflections in it (CopyScreen).
    //
    // Also the ray traced sun shadows on that ocean (RaytracingCamera.OceanShadows). Scatterer's ocean shader reads the
    // sun's shadow map itself, not the screen's shadow mask the ray traced ones are written to: its ocean is given a shadow
    // map without any shadow (TakeShadows), drawn once more with one all in shadow, and each pixel mixed from the two with
    // the shadow rays traced from the water (OceanShade.hlsl). As far as Unity's shadows go (Scatterer's settings: 50 km).
    static class ScattererOceanSurface
    {
        // Scatterer's ocean's event, after it: our buffer added again each frame, as Scatterer adds its own (its culling)
        const CameraEvent SurfaceEvent = CameraEvent.AfterImageEffectsOpaque;
        const int CopyDepthPass = 3; // Scatterer/CopyCameraDepth: the camera's depth into a color texture
        const int NodeScanInterval = 30; // frames between looking for the ocean of a new body or scene

        static readonly int DepthProperty = Shader.PropertyToID("oceanGbufferDepth");
        static readonly int NormalsProperty = Shader.PropertyToID("oceanGbufferNormalsAndSigma");
        static readonly int VarianceMaxProperty = Shader.PropertyToID("_VarianceMax");
        static readonly int OceanActiveProperty = Shader.PropertyToID("ScattererOceanActiveOnCurrentCamera");

        static Type bufferType, nodeType;
        static FieldInfo renderingField, materialField, depthField, screenField, copyMaterialField;
        static FieldInfo nodeMaterialField, uxField, uyField, uzField, offsetField, resolutionField, managerField;
        static FieldInfo gridSizesField, choppynessField, varianceField, varianceTextureField, varianceMaxField;
        static readonly FieldInfo[] mapFields = new FieldInfo[4];
        static FieldInfo xField, yField, zField;
        static MethodInfo getRadius;

        static Camera attached;
        static CommandBuffer commands;
        static RenderTexture sceneDepth, outputDepth, outputNormals;
        static RenderTexture screen; // Scatterer's copy of the image with its ocean
        static Component buffer;
        static UnityEngine.Object node;
        static int lastNodeScan = -1000, preparedFrame = -1, drawnFrame = -1;
        static bool logged;

        // The native pointers of the textures, asked for only when a texture changes (it waits for the render thread)
        static readonly Texture[] textures = new Texture[NativePlugin.OceanSurfaceTextures];
        static readonly NativePlugin.OceanSurfaceFrame frame = new NativePlugin.OceanSurfaceFrame();

        // The shadows: the maps without and all in shadow, the ocean all in shadow, the rays' mask, the mixed image
        const int ShadowMapSize = 16;
        static readonly int ShadowMapProperty = Shader.PropertyToID("_ShadowMapTextureScatterer");
        static FieldInfo rendererField;
        static RenderTexture litMap, shadowedMap, shadowed, shadowedDepth, mask, shaded;
        static MaterialPropertyBlock litBlock, shadowedBlock;
        static Renderer taken; // Scatterer's ocean, given the map without shadows
        static Camera takenBy;
        static RenderTexture nativeMask; // given to the native plugin, for this view
        static int nativeMaskView = -1;
        static Mesh shadowedMesh;
        static Matrix4x4 shadowedMatrix;
        static Material oceanMaterial;
        static IntPtr shadeData;
        static readonly Texture[] shadeTextures = new Texture[NativePlugin.OceanSurfaceTextures];
        static readonly NativePlugin.OceanSurfaceFrame shadeFrame = new NativePlugin.OceanSurfaceFrame();

        // This Scatterer needs it, and has what it's made from
        public static bool Available { get; private set; }
        public static bool ShadowsAvailable => Available && rendererField != null;

        // oceanBufferType: Scatterer.OceanCommandBuffer
        public static void Resolve(Type oceanBufferType)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            if (oceanBufferType == null) return;
            bufferType = oceanBufferType;
            Assembly scatterer = bufferType.Assembly;
            nodeType = scatterer.GetType("Scatterer.OceanFFTgpu", false);
            if (nodeType == null) return;

            renderingField = bufferType.GetField("renderingEnabled", instance);
            materialField = bufferType.GetField("targetMaterial", instance);
            depthField = bufferType.GetField("depthCopyRenderTexture", instance);
            screenField = bufferType.GetField("oceanRenderTexture", instance);
            copyMaterialField = bufferType.GetField("copyCameraDepthMaterial", instance);
            rendererField = bufferType.GetField("targetRenderer", instance);
            nodeMaterialField = nodeType.GetField("m_oceanMaterial", instance);
            uxField = nodeType.GetField("ux", instance);
            uyField = nodeType.GetField("uy", instance);
            uzField = nodeType.GetField("uz", instance);
            offsetField = nodeType.GetField("offset", instance);
            resolutionField = nodeType.GetField("m_resolution", instance);
            managerField = nodeType.GetField("prolandManager", instance);
            gridSizesField = nodeType.GetField("m_gridSizes", instance);
            choppynessField = nodeType.GetField("m_choppyness", instance);
            varianceField = nodeType.GetField("m_varianceRenderTexture", instance);
            varianceTextureField = nodeType.GetField("m_varianceTexture", instance);
            varianceMaxField = nodeType.GetField("m_varianceMax", instance);
            bool maps = true;
            for (int i = 0; i < mapFields.Length; i++)
            {
                mapFields[i] = nodeType.GetField("m_map" + (i + 1), instance);
                maps &= mapFields[i] != null;
            }
            xField = offsetField?.FieldType.GetField("x", instance);
            yField = offsetField?.FieldType.GetField("y", instance);
            zField = offsetField?.FieldType.GetField("z", instance);
            getRadius = managerField?.FieldType.GetMethod("GetRadius", instance, null, Type.EmptyTypes, null);

            Available = maps && renderingField != null && materialField != null && depthField != null && screenField != null && copyMaterialField != null &&
                        nodeMaterialField != null && uxField != null && uyField != null && uzField != null && resolutionField != null &&
                        gridSizesField != null && choppynessField != null && varianceField != null && varianceTextureField != null &&
                        varianceMaxField != null && xField != null && yField != null && zField != null && getRadius != null;
        }

        // Its surface made for this camera this frame
        public static bool DrawnBy(Camera camera) => drawnFrame == Time.frameCount && attached == camera;

        // From the camera's OnPreRender: Scatterer decided in its culling whether its ocean is drawn. One camera, the
        // main flight one; once per frame, whoever asks first
        public static void Prepare(Camera camera)
        {
            if (!Available || preparedFrame == Time.frameCount) return;
            preparedFrame = Time.frameCount;
            if (NativePlugin.Initialized && Record(camera))
                drawnFrame = Time.frameCount;
            else
                Detach();
        }

        static bool Record(Camera camera)
        {
            if (buffer == null || buffer.gameObject != camera.gameObject) buffer = camera.GetComponent(bufferType);
            if (buffer == null || !(bool)renderingField.GetValue(buffer)) return false;
            Material material = materialField.GetValue(buffer) as Material;
            Material copyMaterial = copyMaterialField.GetValue(buffer) as Material;
            RenderTexture oceanDepth = depthField.GetValue(buffer) as RenderTexture;
            screen = screenField.GetValue(buffer) as RenderTexture;
            if (material == null || copyMaterial == null || copyMaterial.passCount <= CopyDepthPass || oceanDepth == null || !oceanDepth.IsCreated()) return false;
            if (!FindNode(material)) return false;

            int width = oceanDepth.width, height = oceanDepth.height;
            if (outputDepth == null || outputDepth.width != width || outputDepth.height != height)
            {
                ReleaseTextures();
                sceneDepth = Utils.CreateRenderTexture(width, height, RenderTextureFormat.RFloat, false);
                outputDepth = Utils.CreateRenderTexture(width, height, RenderTextureFormat.RFloat, true);
                outputNormals = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, true);
            }

            Texture variance = varianceField.GetValue(node) as RenderTexture;
            float varianceMax = 1f;
            if (variance == null) // made on the CPU, scaled to 8 bits
            {
                variance = varianceTextureField.GetValue(node) as Texture;
                varianceMax = ((Vector2)varianceMaxField.GetValue(node)).x;
            }
            bool complete = SetTexture(0, oceanDepth) & SetTexture(1, sceneDepth) & SetTexture(6, variance) &
                            SetTexture(7, outputDepth) & SetTexture(8, outputNormals);
            for (int i = 0; i < mapFields.Length; i++)
                complete &= SetTexture(2 + i, mapFields[i].GetValue(node) as Texture);
            if (!complete) return false;

            // OceanSurface.hlsl's constants
            Matrix4x4 projection = camera.projectionMatrix, toWorld = camera.cameraToWorldMatrix;
            Vector3 ux = Vector(uxField), uy = Vector(uyField), uz = Vector(uzField), offset = Vector(offsetField);
            Vector4 gridSizes = (Vector4)gridSizesField.GetValue(node);
            float radius = (float)(double)getRadius.Invoke(managerField.GetValue(node), null);
            // The cell of Scatterer's grid its waves are filtered for: made for the screen, stretched to the camera's size
            float cell = (int)resolutionField.GetValue(node) * 0.5f * width / Mathf.Max(1, Screen.width);
            Vector3 right = toWorld.GetColumn(0), up = toWorld.GetColumn(1), back = toWorld.GetColumn(2);
            Set(0, projection.m00, projection.m11, projection.m02, projection.m12);
            Set(1, camera.nearClipPlane, camera.farClipPlane, offset.z, radius);
            Set(2, Vector3.Dot(ux, right), Vector3.Dot(ux, up), Vector3.Dot(ux, back), offset.x);
            Set(3, Vector3.Dot(uy, right), Vector3.Dot(uy, up), Vector3.Dot(uy, back), offset.y);
            Set(4, Vector3.Dot(uz, right), Vector3.Dot(uz, up), Vector3.Dot(uz, back), cell);
            Set(5, ux.x, uy.x, uz.x, 0f);
            Set(6, ux.y, uy.y, uz.y, 0f);
            Set(7, ux.z, uy.z, uz.z, 0f);
            Set(8, gridSizes);
            Set(9, (Vector4)choppynessField.GetValue(node));
            Set(10, textures[2].width, varianceMax, 0f, 0f);
            frame.size[0] = (uint)width;
            frame.size[1] = (uint)height;
            IntPtr data = NativePlugin.CommitOceanSurface(frame);
            if (data == IntPtr.Zero) return false;

            Attach(camera);
            commands.Clear();
            // Copied as Scatterer does before drawing its ocean: the same values where there's no water
            commands.Blit(null, sceneDepth, copyMaterial, CopyDepthPass);
            commands.IssuePluginEventAndData(NativePlugin.RenderEventAndDataFunc, NativePlugin.RenderEventOceanSurface, data);
            commands.SetGlobalTexture(DepthProperty, outputDepth);
            commands.SetGlobalTexture(NormalsProperty, outputNormals);

            if (!logged)
            {
                logged = true;
                Debug.Log($"[KSPRaytracing] Scatterer's ocean surface made for {camera.name}, {width}x{height}");
            }
            return true;
        }

        // Around the readers that check Scatterer's own flag (GlassInputs.shader): only there, other mods read it too
        public static void Begin(CommandBuffer reader, Camera camera)
        {
            if (!DrawnBy(camera)) return;
            reader.SetGlobalInt(OceanActiveProperty, 1);
            reader.SetGlobalVector(VarianceMaxProperty, Vector4.one); // the variance is given unscaled
        }

        public static void End(CommandBuffer reader, Camera camera)
        {
            if (DrawnBy(camera)) reader.SetGlobalInt(OceanActiveProperty, 0);
        }

        // After the RT water reflections: Scatterer copied the image right after its ocean, and draws its atmosphere from
        // that copy, over them. Copied again, as it does. (Its newer versions copy it just before the atmosphere)
        public static void CopyScreen(CommandBuffer water, Camera camera)
        {
            if (!DrawnBy(camera) || screen == null) return;
            water.Blit(BuiltinRenderTextureType.CameraTarget, new RenderTargetIdentifier(screen));
            water.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        }

        // From the camera's OnPreCull: Scatterer's ocean drawn without shadows by this camera, for ShadeShadows to put the
        // ray traced ones back. Given back after the camera (RestoreShadows), or when they can't be (PrepareShadows)
        public static void TakeShadows(Camera camera, bool wanted)
        {
            RestoreShadows();
            if (!wanted || !ShadowsAvailable || !NativePlugin.Initialized) return;
            if (buffer == null || buffer.gameObject != camera.gameObject) return; // known from the last frame (Record)
            Material material = materialField.GetValue(buffer) as Material;
            Renderer renderer = rendererField.GetValue(buffer) as Renderer;
            if (material == null || renderer == null || material.IsKeywordEnabled("OCEAN_SHADOWS_OFF")) return; // Scatterer's setting
            if (litMap == null || !litMap.IsCreated() || !shadowedMap.IsCreated())
            {
                Utils.ReleaseRenderTexture(ref litMap);
                Utils.ReleaseRenderTexture(ref shadowedMap);
                litMap = CreateShadowMap(1f);
                shadowedMap = CreateShadowMap(0f);
                if (litBlock == null) litBlock = new MaterialPropertyBlock();
                if (shadowedBlock == null) shadowedBlock = new MaterialPropertyBlock();
                litBlock.SetTexture(ShadowMapProperty, litMap);
                shadowedBlock.SetTexture(ShadowMapProperty, shadowedMap);
            }
            renderer.SetPropertyBlock(litBlock);
            taken = renderer;
            takenBy = camera;
        }

        public static void RestoreShadows()
        {
            if (taken != null) taken.SetPropertyBlock(null); // Scatterer sets none
            taken = null;
            takenBy = null;
        }

        // depth: 1 the far plane, nothing in shadow; 0 the near one, everything
        static RenderTexture CreateShadowMap(float depth)
        {
            // 16 bits: the shader's depth clamped to 0 to 1 when compared
            RenderTexture map = new RenderTexture(ShadowMapSize, ShadowMapSize, 16, RenderTextureFormat.Shadowmap) { wrapMode = TextureWrapMode.Clamp };
            map.Create();
            RenderTexture active = RenderTexture.active;
            Graphics.SetRenderTarget(map);
            GL.Clear(true, false, Color.clear, depth);
            RenderTexture.active = active;
            return map;
        }

        // From the camera's OnPreRender, after Prepare: whether ShadeShadows can be recorded, the water's surface being in
        // positions. fade: the linear view depths the shadows fade out between (y 0: none)
        public static bool PrepareShadows(Camera camera, int view, RenderTexture positions, int samples, Vector2 fade)
        {
            if (taken == null || takenBy != camera || !DrawnBy(camera) || !CommitShadows(view, positions, fade))
            {
                RestoreShadows();
                return false;
            }
            NativePlugin.SetWaterParams(view, samples);
            return true;
        }

        static bool CommitShadows(int view, RenderTexture positions, Vector2 fade)
        {
            if (screen == null || !screen.IsCreated()) return false;
            int width = positions.width, height = positions.height;
            if (screen.width != width || screen.height != height) return false;
            MeshFilter filter = taken.GetComponent<MeshFilter>();
            shadowedMesh = filter != null ? filter.sharedMesh : null;
            shadowedMatrix = taken.localToWorldMatrix;
            oceanMaterial = materialField.GetValue(buffer) as Material;
            if (shadowedMesh == null || oceanMaterial == null) return false;

            if (mask == null || mask.width != width || mask.height != height)
            {
                ReleaseShadowTextures();
                shadowed = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, false);
                shadowedDepth = new RenderTexture(width, height, 24, RenderTextureFormat.Depth) { antiAliasing = 1 };
                shadowedDepth.Create();
                mask = Utils.CreateRenderTexture(width, height, RenderTextureFormat.R8, true);
                shaded = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, true);
            }
            if (nativeMask != mask || nativeMaskView != view)
            {
                NativePlugin.SetWaterView(view, mask);
                nativeMask = mask;
                nativeMaskView = view;
            }

            // OceanShade.hlsl's inputs, output and constants
            if (!(SetTexture(shadeTextures, shadeFrame, 0, screen) & SetTexture(shadeTextures, shadeFrame, 1, shadowed) &
                  SetTexture(shadeTextures, shadeFrame, 2, mask) & SetTexture(shadeTextures, shadeFrame, 3, positions) &
                  SetTexture(shadeTextures, shadeFrame, 7, shaded))) return false;
            shadeFrame.constants[0] = fade.x;
            shadeFrame.constants[1] = fade.y;
            shadeFrame.size[0] = (uint)width;
            shadeFrame.size[1] = (uint)height;
            shadeFrame.size[2] = NativePlugin.OceanSurfacePassShade;
            shadeData = NativePlugin.CommitOceanSurface(shadeFrame);
            return shadeData != IntPtr.Zero;
        }

        // After the water's rays (its glass event), before its reflections. The image without shadows: Scatterer's own copy,
        // made after its ocean and the clouds' shadows on it
        public static void ShadeShadows(CommandBuffer water)
        {
            water.Blit(new RenderTargetIdentifier(screen), shadowed);
            water.SetRenderTarget(shadowed, shadowedDepth);
            water.ClearRenderTarget(true, false, Color.clear);
            water.DrawMesh(shadowedMesh, shadowedMatrix, oceanMaterial, 0, 0, shadowedBlock);
            water.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            water.IssuePluginEventAndData(NativePlugin.RenderEventAndDataFunc, NativePlugin.RenderEventOceanSurface, shadeData);
            water.Blit(shaded, BuiltinRenderTextureType.CameraTarget);
        }

        // The native plugin forgot its views (released), or the shadows aren't wanted anymore
        public static void ForgetNativeView() { nativeMask = null; nativeMaskView = -1; }

        public static void ReleaseShadows()
        {
            RestoreShadows();
            ReleaseShadowTextures();
            Utils.ReleaseRenderTexture(ref litMap);
            Utils.ReleaseRenderTexture(ref shadowedMap);
        }

        static void ReleaseShadowTextures()
        {
            if (nativeMask != null) NativePlugin.SetWaterView(nativeMaskView, null);
            ForgetNativeView();
            Utils.ReleaseRenderTexture(ref shadowed);
            Utils.ReleaseRenderTexture(ref shadowedDepth);
            Utils.ReleaseRenderTexture(ref mask);
            Utils.ReleaseRenderTexture(ref shaded);
            Array.Clear(shadeTextures, 0, shadeTextures.Length);
            Array.Clear(shadeFrame.textures, 0, shadeFrame.textures.Length);
        }

        // The ocean drawn with this material
        static bool FindNode(Material material)
        {
            if (node != null && nodeMaterialField.GetValue(node) as Material == material) return true;
            if (Time.frameCount - lastNodeScan < NodeScanInterval) return false;
            lastNodeScan = Time.frameCount;
            node = null;
            foreach (UnityEngine.Object found in UnityEngine.Object.FindObjectsOfType(nodeType))
                if (nodeMaterialField.GetValue(found) as Material == material) node = found;
            return node != null;
        }

        static bool SetTexture(int index, Texture texture) => SetTexture(textures, frame, index, texture);

        static bool SetTexture(Texture[] textures, NativePlugin.OceanSurfaceFrame frame, int index, Texture texture)
        {
            if (texture == null || texture is RenderTexture render && !render.IsCreated()) return false;
            if (textures[index] != texture || frame.textures[index] == IntPtr.Zero)
            {
                textures[index] = texture;
                frame.textures[index] = texture.GetNativeTexturePtr();
            }
            return frame.textures[index] != IntPtr.Zero;
        }

        static Vector3 Vector(FieldInfo field)
        {
            object value = field.GetValue(node); // Scatterer's Vector3d2, doubles
            return new Vector3((float)(double)xField.GetValue(value), (float)(double)yField.GetValue(value), (float)(double)zField.GetValue(value));
        }

        static void Set(int row, Vector4 v) => Set(row, v.x, v.y, v.z, v.w);

        static void Set(int row, float x, float y, float z, float w)
        {
            frame.constants[row * 4] = x;
            frame.constants[row * 4 + 1] = y;
            frame.constants[row * 4 + 2] = z;
            frame.constants[row * 4 + 3] = w;
        }

        static void Attach(Camera camera)
        {
            Detach();
            if (commands == null) commands = new CommandBuffer { name = "KSPRaytracing ocean surface" };
            camera.AddCommandBuffer(SurfaceEvent, commands);
            attached = camera;
        }

        static void Detach()
        {
            if (attached != null) attached.RemoveCommandBuffer(SurfaceEvent, commands);
            attached = null;
        }

        static void ReleaseTextures()
        {
            Utils.ReleaseRenderTexture(ref sceneDepth);
            Utils.ReleaseRenderTexture(ref outputDepth);
            Utils.ReleaseRenderTexture(ref outputNormals);
        }

        public static void Release()
        {
            Detach();
            commands?.Release();
            commands = null;
            ReleaseShadows();
            ReleaseTextures();
            Array.Clear(textures, 0, textures.Length);
            Array.Clear(frame.textures, 0, frame.textures.Length);
            buffer = null;
            screen = null;
            node = null;
            drawnFrame = -1;
        }
    }
}
