using System.Linq;
using UnityEngine;
using UnityEngine.XR;

namespace KSPRaytracing
{
    // Small rendering helpers, adapted from the Deferred mod (GPL-3.0)
    public static class Utils
    {
        public static bool VREnabled()
        {
            return XRSettings.loadedDeviceName != string.Empty;
        }

        public static void GetCameraRenderDimensions(Camera camera, out int width, out int height)
        {
            if (VREnabled())
            {
                width = XRSettings.eyeTextureWidth;
                height = XRSettings.eyeTextureHeight;
            }
            else if (camera.activeTexture != null)
            {
                width = camera.activeTexture.width;
                height = camera.activeTexture.height;
            }
            else
            {
                width = camera.pixelWidth;
                height = camera.pixelHeight;
            }
        }

        public static RenderTexture CreateRenderTexture(int width, int height, RenderTextureFormat format, bool randomWrite)
        {
            var rt = new RenderTexture(width, height, 0, format)
            {
                useMipMap = false,
                autoGenerateMips = false,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                enableRandomWrite = randomWrite,
                antiAliasing = 1,
            };
            rt.Create();
            return rt;
        }

        public static void ReleaseRenderTexture(ref RenderTexture texture)
        {
            if (texture == null) return;
            texture.Release();
            Object.Destroy(texture);
            texture = null;
        }

        public static Camera FindCamera(string name)
        {
            return Camera.allCameras.FirstOrDefault(c => c.name == name);
        }
    }
}
