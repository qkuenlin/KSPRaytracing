using UnityEngine;

namespace KSPRaytracing
{
    // Loaded from the KSPRaytracing_config node (GameData/KSPRaytracing/KSPRaytracing.cfg)
    public class Settings
    {
        // KSP layers: 0 = parts, 15 = local scenery (terrain, KSC), 17 = EVA kerbals, 19 = physical objects
        public const int DefaultLayerMask = (1 << 0) | (1 << 15) | (1 << 17) | (1 << 19);

        [Persistent] public bool useRaytracedShadows = true;
        [Persistent] public bool replaceShadowCascades = true;
        [Persistent] public int layerMask = DefaultLayerMask;
        [Persistent] public float maxDistance = 10000f;

        [Persistent] public float minPixelSize = 2f;
        [Persistent] public bool includeIVA = true;
        [Persistent] public bool includeSkinned = false;
        [Persistent] public int skinnedRefreshFrames = 0;

        [Persistent] public bool warnWithoutDeferred = true;

        // D3D11 native plugin: D3D12 debug layer messages in KSP.log (slow, needs the Windows "Graphics Tools" feature)
        [Persistent] public bool nativeDebugLayer = false;

        // D3D11 native plugin: skinned meshes (kerbals, flags, launch clamp hoses), skinned on the GPU every frame
        [Persistent] public bool nativeIncludeSkinned = true;

        // D3D11 native plugin: skinned BLASes refit every frame (false: fully rebuilt every frame, slower)
        [Persistent] public bool nativeSkinnedRefit = true;

        // D3D11 native plugin: Parallax Continued scatter instances smaller than this (meters) are left out (grass)
        [Persistent] public float parallaxMinScatterSize = 1f;

        // D3D11 native plugin: Parallax Continued scatter types drawn closer than this (meters) are left out (ground clutter)
        [Persistent] public float parallaxMinScatterRange = 1000f;

        // D3D11 native plugin: Parallax Continued scatters farther than this from the camera are left out (meters)
        [Persistent] public float parallaxMaxDistance = 7500f;

        [Persistent] public KeyCode guiModifierKey1 = KeyCode.LeftControl;
        [Persistent] public KeyCode guiModifierKey2 = KeyCode.LeftAlt;
        [Persistent] public KeyCode guiKey = KeyCode.R;

        public static Settings Load()
        {
            foreach (UrlDir.UrlConfig url in GameDatabase.Instance.GetConfigs("KSPRaytracing_config"))
            {
                var settings = new Settings();
                ConfigNode.LoadObjectFromConfig(settings, url.config);
                return settings;
            }

            return new Settings();
        }
    }
}
