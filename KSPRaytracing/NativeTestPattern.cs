using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // M1 interop test (docs/D3D12Interop.md): the native plugin's D3D12 device writes an animated test pattern into a
    // texture shared with D3D11, Unity's render thread waits on the shared fence and copies it into this RenderTexture,
    // which is then drawn over the camera. Toggled from the debug window.
    public class NativeTestPattern : MonoBehaviour
    {
        public static bool Show = false;

        const CameraEvent DisplayEvent = CameraEvent.AfterImageEffects;

        Camera targetCamera;
        CommandBuffer commandBuffer;
        RenderTexture texture;
        bool registered;
        int generation = -1; // NativePlugin.DeviceGeneration it was registered with

        void Start()
        {
            targetCamera = GetComponent<Camera>();
            commandBuffer = new CommandBuffer { name = "KSPRaytracing native test pattern" };
            targetCamera.AddCommandBuffer(DisplayEvent, commandBuffer);
        }

        void OnPreRender()
        {
            if (commandBuffer == null) return;

            commandBuffer.Clear();

            if (!Show || !NativePlugin.Initialized)
            {
                Unregister();
                return;
            }

            Utils.GetCameraRenderDimensions(targetCamera, out int width, out int height);

            if (texture == null || texture.width != width || texture.height != height)
            {
                Unregister();
                Utils.ReleaseRenderTexture(ref texture);

                texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                texture.Create();
            }

            if (generation != NativePlugin.DeviceGeneration)
            {
                registered = false; // new device
                generation = NativePlugin.DeviceGeneration;
            }

            if (!registered)
            {
                NativePlugin.SetTestPatternTarget(texture);
                registered = true;
            }

            // Render thread: D3D12 dispatch -> shared fence -> D3D11 copy into the texture, then draw it
            commandBuffer.IssuePluginEvent(NativePlugin.RenderEventFunc, NativePlugin.RenderEventTestPattern);
            commandBuffer.Blit(texture, BuiltinRenderTextureType.CameraTarget);
        }

        void Unregister()
        {
            if (!registered) return;
            NativePlugin.SetTestPatternTarget(null);
            registered = false;
        }

        void OnDestroy()
        {
            Unregister();

            if (commandBuffer != null)
            {
                if (targetCamera != null) targetCamera.RemoveCommandBuffer(DisplayEvent, commandBuffer);
                commandBuffer.Release();
                commandBuffer = null;
            }

            Utils.ReleaseRenderTexture(ref texture);
        }
    }
}
