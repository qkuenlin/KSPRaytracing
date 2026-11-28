using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Displays the ray tracing world debug view on cameras rendering after the flight cameras, e.g. the IVA InternalCamera,
    // which would otherwise draw the cockpit over it. The view itself is traced by RaytracedShadows on the flight camera,
    // which KSP keeps at the kerbal's eye position in the world while in IVA.
    public class RTWorldDebugOverlay : MonoBehaviour
    {
        const CameraEvent OverlayCameraEvent = CameraEvent.AfterImageEffects;

        Camera targetCamera;
        CommandBuffer commandBuffer;

        void Start()
        {
            targetCamera = GetComponent<Camera>();
            commandBuffer = new CommandBuffer() { name = "KSPRaytracing world debug overlay" };
            targetCamera.AddCommandBuffer(OverlayCameraEvent, commandBuffer);
        }

        void OnPreRender()
        {
            if (commandBuffer == null) return;

            commandBuffer.Clear();

            // Only when a flight camera traced the view this frame
            if (RaytracedShadows.Enabled && RaytracedShadows.WorldDebugView &&
                RaytracedShadows.LatestDebugMaterial != null && RaytracedShadows.LatestDebugFrame == Time.frameCount)
            {
                commandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, RaytracedShadows.LatestDebugMaterial, 0);
            }
        }

        void OnDestroy()
        {
            if (commandBuffer != null)
            {
                if (targetCamera != null) targetCamera.RemoveCommandBuffer(OverlayCameraEvent, commandBuffer);
                commandBuffer.Release();
                commandBuffer = null;
            }
        }
    }
}
