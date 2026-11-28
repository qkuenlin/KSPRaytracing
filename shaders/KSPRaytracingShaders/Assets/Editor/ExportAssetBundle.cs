using System.IO;
using System.Linq;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace KSPRaytracing
{
    // Assets > Build KSPRaytracing shaders
    // Builds every asset under Assets/Shaders into the "raytracingshaders" bundle, writes it to the repo's
    // GameData/KSPRaytracing/Shaders, and copies it into the KSP install from KSPDir.props if present.
    public static class ExportAssetBundle
    {
        const string BundleName = "raytracingshaders";
        const string ShadersFolder = "Assets/Shaders";

        [MenuItem("Assets/Build KSPRaytracing shaders")]
        static void Build()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", ".."));
            string outDir = Path.Combine(repoRoot, "GameData", "KSPRaytracing", "Shaders");
            Directory.CreateDirectory(outDir);

            var assets = AssetDatabase.FindAssets("", new[] { ShadersFolder })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => !AssetDatabase.IsValidFolder(path))
                .ToArray();

            var build = new AssetBundleBuild { assetBundleName = BundleName, assetNames = assets };

            BuildPipeline.BuildAssetBundles(outDir, new[] { build },
                BuildAssetBundleOptions.DeterministicAssetBundle | BuildAssetBundleOptions.ForceRebuildAssetBundle,
                BuildTarget.StandaloneWindows64);

            // Only the bundle itself is needed
            foreach (string file in Directory.GetFiles(outDir).Where(f => f.EndsWith(".manifest") || Path.GetFileName(f) == "Shaders"))
                File.Delete(file);

            string bundlePath = Path.Combine(outDir, BundleName);
            Debug.Log($"[KSPRaytracing] Built {assets.Length} assets into {bundlePath}");

            string kspDir = ReadKSPDir(Path.Combine(repoRoot, "KSPDir.props"));
            if (!string.IsNullOrEmpty(kspDir))
            {
                string kspShaders = Path.Combine(kspDir, "GameData", "KSPRaytracing", "Shaders");
                Directory.CreateDirectory(kspShaders);
                File.Copy(bundlePath, Path.Combine(kspShaders, BundleName), true);
                Debug.Log($"[KSPRaytracing] Copied the bundle to {kspShaders}");
            }
        }

        static string ReadKSPDir(string propsPath)
        {
            if (!File.Exists(propsPath)) return null;

            var element = XDocument.Load(propsPath).Descendants().FirstOrDefault(e => e.Name.LocalName == "KSPDir");
            return element?.Value.Trim();
        }
    }
}
