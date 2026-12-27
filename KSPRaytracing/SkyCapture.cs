using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // The sky as a cubemap, for the GI rays that miss: KSP has no sky texture (its blue is Kerbin's atmosphere mesh drawn
    // by the scaled space camera, the "skybox" is the galaxy's stars), and its reflection probes don't see scaled
    // space. A hidden copy of the scaled space camera renders the atmospheres and the bodies (layers 9 and 10) into a
    // cubemap, one face per frame. Scaled space has the local world's axes: directions match. The sun's own mesh
    // is hidden during the capture (its light is traced directly). LDR, as the game's camera renders it (the atmosphere
    // shader's HDR output has huge values around the sun: fireflies in the one ray per pixel GI).
    public static class SkyCapture
    {
        // Per face: the RT reflections see it sharp (the GI a blurred level). One face rendered per frame.
        public const int Size = 512;
        const int CullingMask = (1 << 9) | (1 << 10); // atmospheres, scaled bodies

        static Camera camera;
        static RenderTexture cube;
        static int face, lastFrame = -1;
        static CelestialBody sunBody;
        static Renderer[] sunRenderers;

        // Renders this frame's face (once per frame), null without a scaled space camera (editors, main menu)
        public static Texture Update()
        {
            if (lastFrame == Time.frameCount) return cube;
            lastFrame = Time.frameCount;

            Camera source = Utils.FindCamera("Camera ScaledSpace");
            if (source == null || !source.isActiveAndEnabled) return null;

            if (cube == null)
            {
                cube = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGB32) // 16 bit depth: atmosphere and body z-fight (noise)
                {
                    dimension = TextureDimension.Cube,
                    useMipMap = true,
                    autoGenerateMips = false, // generated explicitly: not reliably done for RenderToCubemap's faces
                    filterMode = FilterMode.Trilinear,
                    name = "KSPRaytracing sky",
                };
                cube.Create();
                face = -1; // all faces the first time
            }

            if (camera == null)
            {
                var go = new GameObject("KSPRaytracing sky capture");
                Object.DontDestroyOnLoad(go);
                camera = go.AddComponent<Camera>();
                camera.enabled = false;
            }

            camera.CopyFrom(source);
            // Square 90 degree faces: not the source's own projection (upscaling jitters it at the render's aspect)
            camera.ResetProjectionMatrix();
            camera.ResetWorldToCameraMatrix();
            camera.rect = new Rect(0f, 0f, 1f, 1f); // copied inside the source's rendering: upscaling's scaled viewport
            camera.transform.position = source.transform.position;
            camera.cullingMask = CullingMask;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.targetTexture = null;
            camera.allowMSAA = false;
            camera.allowHDR = false;

            HideSun(true);
            try { camera.RenderToCubemap(cube, face < 0 ? 63 : 1 << face); }
            finally { HideSun(false); }
            cube.GenerateMips(); // the GI samples a blurred level
            face = (face + 1) % 6;
            return cube;
        }

        static void HideSun(bool hide)
        {
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (sun != sunBody || sunRenderers == null)
            {
                sunBody = sun;
                sunRenderers = sun != null && sun.scaledBody != null ? sun.scaledBody.GetComponentsInChildren<Renderer>(true) : new Renderer[0];
            }
            foreach (Renderer renderer in sunRenderers)
                if (renderer != null) renderer.forceRenderingOff = hide;
        }

        public static void Release()
        {
            if (camera != null) Object.Destroy(camera.gameObject);
            camera = null;
            if (cube != null) cube.Release();
            cube = null;
        }
    }
}
