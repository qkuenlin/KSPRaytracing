using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // The ray tracing world, shared by every camera using ray traced effects, built on Unity 2019.4's experimental API.
    //
    // Constraints of that API, and how they are handled here:
    // - The acceleration structure keeps raw pointers to the renderers and meshes added to it and crashes natively when KSP
    //   destroys or rebuilds them (decoupling, explosions, fairings...). KSP's renderers are never added directly: each one
    //   gets a hidden proxy (own GameObject, own copy of the mesh) that is only destroyed once no structure that may still be
    //   in use on the GPU references it.
    // - Automatic management picks up every renderer (particles, skinned meshes...) and crashes on some: manual management.
    // - There is no RemoveInstance: proxies whose source dies are collapsed to zero scale right away (a cheap transform
    //   update), and the structure is recreated at most every RebuildInterval frames when the set of instances changed.
    // - Renderers and meshes created during a frame are silently ignored by AddInstance on that frame: rebuilds that create
    //   proxies are followed by another one on the next frame.
    // - A mesh's bottom level structure is built once and never re-read, even if the mesh is edited in place.
    // - DynamicGeometry is "not implemented yet": skinned meshes get their pose computed on the CPU into a new proxy mesh.
    //
    // IVA internals (cockpit meshes, layer 20, and seated kerbals, layer 16) live in KSP's separate internal space:
    // their proxies are placed in the world with InternalSpace.InternalToWorld.
    public static class RaytracingScene
    {
        // ------------------------------------------------------------------------------------------------------------
        // Settings

        // Objects whose bounding sphere covers fewer pixels than this (diameter, at the current camera) are left out.
        // Objects already in the scene are only dropped below half of it, to avoid rebuilds when hovering around the threshold.
        public static float MinPixelSize = 2f;

        // Include the active vessel's IVA (cockpit meshes and seated kerbals), mapped from internal space to the world
        public static bool IncludeInternals = true;

        // Skinned meshes (kerbals, flags, launch clamp hoses). Off by default: every pose refresh creates new meshes and
        // structures, and the GPU memory allocations behind them are expensive on the render thread.
        // Changes are picked up at the next scan.
        public static bool IncludeSkinned = false;

        // Skinned proxies get a new pose every N frames: posed meshes prepared on an earlier frame are swapped in and a new
        // (small, skinned-only) structure is built. Swapping meshes inside a structure still in use crashed in the AMD driver,
        // so meshes are only ever swapped into a new structure. 0 = only refresh poses when the scene is rebuilt anyway.
        public static int SkinnedRefreshFrames = 0;

        // What the 8 instance mask bits encode. Without closest-hit shaders (2019.4 only gets those from material passes),
        // the mask is the only per-instance information a ray can recover (one masked ray per bit, see DebugRayGen).
        // Shadow rays use 0xFF so every instance occludes in both modes.
        public enum InstanceMaskMode { Categories, InstanceIds }

        public static InstanceMaskMode MaskMode
        {
            get => maskMode;
            set { if (value != maskMode) { maskMode = value; maskModeChanged = true; } }
        }

        // Category bits, keep in sync with RTWorldDebug.shader
        public const uint MaskTerrain = 1 << 0, MaskParts = 1 << 1, MaskKerbals = 1 << 2, MaskIVA = 1 << 3,
                          MaskScenery = 1 << 4, MaskOther = 1 << 5, MaskSkinned = 1 << 6;

        // ------------------------------------------------------------------------------------------------------------
        // Structures

        // Everything static (parts, scenery, terrain), rebuilt only when the scene changes, and a small one with only the
        // skinned proxies, rebuilt on every pose refresh. Rays test both. DynamicStructure is null without skinned proxies.
        public static RayTracingAccelerationStructure AccelerationStructure { get; private set; }
        public static RayTracingAccelerationStructure DynamicStructure { get; private set; }

        const int RebuildInterval = 30;          // frames between scans of the scene for new/changed objects
        const int SkinnedRebakeInterval = 120;   // when SkinnedRefreshFrames == 0
        const int DisposalDelayFrames = 5;       // frames in flight that may still use a replaced structure or mesh
        const int MaxRetiredMeshes = 600;        // forces a rebuild so replaced skinned meshes can be freed

        const int InternalSpaceLayer = 20, IVAKerbalsLayer = 16, EVALayer = 17, PartsLayer = 0, PhysicalObjectsLayer = 19, LocalSceneryLayer = 15;

        static InstanceMaskMode maskMode = InstanceMaskMode.Categories;
        static bool maskModeChanged = false;

        class Proxy
        {
            public Renderer source;
            public MeshFilter sourceFilter;      // null for skinned sources
            public Mesh sourceMesh;
            public MeshSignature signature;
            public bool isTerrain, isSkinned, isInternal;
            public int layer;
            public int sourceInstanceId;
            public bool collapsed;

            public GameObject gameObject;
            public MeshFilter filter;
            public MeshRenderer renderer;
            public Mesh mesh;
            public bool ownsMesh;
            public Mesh pendingMesh;             // next skinned pose, swapped in on a later frame
            public int retiredFrame = -1;
        }

        // Detects meshes rebuilt in place (same Mesh object, new vertex/index buffers), e.g. fairings when deployed
        struct MeshSignature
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

        // Per-renderer facts that don't change from scan to scan, so a scan only does a few cheap native calls per renderer
        class SourceInfo
        {
            public bool isTerrain, isSkinned;
            public MeshFilter filter;

            public InternalSpace internalSpaceChecked;
            public bool isInternal;

            public Mesh classifiedMesh;
            public bool classified, usable;
        }

        static readonly Dictionary<Renderer, Proxy> activeProxies = new Dictionary<Renderer, Proxy>();
        static readonly List<Proxy> retiredProxies = new List<Proxy>();
        static readonly HashSet<Renderer> proxyRenderers = new HashSet<Renderer>();
        static readonly Dictionary<Renderer, SourceInfo> sourceInfos = new Dictionary<Renderer, SourceInfo>();

        static readonly Queue<KeyValuePair<int, RayTracingAccelerationStructure>> pendingDisposal = new Queue<KeyValuePair<int, RayTracingAccelerationStructure>>();
        static readonly List<KeyValuePair<int, Mesh>> retiredMeshes = new List<KeyValuePair<int, Mesh>>();

        static GameObject proxyRoot;
        static Material proxyMaterial;
        static readonly Dictionary<int, Material[]> proxyMaterialArrays = new Dictionary<int, Material[]>();
        static readonly Dictionary<int, bool[]> trueArrays = new Dictionary<int, bool[]>(), falseArrays = new Dictionary<int, bool[]>();

        static Mesh bakeScratchMesh;
        static readonly List<Vector3> poseVertices = new List<Vector3>();
        static readonly List<Vector3> skinSourceVertices = new List<Vector3>();

        static int users = 0;
        static int lastUpdateFrame = -1, lastBuildFrame = -1, lastScanFrame = -1000, lastRecreateFrame = -1000;
        static int lastStructureFrame = -1000, lastSkinnedRefreshFrame = -1000, warmupRebuildFrame = -1;
        static int scansSincePrune = 0;
        static bool lastUpdateResult = false;

        // Per-scan camera info for the pixel size test
        static Vector3 scanCameraPos;
        static float scanPixelsPerRadian;

        // Logging
        const int LogInterval = 300;
        const float SlowUpdateLogThresholdMs = 4f;
        static int lastLogFrame = -1000, lastSlowLogFrame = -1000;
        static readonly System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();

        // ------------------------------------------------------------------------------------------------------------
        // Lifetime

        public static void AddUser() => users++;

        public static void RemoveUser()
        {
            users = Mathf.Max(0, users - 1);

            if (users == 0)
                Release();
        }

        // Only the first camera rendering this frame needs to record the build
        public static bool ClaimBuildThisFrame()
        {
            if (lastBuildFrame == Time.frameCount) return false;
            lastBuildFrame = Time.frameCount;
            return true;
        }

        static void Release()
        {
            AccelerationStructure?.Dispose();
            AccelerationStructure = null;
            DynamicStructure?.Dispose();
            DynamicStructure = null;

            DisposePending(true);

            foreach (var proxy in activeProxies.Values)
                DestroyProxy(proxy);

            activeProxies.Clear();
            proxyRenderers.Clear();
            sourceInfos.Clear();
            lastUpdateFrame = -1;
            lastBuildFrame = -1;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Per frame

        // Called by every camera, does the work once per frame. Returns false if there is nothing to trace against.
        public static bool Update(int layerMask, float terrainDistance, Camera camera)
        {
            if (lastUpdateFrame == Time.frameCount)
                return lastUpdateResult;

            lastUpdateFrame = Time.frameCount;

            DisposePending(false);

            bool dirty = AccelerationStructure == null;

            // Masks are only set when instances are added; replaced skinned meshes are only freed after a rebuild
            if (maskModeChanged || retiredMeshes.Count > MaxRetiredMeshes)
            {
                maskModeChanged = false;
                dirty = true;
                lastScanFrame = -1000;
            }

            // Dead sources: collapse their proxy right away, the rebuild can wait for the next scan
            foreach (var proxy in activeProxies.Values)
            {
                if (!proxy.collapsed && !IsSourceAlive(proxy))
                    proxy.collapsed = true;

                dirty |= proxy.collapsed;
            }

            bool rebuilt = false;

            if (AccelerationStructure == null || Time.frameCount - lastScanFrame >= RebuildInterval)
                rebuilt = ScanAndRebuild(layerMask, terrainDistance, camera, dirty);

            if (!rebuilt && warmupRebuildFrame >= 0 && Time.frameCount >= warmupRebuildFrame)
            {
                // Same proxies, now old enough to be picked up
                warmupRebuildFrame = -1;
                BuildStructures(layerMask);
                rebuilt = true;
            }

            if (SkinnedRefreshFrames > 0)
                rebuilt |= RefreshSkinned(layerMask, !rebuilt && Time.frameCount - lastSkinnedRefreshFrame >= SkinnedRefreshFrames);

            if (!rebuilt)
            {
                foreach (var proxy in activeProxies.Values)
                {
                    SyncTransform(proxy);
                    var structure = proxy.isSkinned ? DynamicStructure : AccelerationStructure;
                    structure?.UpdateInstanceTransform(proxy.renderer);
                }
            }

            lastUpdateResult = activeProxies.Count > 0;
            return lastUpdateResult;
        }

        static bool ScanAndRebuild(int layerMask, float terrainDistance, Camera camera, bool dirty)
        {
            lastScanFrame = Time.frameCount;
            stopwatch.Restart();

            scanCameraPos = camera.transform.position;
            scanPixelsPerRadian = camera.pixelHeight / (2f * Mathf.Tan(0.5f * camera.fieldOfView * Mathf.Deg2Rad));

            var meshRenderers = Object.FindObjectsOfType<MeshRenderer>();
            var skinnedRenderers = IncludeSkinned ? Object.FindObjectsOfType<SkinnedMeshRenderer>() : new SkinnedMeshRenderer[0];
            float findMs = (float)stopwatch.Elapsed.TotalMilliseconds;

            var sources = new List<Renderer>();
            foreach (var renderer in meshRenderers)
                if (IsValidSource(renderer, layerMask, terrainDistance)) sources.Add(renderer);
            foreach (var renderer in skinnedRenderers)
                if (IsValidSource(renderer, layerMask, terrainDistance)) sources.Add(renderer);

            PruneSourceInfos();
            float scanMs = (float)stopwatch.Elapsed.TotalMilliseconds;

            if (!dirty && (sources.Count != activeProxies.Count || sources.Any(r => !activeProxies.ContainsKey(r))))
                dirty = true;

            if (!dirty)
            {
                foreach (var proxy in activeProxies.Values)
                {
                    // Keep skinned poses reasonably fresh when they aren't refreshed on their own
                    if (proxy.isSkinned && SkinnedRefreshFrames <= 0 && Time.frameCount - lastRecreateFrame >= SkinnedRebakeInterval)
                    {
                        dirty = true;
                        break;
                    }

                    string reason = GetInvalidationReason(proxy);
                    if (reason != null)
                    {
                        if (!proxy.isTerrain)
                            Debug.Log($"[KSPRaytracing] Ray tracing scene: {reason} ({proxy.source.name})");
                        dirty = true;
                        break;
                    }
                }
            }

            if (dirty)
            {
                bool reposed = false;
                if (SkinnedRefreshFrames <= 0)
                    foreach (var proxy in activeProxies.Values)
                        if (proxy.isSkinned) reposed |= RePose(proxy);

                Recreate(sources, layerMask, reposed);
            }

            float totalMs = (float)stopwatch.Elapsed.TotalMilliseconds;
            if (totalMs > SlowUpdateLogThresholdMs && Time.frameCount - lastSlowLogFrame >= 60)
            {
                lastSlowLogFrame = Time.frameCount;
                Debug.Log($"[KSPRaytracing] Ray tracing scene update took {totalMs:F1} ms (scan {scanMs:F1} ms of which find {findMs:F1} ms " +
                          $"for {meshRenderers.Length + skinnedRenderers.Length} renderers, {sources.Count} sources, rebuilt: {dirty})");
            }

            return dirty;
        }

        // Retires every proxy that isn't carried over unchanged, creates the new ones and builds new structures
        static void Recreate(List<Renderer> sources, int layerMask, bool needsFollowUp)
        {
            lastRecreateFrame = Time.frameCount;

            var keep = new HashSet<Renderer>(sources);

            foreach (var kv in activeProxies.ToList())
            {
                var proxy = kv.Value;

                if (proxy.collapsed || !keep.Contains(kv.Key) || GetInvalidationReason(proxy) != null)
                {
                    activeProxies.Remove(kv.Key);
                    proxy.retiredFrame = Time.frameCount;
                    retiredProxies.Add(proxy);
                }
            }

            int created = 0;

            foreach (var source in sources)
            {
                if (!activeProxies.ContainsKey(source))
                {
                    activeProxies[source] = CreateProxy(source);
                    created++;
                }
            }

            warmupRebuildFrame = (created > 0 || needsFollowUp) ? Time.frameCount + 1 : -1;

            BuildStructures(layerMask);

            if (Time.frameCount - lastLogFrame >= LogInterval)
            {
                lastLogFrame = Time.frameCount;
                Debug.Log($"[KSPRaytracing] Ray tracing scene recreated: {activeProxies.Count} instances " +
                          $"({activeProxies.Values.Count(p => p.isTerrain)} terrain quads, {retiredProxies.Count} proxies pending destruction)");
            }
        }

        // New structures with the current proxies, the old ones are disposed after the delay. No scan, no proxy changes.
        static void BuildStructures(int layerMask, bool buildStatic = true, bool buildDynamic = true)
        {
            if (buildStatic)
                AccelerationStructure = BuildStructure(AccelerationStructure, layerMask, false, true);

            if (buildDynamic)
            {
                DynamicStructure = BuildStructure(DynamicStructure, layerMask, true, false);
                lastStructureFrame = Time.frameCount;
            }
        }

        static RayTracingAccelerationStructure BuildStructure(RayTracingAccelerationStructure old, int layerMask, bool skinned, bool allowEmpty)
        {
            if (old != null)
                pendingDisposal.Enqueue(new KeyValuePair<int, RayTracingAccelerationStructure>(Time.frameCount, old));

            if (!allowEmpty && !activeProxies.Values.Any(p => p.isSkinned == skinned))
                return null;

            var structure = new RayTracingAccelerationStructure(new RayTracingAccelerationStructure.RASSettings(
                RayTracingAccelerationStructure.ManagementMode.Manual,
                RayTracingAccelerationStructure.RayTracingModeMask.Everything,
                layerMask));

            foreach (var proxy in activeProxies.Values)
            {
                if (proxy.isSkinned != skinned) continue;

                SyncTransform(proxy);

                int subMeshCount = proxy.mesh.subMeshCount;
                structure.AddInstance(proxy.renderer, GetFlags(trueArrays, subMeshCount, true), GetFlags(falseArrays, subMeshCount, false),
                                      false, false, GetInstanceMask(proxy));
            }

            return structure;
        }

        static void DisposePending(bool all)
        {
            // A replaced skinned mesh is freed once a structure built after the swap exists and the delay has passed
            for (int i = retiredMeshes.Count - 1; i >= 0; i--)
            {
                if (all || (lastStructureFrame >= retiredMeshes[i].Key && Time.frameCount - retiredMeshes[i].Key > DisposalDelayFrames))
                {
                    if (retiredMeshes[i].Value != null) Object.Destroy(retiredMeshes[i].Value);
                    retiredMeshes.RemoveAt(i);
                }
            }

            while (pendingDisposal.Count > 0 && (all || Time.frameCount - pendingDisposal.Peek().Key >= DisposalDelayFrames))
                pendingDisposal.Dequeue().Value.Dispose();

            // Every structure that could reference these proxies is gone once they're older than the disposal delay
            for (int i = retiredProxies.Count - 1; i >= 0; i--)
            {
                if (all || Time.frameCount - retiredProxies[i].retiredFrame > DisposalDelayFrames)
                {
                    DestroyProxy(retiredProxies[i]);
                    retiredProxies.RemoveAt(i);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Sources

        static SourceInfo GetSourceInfo(Renderer renderer)
        {
            if (!sourceInfos.TryGetValue(renderer, out SourceInfo info))
            {
                info = new SourceInfo
                {
                    isTerrain = renderer.GetComponent<PQ>() != null,
                    isSkinned = renderer is SkinnedMeshRenderer,
                };

                if (!info.isSkinned)
                    info.filter = renderer.GetComponent<MeshFilter>();

                sourceInfos[renderer] = info;
            }

            return info;
        }

        static void PruneSourceInfos()
        {
            if (++scansSincePrune < 10) return;
            scansSincePrune = 0;

            foreach (var key in sourceInfos.Keys.Where(k => k == null).ToList())
                sourceInfos.Remove(key);
        }

        static bool IsValidSource(Renderer renderer, int layerMask, float terrainDistance)
        {
            if (renderer == null || proxyRenderers.Contains(renderer) || !renderer.enabled) return false;

            var gameObject = renderer.gameObject;
            if (!gameObject.activeInHierarchy) return false;

            var info = GetSourceInfo(renderer);
            int layer = gameObject.layer;

            bool isInternal = false;
            if (IncludeInternals && (layer == InternalSpaceLayer || layer == IVAKerbalsLayer) && FlightGlobals.ActiveVessel != null)
            {
                if (info.internalSpaceChecked != InternalSpace.Instance)
                {
                    info.internalSpaceChecked = InternalSpace.Instance;
                    info.isInternal = IsInternalSpaceObject(renderer);
                }
                isInternal = info.isInternal;
            }

            if (!isInternal && (layerMask & (1 << layer)) == 0) return false;

            if (info.isTerrain)
            {
                // Only terrain quads that can matter for rays of the configured length
                if (renderer.bounds.SqrDistance(scanCameraPos) > terrainDistance * terrainDistance) return false;
            }
            else if (MinPixelSize > 0f && !isInternal &&
                     ProjectedPixelSize(renderer.bounds) < (activeProxies.ContainsKey(renderer) ? 0.5f * MinPixelSize : MinPixelSize))
            {
                return false;
            }

            Mesh mesh = info.isSkinned ? ((SkinnedMeshRenderer)renderer).sharedMesh : info.filter != null ? info.filter.sharedMesh : null;

            if (!info.classified || mesh != info.classifiedMesh)
            {
                info.classified = true;
                info.classifiedMesh = mesh;
                info.usable = IsUsableMesh(mesh, info.isSkinned) && (info.isTerrain || IsVisibleGeometry(renderer));
            }

            return info.usable;
        }

        static bool IsUsableMesh(Mesh mesh, bool skinned)
        {
            if (mesh == null || mesh.vertexCount == 0 || mesh.subMeshCount == 0) return false;

            // Skinned proxies are copies of the source mesh with the pose written in (see CreateProxy)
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

                // Transparent effects that also opt out of shadows (glows, plumes, decals...)
                if (renderer.shadowCastingMode == ShadowCastingMode.Off && material.renderQueue >= (int)RenderQueue.Transparent)
                    return false;
            }

            return true;
        }

        static bool IsInternalSpaceObject(Renderer renderer)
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

        static Mesh GetSourceMesh(Renderer renderer, out MeshFilter filter)
        {
            filter = null;

            if (renderer is SkinnedMeshRenderer skinned)
                return skinned.sharedMesh;

            filter = renderer.GetComponent<MeshFilter>();
            return filter != null ? filter.sharedMesh : null;
        }

        static bool IsSourceAlive(Proxy proxy)
        {
            var source = proxy.source;
            return source != null && source.enabled && source.gameObject.activeInHierarchy;
        }

        // Why an active proxy no longer matches its source, null if it still does
        static string GetInvalidationReason(Proxy proxy)
        {
            var source = proxy.source;

            if (source == null) return "renderer destroyed";
            if (!source.enabled || !source.gameObject.activeInHierarchy) return "renderer disabled";
            if (!proxy.isSkinned && proxy.sourceFilter == null) return "mesh filter destroyed";
            if (proxy.sourceMesh == null) return "mesh destroyed";

            var currentMesh = proxy.isSkinned ? ((SkinnedMeshRenderer)source).sharedMesh : proxy.sourceFilter.sharedMesh;
            if (currentMesh != proxy.sourceMesh) return "mesh swapped";
            if (!proxy.signature.Matches(proxy.sourceMesh)) return "mesh rebuilt in place";

            return null;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Proxies

        static Proxy CreateProxy(Renderer source)
        {
            if (proxyRoot == null)
            {
                proxyRoot = new GameObject("Deferred ray tracing proxies");
                Object.DontDestroyOnLoad(proxyRoot);
            }

            var sourceMesh = GetSourceMesh(source, out MeshFilter filter);

            var proxy = new Proxy
            {
                source = source,
                sourceFilter = filter,
                sourceMesh = sourceMesh,
                signature = MeshSignature.From(sourceMesh),
                isTerrain = source.GetComponent<PQ>() != null,
                isSkinned = source is SkinnedMeshRenderer,
                isInternal = IsInternalSpaceObject(source),
                layer = source.gameObject.layer,
                sourceInstanceId = source.GetInstanceID(),
            };

            // Our own copy, so KSP can destroy or rebuild its mesh whenever it wants. The ray tracing build only reliably
            // accepts Instantiate copies (BakeMesh output and meshes built from scratch were silently ignored).
            if (proxy.isSkinned)
            {
                ComputeSkinnedPose((SkinnedMeshRenderer)source, sourceMesh, poseVertices);

                // Plain static copy (drawn by a MeshRenderer) with the current pose
                proxy.mesh = Object.Instantiate(sourceMesh);
                proxy.mesh.name = sourceMesh.name + " (RT skinned proxy)";
                proxy.mesh.ClearBlendShapes();
                proxy.mesh.boneWeights = new BoneWeight[0];
                proxy.mesh.bindposes = new Matrix4x4[0];
                if (poseVertices.Count == sourceMesh.vertexCount)
                    proxy.mesh.SetVertices(poseVertices);
                proxy.mesh.RecalculateBounds();
                proxy.ownsMesh = true;
            }
            else if (sourceMesh.isReadable)
            {
                proxy.mesh = Object.Instantiate(sourceMesh);
                proxy.mesh.name = sourceMesh.name + " (RT proxy)";
                proxy.ownsMesh = true;
            }
            else
            {
                // Non-readable meshes can't be copied: static assets (buildings) that aren't rebuilt at runtime
                proxy.mesh = sourceMesh;
                proxy.ownsMesh = false;
            }

            // Proxies are never drawn, so Unity wouldn't upload new meshes to the GPU by itself
            if (proxy.ownsMesh)
                proxy.mesh.UploadMeshData(false);

            proxy.gameObject = new GameObject("RT proxy " + source.name);
            proxy.gameObject.layer = source.gameObject.layer;
            proxy.gameObject.transform.SetParent(proxyRoot.transform, false);

            proxy.filter = proxy.gameObject.AddComponent<MeshFilter>();
            proxy.filter.sharedMesh = proxy.mesh;

            proxy.renderer = proxy.gameObject.AddComponent<MeshRenderer>();
            proxyRenderers.Add(proxy.renderer);

            // A neutral opaque material instead of KSP's: no hit shaders are used, and some KSP materials
            // made the ray tracing setup silently skip the instance
            proxy.renderer.sharedMaterials = GetProxyMaterials(proxy.mesh.subMeshCount);
            proxy.renderer.shadowCastingMode = ShadowCastingMode.Off;
            proxy.renderer.receiveShadows = false;
            proxy.renderer.lightProbeUsage = LightProbeUsage.Off;
            proxy.renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            proxy.renderer.forceRenderingOff = true;

            SyncTransform(proxy);

            return proxy;
        }

        static void SyncTransform(Proxy proxy)
        {
            var dst = proxy.gameObject.transform;

            if (proxy.collapsed || proxy.source == null)
            {
                // Removes the instance until the next rebuild, without touching the structure itself
                dst.localScale = Vector3.zero;
                return;
            }

            var src = proxy.source.transform;

            if (proxy.isInternal)
            {
                if (InternalSpace.Instance == null || FlightGlobals.ActiveVessel == null)
                {
                    dst.localScale = Vector3.zero;
                    return;
                }

                dst.SetPositionAndRotation(InternalSpace.InternalToWorld(src.position), InternalSpace.InternalToWorld(src.rotation));
            }
            else
            {
                dst.SetPositionAndRotation(src.position, src.rotation);
            }

            // Skinned poses are computed in the renderer's space without scale (see ComputeSkinnedPose)
            dst.localScale = proxy.isSkinned ? Vector3.one : src.lossyScale;
        }

        static void DestroyProxy(Proxy proxy)
        {
            proxyRenderers.Remove(proxy.renderer);
            if (proxy.gameObject != null) Object.Destroy(proxy.gameObject);
            if (proxy.ownsMesh && proxy.mesh != null) Object.Destroy(proxy.mesh);
            if (proxy.pendingMesh != null) Object.Destroy(proxy.pendingMesh);
        }

        static uint GetInstanceMask(Proxy proxy)
        {
            if (maskMode == InstanceMaskMode.InstanceIds)
            {
                // Stable 8-bit hash of the source object, never 0 (a 0 mask would make the instance invisible to every ray)
                uint id = ((uint)proxy.sourceInstanceId * 2654435761u >> 24) & 0xFF;
                return id == 0 ? 1u : id;
            }

            if (proxy.isInternal) return MaskIVA;
            if (proxy.isTerrain) return MaskTerrain;
            if (proxy.isSkinned) return MaskSkinned;
            if (proxy.layer == EVALayer) return MaskKerbals;
            if (proxy.layer == PartsLayer || proxy.layer == PhysicalObjectsLayer) return MaskParts;
            if (proxy.layer == LocalSceneryLayer) return MaskScenery;
            return MaskOther;
        }

        static Material[] GetProxyMaterials(int count)
        {
            if (proxyMaterial == null)
            {
                Shader shader = ShaderLoader.Find("KSPRaytracing/Proxy");
                if (shader == null) shader = Shader.Find("Standard");

                proxyMaterial = new Material(shader) { name = "Deferred RT proxy", renderQueue = (int)RenderQueue.Geometry };
                proxyMaterialArrays.Clear();
            }

            if (!proxyMaterialArrays.TryGetValue(count, out Material[] materials))
            {
                materials = Enumerable.Repeat(proxyMaterial, Mathf.Max(count, 1)).ToArray();
                proxyMaterialArrays[count] = materials;
            }

            return materials;
        }

        static bool[] GetFlags(Dictionary<int, bool[]> cache, int count, bool value)
        {
            if (!cache.TryGetValue(count, out bool[] flags))
            {
                flags = Enumerable.Repeat(value, count).ToArray();
                cache[count] = flags;
            }
            return flags;
        }

        // ------------------------------------------------------------------------------------------------------------
        // Skinned poses

        // Current pose in the proxy's space (renderer position and rotation, no scale, see SyncTransform)
        static void ComputeSkinnedPose(SkinnedMeshRenderer skinned, Mesh sourceMesh, List<Vector3> output)
        {
            var t = skinned.transform;
            var worldToProxy = Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;

            if (SkinOnCpu(skinned, sourceMesh, worldToProxy, output))
                return;

            // No usable bones (e.g. blend shapes only): BakeMesh, renderer local space with scale applied
            if (bakeScratchMesh == null) bakeScratchMesh = new Mesh { name = "RT bake scratch" };
            skinned.BakeMesh(bakeScratchMesh);
            bakeScratchMesh.GetVertices(output);
        }

        // Linear blend skinning into 'space': vertex = sum(weight * space * bone.localToWorld * bindpose * vertex).
        // Ignores blend shapes.
        static bool SkinOnCpu(SkinnedMeshRenderer skinned, Mesh mesh, Matrix4x4 space, List<Vector3> output)
        {
            output.Clear();

            var bones = skinned.bones;
            if (!mesh.isReadable || bones == null || bones.Length == 0) return false;

            var bindposes = mesh.bindposes;
            var weights = mesh.boneWeights;
            if (bindposes.Length != bones.Length || weights.Length != mesh.vertexCount) return false;

            var boneMatrices = new Matrix4x4[bones.Length];
            for (int b = 0; b < bones.Length; b++)
                boneMatrices[b] = bones[b] != null ? space * bones[b].localToWorldMatrix * bindposes[b] : Matrix4x4.zero;

            mesh.GetVertices(skinSourceVertices);

            for (int i = 0; i < skinSourceVertices.Count; i++)
            {
                var v = skinSourceVertices[i];
                var w = weights[i];

                Vector3 p = boneMatrices[w.boneIndex0].MultiplyPoint3x4(v) * w.weight0;
                if (w.weight1 > 0f) p += boneMatrices[w.boneIndex1].MultiplyPoint3x4(v) * w.weight1;
                if (w.weight2 > 0f) p += boneMatrices[w.boneIndex2].MultiplyPoint3x4(v) * w.weight2;
                if (w.weight3 > 0f) p += boneMatrices[w.boneIndex3].MultiplyPoint3x4(v) * w.weight3;

                output.Add(p);
            }

            return true;
        }

        // A copy of the proxy's current mesh with the current pose. Meshes edited in place are never re-read by the
        // ray tracing build, so every pose goes into a new mesh, which is only picked up from the next frame on.
        static Mesh CreatePosedMesh(Proxy proxy)
        {
            if (proxy.collapsed || proxy.source == null || proxy.sourceMesh == null || !proxy.ownsMesh) return null;

            ComputeSkinnedPose((SkinnedMeshRenderer)proxy.source, proxy.sourceMesh, poseVertices);
            if (poseVertices.Count != proxy.mesh.vertexCount) return null;

            var mesh = Object.Instantiate(proxy.mesh);
            mesh.name = proxy.mesh.name;
            mesh.SetVertices(poseVertices);
            mesh.RecalculateBounds();
            mesh.UploadMeshData(false);
            return mesh;
        }

        static void SwapMesh(Proxy proxy, Mesh mesh)
        {
            retiredMeshes.Add(new KeyValuePair<int, Mesh>(Time.frameCount, proxy.mesh));
            proxy.mesh = mesh;
            proxy.filter.sharedMesh = mesh;
        }

        // Pose refresh together with a scene rebuild (SkinnedRefreshFrames == 0). Returns true if a follow-up rebuild
        // is needed for the new meshes to be picked up.
        static bool RePose(Proxy proxy)
        {
            var mesh = CreatePosedMesh(proxy);
            if (mesh == null) return false;

            SwapMesh(proxy, mesh);
            return true;
        }

        // Pose refresh every SkinnedRefreshFrames: swaps in the poses prepared on an earlier frame (when 'swap'), then
        // prepares the next ones. Returns true if a new skinned structure was built.
        static bool RefreshSkinned(int layerMask, bool swap)
        {
            bool swapped = false;
            stopwatch.Restart();

            foreach (var proxy in activeProxies.Values)
            {
                if (!proxy.isSkinned || proxy.collapsed) continue;

                if (swap && proxy.pendingMesh != null)
                {
                    SwapMesh(proxy, proxy.pendingMesh);
                    proxy.pendingMesh = null;
                    swapped = true;
                }

                if (proxy.pendingMesh == null)
                    proxy.pendingMesh = CreatePosedMesh(proxy);
            }

            if (!swapped) return false;

            // Never swap meshes inside the structure in use, always build a new (skinned-only) one
            BuildStructures(layerMask, false, true);
            lastSkinnedRefreshFrame = Time.frameCount;

            float ms = (float)stopwatch.Elapsed.TotalMilliseconds;
            if (ms > SlowUpdateLogThresholdMs && Time.frameCount - lastSlowLogFrame >= 60)
            {
                lastSlowLogFrame = Time.frameCount;
                Debug.Log($"[KSPRaytracing] Ray tracing skinned refresh took {ms:F1} ms");
            }

            return true;
        }
    }
}
