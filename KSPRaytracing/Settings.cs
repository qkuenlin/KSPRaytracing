using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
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
        [Persistent] public bool ivaShadows = true; // ray traced shadows in the IVA view (native mode)
        [Persistent] public bool includeSkinned = false;
        [Persistent] public int skinnedRefreshFrames = 0;

        [Persistent] public bool warnWithoutDeferred = true;

        // D3D11 native plugin: D3D12 debug layer messages in KSP.log (slow, needs the Windows "Graphics Tools" feature)
        [Persistent] public bool nativeDebugLayer = false;

        // D3D11 native plugin: skinned meshes (kerbals, flags, launch clamp hoses), skinned on the GPU every frame
        [Persistent] public bool nativeIncludeSkinned = true;

        // D3D11 native plugin, in the VAB and the SPH (crowds of kerbals): skinned poses updated per frame, in turn
        // (0: no skinned meshes in the editors)
        [Persistent] public int editorSkinnedPerFrame = 2;

        // D3D11 native plugin: skinned BLASes refit every frame (false: fully rebuilt every frame, slower)
        [Persistent] public bool nativeSkinnedRefit = true;
        [Persistent] public float sunSizeScale = 1f;
        [Persistent] public int shadowSamples = 4;
        [Persistent] public bool shadowDenoiser = true;
        [Persistent] public string shadowlessMeshes = "";
        [Persistent] public string glassMaterials = "model_sph_interior, model_vab_interior";
        // RT glass reflections: transparent materials of these shaders are glass (NativeScene.GlassShaders)
        [Persistent] public string glassShaders = "KSP/Alpha/Translucent Specular, KSP/Alpha/Translucent, Standard (Specular setup), Standard, " +
                                                  "Legacy Shaders/Transparent/Diffuse, Legacy Shaders/Transparent/Specular";
        [Persistent] public bool rtgi = false; // native: every mesh with its UVs, normals and material (ray traced GI)
        [Persistent] public float sigmaPlaneDistanceSensitivity = 0.02f;
        [Persistent] public int sigmaMaxStabilizedFrames = 7;
        [Persistent] public float sigmaDisocclusionThreshold = 0.01f;

        // D3D11 native plugin: Parallax Continued scatter instances smaller than this (meters) are left out (grass)
        [Persistent] public float parallaxMinScatterSize = 1f;

        // D3D11 native plugin: Parallax Continued scatter types drawn closer than this (meters) are left out (ground clutter)
        [Persistent] public float parallaxMinScatterRange = 1000f;

        // D3D11 native plugin: Parallax Continued scatters farther than this from the camera are left out (meters)
        [Persistent] public float parallaxMaxDistance = 7500f;

        // D3D11 native plugin: Parallax ground clutter (grass, ferns, flowers) within this distance of the camera (meters, 0 = none)
        [Persistent] public float parallaxClutterDistance = 200f;

        // D3D11 native plugin: Parallax ground clutter instances at most
        [Persistent] public int parallaxMaxClutterInstances = 100000;

        [Persistent] public KeyCode guiModifierKey1 = KeyCode.LeftControl;
        [Persistent] public KeyCode guiModifierKey2 = KeyCode.LeftAlt;
        [Persistent] public KeyCode guiKey = KeyCode.R;

        // The cfg file the settings came from, for Save
        string path;

        public static Settings Load()
        {
            foreach (UrlDir.UrlConfig url in GameDatabase.Instance.GetConfigs("KSPRaytracing_config"))
            {
                var settings = new Settings { path = url.parent?.fullPath };
                ConfigNode.LoadObjectFromConfig(settings, url.config);
                return settings;
            }

            return new Settings();
        }

        // Writes these values into the cfg file, keeping its comments and layout: existing "key = value" lines are
        // updated, missing keys are added before the node's closing brace. Returns false (logged) on failure.
        public bool Save(Dictionary<string, string> values)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Debug.LogWarning($"[KSPRaytracing] Settings file not found ({path}), not saved");
                return false;
            }

            try
            {
                string text = File.ReadAllText(path);
                string newline = text.Contains("\r\n") ? "\r\n" : "\n";

                foreach (var kv in values)
                {
                    var line = new Regex(@"^([ \t]*)" + Regex.Escape(kv.Key) + @"[ \t]*=.*?(\r?)$", RegexOptions.Multiline);
                    if (line.IsMatch(text))
                    {
                        text = line.Replace(text, m => m.Groups[1].Value + kv.Key + " = " + kv.Value + m.Groups[2].Value, 1);
                    }
                    else
                    {
                        int end = text.LastIndexOf('}');
                        if (end < 0) continue;
                        text = text.Substring(0, end) + "\t" + kv.Key + " = " + kv.Value + newline + text.Substring(end);
                    }
                }

                File.WriteAllText(path, text);
                Debug.Log($"[KSPRaytracing] Settings saved to {path}");
                return true;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[KSPRaytracing] Saving settings to {path} failed: {e.Message}");
                return false;
            }
        }
    }
}
