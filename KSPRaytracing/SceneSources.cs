using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // Which of KSP's renderers go into the ray tracing world, shared by both backends (RaytracingScene for Unity's DXR
    // API, NativeScene for the native plugin): layers, IVA internals, terrain range, apparent pixel size, usable meshes
    // and invisible helpers. Uses RaytracingScene's settings (MinPixelSize, IncludeInternals).
    public static class SceneSources
    {
        public const int InternalSpaceLayer = 20, IVAKerbalsLayer = 16, EVALayer = 17, PartsLayer = 0, PhysicalObjectsLayer = 19, LocalSceneryLayer = 15;

        // Per-renderer facts that don't change from scan to scan, so a scan only does a few cheap native calls per renderer
        class SourceInfo
        {
            public bool isTerrain, isSkinned;
            public PQ quad; // terrain
            public MeshFilter filter;

            public InternalSpace internalSpaceChecked;
            public bool isInternal;

            public Mesh classifiedMesh;
            public bool classified, usable;

            // Terrain quads: the material last checked for Parallax's hiding shader, and the result
            public Material checkedMaterial;
            public bool hidden;
        }

        // Parallax hides a quad near the vessel (its subdivided copy, a child, is drawn instead) by swapping the quad's
        // material to this shader, without disabling its renderer
        const string ParallaxHiddenShader = "Custom/DiscardAll";

        const float MaxSceneryExtent = 50000f; // half of 100 km

        static readonly Dictionary<Renderer, SourceInfo> sourceInfos = new Dictionary<Renderer, SourceInfo>();
        static int scansSincePrune = 0;

        // Per-scan camera info for the pixel size test
        static Vector3 scanCameraPos;
        static float scanPixelsPerRadian;

        public static void BeginScan(Camera camera)
        {
            scanCameraPos = camera.transform.position;
            scanPixelsPerRadian = camera.pixelHeight / (2f * Mathf.Tan(0.5f * camera.fieldOfView * Mathf.Deg2Rad));
        }

        public static void Clear()
        {
            sourceInfos.Clear();
        }

        static SourceInfo GetSourceInfo(Renderer renderer)
        {
            if (!sourceInfos.TryGetValue(renderer, out SourceInfo info))
            {
                info = new SourceInfo
                {
                    quad = renderer.GetComponent<PQ>(),
                    isSkinned = renderer is SkinnedMeshRenderer,
                };

                if (!info.isSkinned)
                    info.filter = renderer.GetComponent<MeshFilter>();

                // Parallax's subdivided copy of a quad near the vessel is a child of the quad (same name, its own finer
                // mesh, no PQ): terrain too (one sided, terrain range), without the quad's edge stitching
                Transform parent = renderer.transform.parent;
                info.isTerrain = info.quad != null || (parent != null && parent.GetComponent<PQ>() != null);
                sourceInfos[renderer] = info;
            }

            return info;
        }

        public static bool IsTerrain(Renderer renderer) => GetSourceInfo(renderer).isTerrain;

        // The terrain quad of a renderer, null for other renderers
        public static PQ GetQuad(Renderer renderer) => GetSourceInfo(renderer).quad;

        public static void PruneSourceInfos()
        {
            if (++scansSincePrune < 10) return;
            scansSincePrune = 0;

            foreach (var key in sourceInfos.Keys.Where(k => k == null).ToList())
                sourceInfos.Remove(key);
        }

        // alreadyIncluded: the renderer is in the current scene, it's only dropped below half the minimum pixel size, to
        // avoid rebuilds when hovering around the threshold
        public static bool IsValidSource(Renderer renderer, int layerMask, float terrainDistance, bool alreadyIncluded)
        {
            if (renderer == null || !renderer.enabled) return false;

            var gameObject = renderer.gameObject;
            if (!gameObject.activeInHierarchy) return false;

            var info = GetSourceInfo(renderer);
            int layer = gameObject.layer;

            bool isInternal = false;
            if (RaytracingScene.IncludeInternals && (layer == InternalSpaceLayer || layer == IVAKerbalsLayer) && FlightGlobals.ActiveVessel != null)
            {
                if (info.internalSpaceChecked != InternalSpace.Instance)
                {
                    info.internalSpaceChecked = InternalSpace.Instance;
                    info.isInternal = IsInternalSpaceObject(renderer);
                }
                isInternal = info.isInternal;
            }

            if (!isInternal && (layerMask & (1 << layer)) == 0) return false;

            // Screen-space helpers (EVE's raymarched cloud quad) have NaN bounds: never real geometry
            Bounds bounds = renderer.bounds;
            if (!IsFinite(bounds.center) || !IsFinite(bounds.extents)) return false;

            // Planet sized meshes that aren't terrain: atmosphere shells, cloud layers, ocean spheres (Scatterer's sky
            // sphere is 1359 km across), never shadow casters
            if (!info.isTerrain && bounds.extents.sqrMagnitude > MaxSceneryExtent * MaxSceneryExtent)
                return false;

            float minPixelSize = RaytracingScene.MinPixelSize;

            if (info.isTerrain)
            {
                // Only terrain quads that can matter for rays of the configured length
                if (bounds.SqrDistance(scanCameraPos) > terrainDistance * terrainDistance) return false;

                // Swapped by Parallax back and forth as the vessel moves: checked every scan, cached per material
                Material material = renderer.sharedMaterial;
                if (!ReferenceEquals(material, info.checkedMaterial))
                {
                    info.checkedMaterial = material;
                    info.hidden = material != null && material.shader != null && material.shader.name == ParallaxHiddenShader;
                }
                if (info.hidden) return false;
            }
            else if (minPixelSize > 0f && !isInternal &&
                     ProjectedPixelSize(bounds) < (alreadyIncluded ? 0.5f * minPixelSize : minPixelSize))
            {
                return false;
            }

            Mesh mesh = info.isSkinned ? ((SkinnedMeshRenderer)renderer).sharedMesh : info.filter != null ? info.filter.sharedMesh : null;

            if (!info.classified || mesh != info.classifiedMesh)
            {
                info.classified = true;
                info.classifiedMesh = mesh;
                info.usable = IsUsableMesh(mesh, info.isSkinned) && (info.isTerrain || (IsVisibleGeometry(renderer) && !IsLowerLod(renderer)));
            }

            return info.usable;
        }

        static bool IsUsableMesh(Mesh mesh, bool skinned)
        {
            if (mesh == null || mesh.vertexCount == 0 || mesh.subMeshCount == 0) return false;

            // Skinned proxies are copies of the source mesh with the pose written in (see RaytracingScene.CreateProxy)
            if (skinned && !mesh.isReadable) return false;

            for (int i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetTopology(i) != MeshTopology.Triangles) return false;

            return true;
        }

        // Lots of real geometry doesn't cast shadowmap shadows (e.g. the launchpad slab and roads),
        // so filter out invisible helpers explicitly instead of relying on shadowCastingMode
        static bool IsVisibleGeometry(Renderer renderer)
        {
            var materials = renderer.sharedMaterials;
            if (materials == null || materials.Length == 0) return false;

            foreach (var material in materials)
            {
                if (material == null || material.shader == null) continue;

                string shaderName = material.shader.name;

                // Dummy quad attached to cameras by the Deferred mod's ForwardRenderingCompatibility, and depth masks hiding water/air in parts
                if (shaderName == "Deferred/DummyForwardShader" || shaderName.Contains("DepthMask") || shaderName.Contains("Depth Mask"))
                    return false;

                // Effects that also opt out of shadows: anything drawn after opaque and alpha test geometry (glows, plumes,
                // decals, Scatterer's sky sphere at 2900...)
                if (renderer.shadowCastingMode == ShadowCastingMode.Off && material.renderQueue > (int)RenderQueue.GeometryLast)
                    return false;
            }

            return true;
        }

        // Renderers of a LODGroup's less detailed levels: Unity keeps them enabled and only skips them when drawing, so
        // they would duplicate the most detailed level (LOD0), the only one traced
        static bool IsLowerLod(Renderer renderer)
        {
            LODGroup group = renderer.GetComponentInParent<LODGroup>();
            if (group == null) return false;

            LOD[] lods = group.GetLODs();
            if (lods.Length == 0 || lods[0].renderers == null) return false;
            return System.Array.IndexOf(lods[0].renderers, renderer) < 0;
        }

        static bool IsFinite(Vector3 v) => !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) &&
                                           !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);

        public static bool IsInternalSpaceObject(Renderer renderer)
        {
            int layer = renderer.gameObject.layer;
            return (layer == InternalSpaceLayer || layer == IVAKerbalsLayer) &&
                   InternalSpace.Instance != null && renderer.transform.IsChildOf(InternalSpace.Instance.transform);
        }

        static float ProjectedPixelSize(Bounds bounds)
        {
            float radius = bounds.extents.magnitude;
            float distance = Mathf.Max(Vector3.Distance(scanCameraPos, bounds.center), 1e-3f);
            return 2f * radius / distance * scanPixelsPerRadian;
        }

        public static Mesh GetSourceMesh(Renderer renderer, out MeshFilter filter)
        {
            filter = null;

            if (renderer is SkinnedMeshRenderer skinned)
                return skinned.sharedMesh;

            filter = renderer.GetComponent<MeshFilter>();
            return filter != null ? filter.sharedMesh : null;
        }

        // Category bits of RaytracingScene's instance masks (Mask* constants)
        public static uint CategoryMask(bool isInternal, bool isTerrain, bool isSkinned, int layer)
        {
            if (isInternal) return RaytracingScene.MaskIVA;
            if (isTerrain) return RaytracingScene.MaskTerrain;
            if (isSkinned) return RaytracingScene.MaskSkinned;
            if (layer == EVALayer) return RaytracingScene.MaskKerbals;
            if (layer == PartsLayer || layer == PhysicalObjectsLayer) return RaytracingScene.MaskParts;
            if (layer == LocalSceneryLayer) return RaytracingScene.MaskScenery;
            return RaytracingScene.MaskOther;
        }

        // Signature of a mesh's geometry, detects meshes rebuilt in place (same Mesh object, new vertex/index buffers),
        // e.g. fairings when deployed, terrain quads
        public struct MeshSignature
        {
            public int vertexCount, subMeshCount;
            public long indexCount;
            public Bounds bounds;

            public static MeshSignature From(Mesh mesh)
            {
                return new MeshSignature
                {
                    vertexCount = mesh.vertexCount,
                    subMeshCount = mesh.subMeshCount,
                    indexCount = TotalIndexCount(mesh),
                    bounds = mesh.bounds
                };
            }

            public bool Matches(Mesh mesh)
            {
                return mesh.vertexCount == vertexCount && mesh.subMeshCount == subMeshCount && mesh.bounds == bounds
                    && TotalIndexCount(mesh) == indexCount;
            }

            static long TotalIndexCount(Mesh mesh)
            {
                long count = 0;
                for (int i = 0; i < mesh.subMeshCount; i++) count += (long)mesh.GetIndexCount(i);
                return count;
            }
        }
    }
}
