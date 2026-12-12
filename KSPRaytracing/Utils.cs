using UnityEngine;

namespace KSPRaytracing
{
    // Small helpers for cameras and render textures
    public static class Utils
    {
        // The size a camera renders at: its target texture's when it has one, else its pixel rect's
        public static void GetCameraRenderDimensions(Camera camera, out int width, out int height)
        {
            RenderTexture target = camera.activeTexture;
            width = target != null ? target.width : camera.pixelWidth;
            height = target != null ? target.height : camera.pixelHeight;
        }

        // A plain 2D render target: no depth, no mips, no MSAA, point sampled and clamped
        public static RenderTexture CreateRenderTexture(int width, int height, RenderTextureFormat format, bool randomWrite)
        {
            RenderTexture texture = new RenderTexture(width, height, 0, format);
            texture.useMipMap = false;
            texture.autoGenerateMips = false;
            texture.antiAliasing = 1;
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.enableRandomWrite = randomWrite;
            texture.Create();
            return texture;
        }

        // Releases and destroys a render texture, and clears the reference (null: nothing to do)
        public static void ReleaseRenderTexture(ref RenderTexture texture)
        {
            if (texture != null)
            {
                texture.Release();
                Object.Destroy(texture);
            }
            texture = null;
        }

        // The first enabled camera with that name, null when there is none
        public static Camera FindCamera(string name)
        {
            foreach (Camera camera in Camera.allCameras)
                if (camera.name == name)
                    return camera;
            return null;
        }
    }
}
