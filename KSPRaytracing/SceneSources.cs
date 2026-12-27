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
        const int UILayer = 5, UIAdditionalLayer = 25;
        public const int WaterLayer = 4; // the oceans' PQS quads

        // Per-renderer facts that don't change from scan to scan, so a scan only does a few cheap native calls per renderer
        class SourceInfo
        {
            public bool isTerrain, isSkinned;
            public PQ quad; // terrain
            public MeshFilter filter;

            public InternalSpace internalSpaceChecked;
            public bool isInternal;

            public bool partChecked;
            public Part part; // the part the renderer belongs to, if any

            public Mesh classifiedMesh;
            public bool classified, usable;
            public Helper helper;
            public Part maskedPart;       // Helper.DepthMask: the part whose mouth it closes
            public Renderer overlaidBase; // Helper.Overlay: the renderer it's a layer of

            // Terrain quads: the material last checked for Parallax's hiding shader, and the result
            public Material checkedMaterial;
            public bool hidden;
        }

        // Parallax hides a quad near the vessel (its subdivided copy, a child, is drawn instead) by swapping the quad's
        // material to this shader, without disabling its renderer
        const string ParallaxHiddenShader = "Custom/DiscardAll";

        const float MaxSceneryExtent = 50000f; // half of 100 km

        // Scenery that only looks solid and casts no shadow: glass drawn with opaque shaders (the VAB's windows, the SPH's
        // glass walls and roof). Entries "name" (a renderer's object or its mesh) or "mesh:submesh". Settings.shadowlessMeshes.
        static readonly HashSet<string> shadowlessNames = new HashSet<string>();
        static readonly Dictionary<string, HashSet<int>> shadowlessSubmeshes = new Dictionary<string, HashSet<int>>();

        public static void SetShadowlessMeshes(string list)
        {
            shadowlessNames.Clear();
            shadowlessSubmeshes.Clear();
            sourceInfos.Clear(); // classified again
            if (string.IsNullOrEmpty(list)) return;

            foreach (string raw in list.Split(','))
            {
                string entry = raw.Trim();
                if (entry.Length == 0) continue;

                int colon = entry.LastIndexOf(':');
                if (colon > 0 && int.TryParse(entry.Substring(colon + 1), out int submesh))
                {
                    string mesh = entry.Substring(0, colon).Trim();
                    if (!shadowlessSubmeshes.TryGetValue(mesh, out var set)) shadowlessSubmeshes[mesh] = set = new HashSet<int>();
                    set.Add(submesh);
                }
                else
                {
                    shadowlessNames.Add(entry);
                }
            }
        }

        // Submeshes of this mesh casting no shadow, null if none
        public static HashSet<int> ShadowlessSubmeshes(Mesh mesh) =>
            mesh != null && shadowlessSubmeshes.TryGetValue(mesh.name, out var set) ? set : null;

        // Blended over what is behind it, but drawn with the opaque geometry (a mod's choice of queue: Procedural Tiled
        // Heatshields' soot streaks and glow, layers over its tiles): a transparent shader, whatever the material's queue
        public static bool IsBlendedOverlay(Material material)
        {
            if (material == null) return false;
            Shader shader = material.shader;
            if (shader == null) return false;
            if (!transparentShaders.TryGetValue(shader, out bool transparent))
                transparentShaders[shader] = transparent = shader.renderQueue >= (int)RenderQueue.Transparent;
            return transparent && material.renderQueue <= (int)RenderQueue.GeometryLast;
        }

        static readonly Dictionary<Shader, bool> transparentShaders = new Dictionary<Shader, bool>();

        static bool IsShadowlessRenderer(Renderer renderer)
        {
            if (shadowlessNames.Count == 0) return false;
            int layer = renderer.gameObject.layer;
            if (layer != LocalSceneryLayer && layer != IVAKerbalsLayer) return false; // scenery and editor props only

            if (shadowlessNames.Contains(renderer.gameObject.name)) return true;
            Mesh mesh = GetSourceMesh(renderer, out _);
            return mesh != null && shadowlessNames.Contains(mesh.name);
        }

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

        // Renderers the rays don't hit, but that change what they see (native only: Helpers.hlsli, Overlays.hlsli)
        public enum Helper
        {
            None,
            DepthMask, // closes a part's mouth in the depth buffer (ReStock's intakes, engines): what pokes inside is hidden
            Overlay,   // a layer blended over another renderer (Procedural Tiled Heatshields' soot streaks over its tiles)
        }

        // Of a renderer that passed IsValidSource
        public static Helper HelperOf(Renderer renderer) => GetSourceInfo(renderer).helper;
        public static Part MaskedPart(Renderer renderer) => GetSourceInfo(renderer).maskedPart;
        public static Renderer OverlaidBase(Renderer renderer) => GetSourceInfo(renderer).overlaidBase;

        static Helper FindHelper(Renderer renderer, SourceInfo info)
        {
            info.maskedPart = null;
            info.overlaidBase = null;
            Material[] materials = renderer.sharedMaterials;
            if (info.isTerrain || info.isSkinned || materials.Length == 0 || materials[0] == null || materials[0].shader == null) return Helper.None;

            if (IsDepthMaskShader(materials[0].shader.name))
            {
                // Drawn after its part and before the others (ReStock moves the part's queues below its mask's). The other
                // depth masks (before everything, against water) hide nothing the rays should miss
                Part part = renderer.GetComponentInParent<Part>();
                if (part == null) return Helper.None;
                foreach (Renderer other in part.FindModelComponents<Renderer>())
                {
                    if (other == null || other == renderer || other.sharedMaterial == null || other.sharedMaterial.renderQueue >= materials[0].renderQueue) continue;
                    info.maskedPart = part;
                    return Helper.DepthMask;
                }
                return Helper.None;
            }

            if (System.Array.TrueForAll(materials, IsBlendedOverlay) && renderer.transform.parent != null)
            {
                info.overlaidBase = renderer.transform.parent.GetComponentInParent<Renderer>();
                if (info.overlaidBase != null) return Helper.Overlay;
            }
            return Helper.None;
        }

        static bool IsDepthMaskShader(string shaderName) => shaderName.Contains("DepthMask") || shaderName.Contains("Depth Mask");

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
        // ignoreSize: no apparent size filter (members of a static batch, see NativeScene.ProcessStaticBatches)
        // IVA view: the outside models of the active vessel's parts with an interior are left out, the interior (traced in
        // the world, see NativeScene.TryGetTransform) shades itself, its windows let the sun in. Set by KSPRaytracing.
        static bool hideIvaShells;
        public static bool HideIvaShells
        {
            get => hideIvaShells;
            set
            {
                if (value == hideIvaShells) return;
                hideIvaShells = value;
                SceneRenderers.RequestScan(0);
            }
        }

        static bool IsIvaShell(Renderer renderer, SourceInfo info)
        {
            if (!hideIvaShells || renderer.gameObject.layer != PartsLayer) return false;
            if (!info.partChecked)
            {
                info.partChecked = true;
                info.part = renderer.GetComponentInParent<Part>();
            }
            Part part = info.part;
            return part != null && part.internalModel != null && part.vessel != null && part.vessel == FlightGlobals.ActiveVessel;
        }

        // The layer a renderer is traced as: in editors, the part held by the mouse (and what's attached to it) is moved
        // off the parts layer so the attach raycasts ignore it, it stays a part
        public static int EffectiveLayer(Renderer renderer)
        {
            int layer = renderer.gameObject.layer;
            if (layer == PartsLayer || !HighLogic.LoadedSceneIsEditor) return layer;
            Part held = EditorLogic.SelectedPart;
            if (held != null && renderer.transform.IsChildOf(held.transform)) return PartsLayer;

            // Parts left detached in the editor aren't on the parts layer either: any part's renderer is a part, except
            // the part list icons (UI layers)
            if (layer == UILayer || layer == UIAdditionalLayer) return layer;
            var info = GetSourceInfo(renderer);
            if (!info.partChecked)
            {
                info.partChecked = true;
                info.part = renderer.GetComponentInParent<Part>();
            }
            return info.part != null ? PartsLayer : layer;
        }

        // helpers: the helpers (HelperOf) are valid too
        public static bool IsValidSource(Renderer renderer, int layerMask, float terrainDistance, bool alreadyIncluded, bool ignoreSize = false,
                                         bool helpers = false)
        {
            if (renderer == null || !renderer.enabled) return false;

            var gameObject = renderer.gameObject;
            if (!gameObject.activeInHierarchy) return false;

            var info = GetSourceInfo(renderer);
            int layer = EffectiveLayer(renderer);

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
            if (IsIvaShell(renderer, info)) return false;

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
            else if (minPixelSize > 0f && !isInternal && !ignoreSize &&
                     ProjectedPixelSize(bounds) < (alreadyIncluded ? 0.5f * minPixelSize : minPixelSize))
            {
                return false;
            }

            Mesh mesh = info.isSkinned ? ((SkinnedMeshRenderer)renderer).sharedMesh : info.filter != null ? info.filter.sharedMesh : null;

            if (!info.classified || mesh != info.classifiedMesh)
            {
                // Not remembered for an empty mesh, it may be filled later (BurstPQS makes its terrain quads empty)
                info.classified = mesh == null || mesh.vertexCount > 0;
                info.classifiedMesh = mesh;
                bool usableMesh = IsUsableMesh(mesh, info.isSkinned);
                info.helper = usableMesh ? FindHelper(renderer, info) : Helper.None;
                info.usable = usableMesh && (info.isTerrain || info.helper != Helper.None || (IsVisibleGeometry(renderer) && !IsLowerLod(renderer)));
            }

            return info.usable && (helpers || info.helper == Helper.None);
        }

        // Diagnostics (scene renderers check): the first filter of IsValidSource rejecting a renderer, null if it's valid.
        // Keep in sync with IsValidSource.
        public static string RejectionReason(Renderer renderer, int layerMask, float terrainDistance)
        {
            if (renderer == null) return "destroyed";
            if (!renderer.enabled) return "renderer disabled";
            if (!renderer.gameObject.activeInHierarchy) return "inactive";

            var info = GetSourceInfo(renderer);
            int layer = EffectiveLayer(renderer);
            bool isInternal = RaytracingScene.IncludeInternals && (layer == InternalSpaceLayer || layer == IVAKerbalsLayer) &&
                              FlightGlobals.ActiveVessel != null && IsInternalSpaceObject(renderer);
            if (!isInternal && (layerMask & (1 << layer)) == 0) return $"layer {layer} not traced";
            if (IsIvaShell(renderer, info)) return "part shell around the IVA";

            Bounds bounds = renderer.bounds;
            if (!IsFinite(bounds.center) || !IsFinite(bounds.extents)) return "non-finite bounds";
            if (!info.isTerrain && bounds.extents.sqrMagnitude > MaxSceneryExtent * MaxSceneryExtent) return "planet sized";

            float minPixelSize = RaytracingScene.MinPixelSize;
            if (info.isTerrain)
            {
                if (bounds.SqrDistance(scanCameraPos) > terrainDistance * terrainDistance) return "terrain out of range";
            }
            else if (minPixelSize > 0f && !isInternal && !renderer.isPartOfStaticBatch && ProjectedPixelSize(bounds) < minPixelSize)
            {
                return "too small on screen";
            }

            Mesh mesh = info.isSkinned ? ((SkinnedMeshRenderer)renderer).sharedMesh : info.filter != null ? info.filter.sharedMesh : null;
            if (mesh == null) return "no mesh";
            if (mesh.vertexCount == 0 || mesh.subMeshCount == 0) return "empty mesh";
            if (info.isSkinned && !mesh.isReadable) return "skinned, mesh not readable";
            for (int i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetTopology(i) != MeshTopology.Triangles) return "not triangles";
            if (!info.isTerrain && IsLowerLod(renderer)) return "lower LOD";
            if (!info.isTerrain && IsShadowlessRenderer(renderer)) return "shadowless mesh (settings)";
            if (!info.isTerrain && !IsVisibleGeometry(renderer)) return "invisible helper (shader or shadowless effect)";
            if (info.isTerrain && info.hidden) return "terrain hidden by Parallax";

            return null;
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

            if (IsShadowlessRenderer(renderer)) return false;

            // Nothing but blended layers (with some, only their submeshes are left out: NativeScene.ProcessRenderer)
            if (System.Array.TrueForAll(materials, IsBlendedOverlay)) return false;

            foreach (var material in materials)
            {
                if (material == null || material.shader == null) continue;

                string shaderName = material.shader.name;

                // Dummy quad attached to cameras by the Deferred mod's ForwardRenderingCompatibility, and depth masks hiding water/air in parts
                if (shaderName == "Deferred/DummyForwardShader" || IsDepthMaskShader(shaderName))
                    return false;

                // Invisible planes that only show the shadows falling on them (the VAB floor's ShadowPlane, just above the
                // floor): never occluders, they shadowed everything under them
                if (shaderName.Contains("Invisible Shadow Receiver") || shaderName.Contains("InvisibleShadowReceiver"))
                    return false;

                // Effects that also opt out of shadows: anything drawn after opaque and alpha test geometry (glows, plumes,
                // decals, Scatterer's sky sphere at 2900...)
                if (renderer.shadowCastingMode == ShadowCastingMode.Off && material.renderQueue > (int)RenderQueue.GeometryLast)
                    return false;

                // Transparent queue, whatever the renderer's shadow setting: additive glows and light pools (the VAB's
                // floodlight floor quads are "shadows On" with Particles/Additive), glass; Unity casts no sun shadows from them
                if (material.renderQueue >= (int)RenderQueue.Transparent)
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
            if (isTerrain) return layer == WaterLayer ? RaytracingScene.MaskWater : RaytracingScene.MaskTerrain;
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
