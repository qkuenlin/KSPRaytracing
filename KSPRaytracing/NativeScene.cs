using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // The ray tracing world of the native plugin (D3D11 mode, docs/D3D12Interop.md). Same sources as RaytracingScene
    // (SceneSources), without its proxies and workarounds: each mesh is registered once with the plugin, which reads it
    // back from Unity's own GPU buffers (non-readable meshes included) and builds its BLAS, and the instance list
    // (transform, mesh, mask) is sent every frame for the TLAS. Renderers that die are simply left out of the next list.
    //
    // Skinned meshes (kerbals, flags, launch clamp hoses): Unity 2019.4 doesn't expose its skinned vertex buffers, so the
    // plugin skins them itself. Each skinned mesh is registered once (bind pose, bone weights, indices, from the CPU copy),
    // each skinned renderer gets its own posed copy and BLAS in the plugin, and only its bone matrices are sent every
    // frame (GPU skinning + BLAS refit). Blend shapes and cloth are ignored.
    public static partial class NativeScene
    {
        // Changes are picked up at the next scan
        public static bool IncludeSkinned = true;

        // Stats for the debug window: CPU cost of the per-frame update (instances, poses) and of the last full scan
        public static double LastUpdateMs { get; private set; }
        public static double LastScanMs { get; private set; }
        public static double LastScanFindMs { get; private set; }
        public static int LastScanFrames { get; private set; }
        public static int LastScanRenderers { get; private set; }
        public static int SourceCount => sources.Count;
        public static int SkinnedSourceCount { get; private set; }

        // Filters of the latest update, for SceneRenderers' check
        public static int LastLayerMask { get; private set; }
        public static float LastTerrainDistance { get; private set; }
        static readonly System.Diagnostics.Stopwatch updateStopwatch = new System.Diagnostics.Stopwatch();

        // Keep in sync with InstanceData in Plugin.cpp
        [StructLayout(LayoutKind.Sequential)]
        public struct Instance
        {
            public float m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23; // 3x4 object to world
            public int meshId;
            public uint mask;
            public int materialSet; // alpha cut materials of the renderer, -1 = opaque
            public int key;         // stable across frames: renderer instance id, or ScatterKey for a scatter group
        }

        // Instance keys of scatter groups, apart from Unity's instance ids
        public static int ScatterKey(int groupId) => int.MinValue + groupId;

        // Keep in sync with MaterialEntry in Plugin.cpp: one per submesh of a material set
        [StructLayout(LayoutKind.Sequential)]
        public struct MaterialEntry
        {
            public int textureId; // < 0: opaque submesh
            public float cutoff;
            public float scaleX, scaleY, offsetX, offsetY; // _MainTex_ST
        }

        // Keep in sync with PositionFormat and UvFormat in Plugin.cpp
        const int PositionFloat32 = 0, PositionFloat16 = 1;
        const int UvNone = 0, UvFloat32 = 1, UvFloat16 = 2;

        // Alpha cut materials (leaves, grass, cutout parts) are alpha tested by the rays, from their main texture
        class TextureEntry
        {
            public Texture texture;
            public int id;
            public float lastUsedTime;
        }

        class MaterialSetEntry
        {
            public int id;
            public float lastUsedTime;
            public readonly List<TextureEntry> textures = new List<TextureEntry>(); // kept alive while the set is used
        }

        static readonly Dictionary<int, TextureEntry> textures = new Dictionary<int, TextureEntry>();         // by Texture instance id
        static readonly Dictionary<string, MaterialSetEntry> materialSets = new Dictionary<string, MaterialSetEntry>(); // by material instance ids
        static readonly System.Text.StringBuilder keyBuilder = new System.Text.StringBuilder();
        static readonly List<string> keyRemove = new List<string>();

        class MeshEntry
        {
            public Mesh mesh;
            public int id;
            public SceneSources.MeshSignature signature;
            public float lastUsedTime;
            public bool alphaData; // registered with its UVs, for alpha testing
            public int edgeState = -1; // terrain: the quad's edge state it was read with (its triangles depend on it)
        }

        class SkinnedEntry
        {
            public Mesh mesh;
            public int id;
            public SceneSources.MeshSignature signature;
            public float lastUsedTime;
            public Matrix4x4[] bindposes;
        }

        class Source
        {
            public Renderer renderer;
            public MeshEntry entry;
            public bool isInternal;
            public uint mask;
            public int materialSet = -1;
            public string label; // pick tool, for instances without a renderer (Parallax scatter groups)

            // Skinned renderers: their own instance id in the plugin (used as the instance's mesh id) and pose
            public SkinnedMeshRenderer skinned;
            public SkinnedEntry skin;
            public Transform[] bones;
            public int skinnedId = -1;
            public float[] pose;
        }

        const int ScanInterval = 30;      // frames between the starts of scans of the scene for new/changed objects
        const double ScanBudgetMs = 1.0;  // per frame, scans continue on the next frames
        // Meshes stay registered (with their BLAS) this long without instances, so objects that come back (EVA kerbals,
        // flags, parts) don't wait for a readback again. Everything is released when a new scene loads.
        const float UnusedMeshSeconds = 60f;
        const int LogInterval = 300;

        static readonly Dictionary<Renderer, Source> sources = new Dictionary<Renderer, Source>();
        static readonly Dictionary<int, MeshEntry> meshes = new Dictionary<int, MeshEntry>(); // by Mesh instance id
        static readonly Dictionary<int, SkinnedEntry> skinnedMeshes = new Dictionary<int, SkinnedEntry>();
        static readonly List<int> indexScratch = new List<int>();
        static readonly HashSet<int> unsupportedMeshes = new HashSet<int>();
        static readonly HashSet<Renderer> scanKeep = new HashSet<Renderer>();
        static readonly List<Renderer> scanRemove = new List<Renderer>();
        static readonly List<int> meshRemove = new List<int>();

        static Instance[] instances = new Instance[1024];

        // Pick tool: the sources of the instance lists of the last frames, by generation
        const int PickHistory = 8;
        static readonly List<Source>[] historySources = new List<Source>[PickHistory];
        static readonly long[] historyGenerations = new long[PickHistory];
        static int users, lastUpdateFrame = -1, lastScanFrame = -1000, lastLogFrame = -1000, scanCount, nextMeshId = 1;
        static readonly System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();

        // Scan in progress
        static bool scanning;
        static readonly List<MeshRenderer> scanCandidates = new List<MeshRenderer>();
        static readonly List<SkinnedMeshRenderer> scanSkinnedCandidates = new List<SkinnedMeshRenderer>();
        static int scanCandidate, scanSkinnedCandidate, scanFrames, scanRegistered, scanReleased;
        static double scanMs, scanFindMs, maxScanFrameMs;

        public static void AddUser()
        {
            if (users++ == 0)
                SceneRenderers.Register();
        }

        public static void RemoveUser()
        {
            users = Mathf.Max(0, users - 1);
            if (users == 0)
                Release();
        }

        static void Release()
        {
            ReleaseScene();
            SceneRenderers.Unregister();
        }

        // Master switch off: everything goes with the native device, registered again from scratch when it's back
        public static void Suspend()
        {
            ReleaseScene();
        }

        // A new scene: nothing from the previous one is reused (called by SceneRenderers)
        public static void OnSceneLoaded()
        {
            if (meshes.Count > 0 || skinnedMeshes.Count > 0)
                Debug.Log($"[KSPRaytracing] Native scene: scene loaded, {meshes.Count} meshes and {skinnedMeshes.Count} skinned meshes released");
            ReleaseScene();
        }

        static void ReleaseScene()
        {
            foreach (var entry in meshes.Values)
                NativePlugin.ReleaseMesh(entry.id);
            foreach (var entry in skinnedMeshes.Values)
                NativePlugin.ReleaseMesh(entry.id);
            foreach (var source in sources.Values)
                if (source.skinnedId >= 0) NativePlugin.ReleaseMesh(source.skinnedId);
            foreach (var entry in textures.Values)
                NativePlugin.ReleaseMesh(entry.id);
            foreach (var entry in materialSets.Values)
                NativePlugin.ReleaseMesh(entry.id);

            ReleaseParallax();
            meshes.Clear();
            skinnedMeshes.Clear();
            textures.Clear();
            materialSets.Clear();
            sources.Clear();
            unsupportedMeshes.Clear();
            NativePlugin.SetInstances(instances, 0);
            lastUpdateFrame = -1;
            lastScanFrame = -1000;
            scanning = false;
            scanCandidates.Clear();
            scanSkinnedCandidates.Clear();
        }

        // Called by every camera, does the work once per frame
        public static void Update(int layerMask, float terrainDistance, Camera camera)
        {
            if (lastUpdateFrame == Time.frameCount) return;
            lastUpdateFrame = Time.frameCount;
            updateStopwatch.Restart();
            LastLayerMask = layerMask;
            LastTerrainDistance = terrainDistance;

            // Periodic scans, and right away when KSP events changed the scene
            if (!scanning && (Time.frameCount - lastScanFrame >= ScanInterval || SceneRenderers.ConsumeScanRequest()))
                StartScan(camera);
            if (scanning && ContinueScan(layerMask, terrainDistance))
                scanning = false;

            int slot = (int)((NativePlugin.InstancesGeneration + 1) % PickHistory);
            var frameSources = historySources[slot] ?? (historySources[slot] = new List<Source>());
            frameSources.Clear();

            int count = 0;
            foreach (var source in sources.Values)
            {
                Renderer renderer = source.renderer;
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (!TryGetTransform(source, out Matrix4x4 m)) continue;

                if (source.skinned != null)
                    SendPose(source);

                if (count == instances.Length)
                    Array.Resize(ref instances, count * 2);

                instances[count++] = new Instance
                {
                    m00 = m.m00, m01 = m.m01, m02 = m.m02, m03 = m.m03,
                    m10 = m.m10, m11 = m.m11, m12 = m.m12, m13 = m.m13,
                    m20 = m.m20, m21 = m.m21, m22 = m.m22, m23 = m.m23,
                    meshId = source.skinned != null ? source.skinnedId : source.entry.id,
                    mask = source.mask,
                    materialSet = source.skinned != null ? -1 : source.materialSet,
                    key = renderer.GetInstanceID(),
                };
                frameSources.Add(source);
            }

            NativePlugin.SetCameraPosition(camera.transform.position);
            AddParallaxInstances(ref count, frameSources, camera.transform.position);

            NativePlugin.SetInstances(instances, count);
            historyGenerations[slot] = NativePlugin.InstancesGeneration;
            LastUpdateMs = updateStopwatch.Elapsed.TotalMilliseconds;
        }

        // Pick tool: what the instance at this index of that generation's list is
        public static string DescribeInstance(long generation, int index)
        {
            int slot = (int)(generation % PickHistory);
            if (generation < 0 || historyGenerations[slot] != generation || historySources[slot] == null || index < 0 || index >= historySources[slot].Count)
                return "instance list no longer known, pick again";

            Source source = historySources[slot][index];
            if (source.label != null) return source.label;
            Renderer renderer = source.renderer;
            if (renderer == null) return "renderer destroyed since";

            var path = new List<string>();
            for (Transform t = renderer.transform; t != null && path.Count < 8; t = t.parent)
                path.Insert(0, t.name);

            Mesh mesh = SceneSources.GetSourceMesh(renderer, out _);
            Part part = renderer.GetComponentInParent<Part>();
            string origin = source.isInternal ? "IVA" : SceneSources.IsTerrain(renderer) ? "terrain" :
                part != null ? $"part {part.partInfo?.name} of {part.vessel?.vesselName}" : "scenery";

            var materials = new List<string>();
            foreach (var material in renderer.sharedMaterials)
                materials.Add(material == null ? "null" : $"{material.name} ({(material.shader != null ? material.shader.name : "no shader")}, queue {material.renderQueue})");

            return $"{string.Join("/", path)}\n" +
                   $"layer {renderer.gameObject.layer}, {origin}, {(source.skinned != null ? "skinned, " : "")}shadows {renderer.shadowCastingMode}, " +
                   $"mask 0x{source.mask:X}, mesh id {source.entry?.id}\n" +
                   $"mesh {(mesh != null ? $"{mesh.name} ({mesh.vertexCount} vertices{(mesh.isReadable ? "" : ", not readable")})" : "none")}, size {renderer.bounds.size}\n" +
                   $"materials: {string.Join(", ", materials)}";
        }

        static bool TryGetTransform(Source source, out Matrix4x4 transform)
        {
            // Skinned poses are computed in the renderer's space without scale (see SendPose)
            bool skinned = source.skinned != null;

            if (!source.isInternal)
            {
                Transform rendererTransform = source.renderer.transform;
                transform = skinned ? Matrix4x4.TRS(rendererTransform.position, rendererTransform.rotation, Vector3.one) : source.renderer.localToWorldMatrix;
                return true;
            }

            // IVA: KSP's internal space mapped into the world
            if (InternalSpace.Instance == null || FlightGlobals.ActiveVessel == null)
            {
                transform = Matrix4x4.identity;
                return false;
            }

            Transform t = source.renderer.transform;
            transform = Matrix4x4.TRS(InternalSpace.InternalToWorld(t.position), InternalSpace.InternalToWorld(t.rotation), skinned ? Vector3.one : t.lossyScale);
            return true;
        }

        // Bone matrices from the bind pose to the renderer's space without scale:
        // rendererSpace * bone.localToWorld * bindpose (missing bones collapse their vertices)
        static void SendPose(Source source)
        {
            Transform t = source.renderer.transform;
            Matrix4x4 space = Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;

            Transform[] bones = source.bones;
            Matrix4x4[] bindposes = source.skin.bindposes;
            float[] pose = source.pose;

            for (int b = 0; b < bones.Length; b++)
            {
                Matrix4x4 m = bones[b] != null ? space * bones[b].localToWorldMatrix * bindposes[b] : Matrix4x4.zero;
                int o = b * 12;
                pose[o] = m.m00; pose[o + 1] = m.m01; pose[o + 2] = m.m02; pose[o + 3] = m.m03;
                pose[o + 4] = m.m10; pose[o + 5] = m.m11; pose[o + 6] = m.m12; pose[o + 7] = m.m13;
                pose[o + 8] = m.m20; pose[o + 9] = m.m21; pose[o + 10] = m.m22; pose[o + 11] = m.m23;
            }

            NativePlugin.SetSkinnedPose(source.skinnedId, pose, bones.Length);
        }

        // Scans are spread over frames: the renderer lists are taken once, then checked (and new meshes registered)
        // within ScanBudgetMs per frame. Renderers that die meanwhile are skipped every frame anyway, the ones no longer
        // valid are dropped when the scan finishes.
        static void StartScan(Camera camera)
        {
            lastScanFrame = Time.frameCount;
            scanCount++;
            scanFrames = 0;
            scanMs = 0;
            scanRegistered = 0;
            scanKeep.Clear();

            stopwatch.Restart();
            SceneSources.BeginScan(camera);
            SceneRenderers.Collect(scanCandidates, scanSkinnedCandidates, IncludeSkinned);
            ScanParallax(camera);
            scanCandidate = scanSkinnedCandidate = 0;
            scanFindMs = stopwatch.Elapsed.TotalMilliseconds;
            scanning = true;
        }

        // Returns true when the scan is complete
        static bool ContinueScan(int layerMask, float terrainDistance)
        {
            if (scanFrames++ > 0) stopwatch.Restart(); // the first frame's budget includes the find
            int checkedCount = 0;

            // Skinned first (a few dozen, kerbals appear in the scan's first frame), then the meshes, dynamic ones first
            while (scanSkinnedCandidate < scanSkinnedCandidates.Count)
            {
                if ((++checkedCount & 15) == 0 && stopwatch.Elapsed.TotalMilliseconds > ScanBudgetMs) break;
                ProcessSkinned(scanSkinnedCandidates[scanSkinnedCandidate++], layerMask, terrainDistance);
            }

            while (scanSkinnedCandidate >= scanSkinnedCandidates.Count && scanCandidate < scanCandidates.Count)
            {
                if ((++checkedCount & 15) == 0 && stopwatch.Elapsed.TotalMilliseconds > ScanBudgetMs) break;
                ProcessRenderer(scanCandidates[scanCandidate++], layerMask, terrainDistance);
            }

            bool done = scanCandidate >= scanCandidates.Count && scanSkinnedCandidate >= scanSkinnedCandidates.Count;
            if (done)
                FinishScan();

            scanMs += stopwatch.Elapsed.TotalMilliseconds;
            maxScanFrameMs = Math.Max(maxScanFrameMs, stopwatch.Elapsed.TotalMilliseconds);

            if (done)
            {
                LastScanMs = scanMs;
                LastScanFindMs = scanFindMs;
                LastScanFrames = scanFrames;
                LastScanRenderers = scanCandidates.Count + scanSkinnedCandidates.Count;

                int skinnedSources = 0;
                foreach (var source in sources.Values)
                    if (source.skinned != null) skinnedSources++;
                SkinnedSourceCount = skinnedSources;

                if (Time.frameCount - lastLogFrame >= LogInterval)
                {
                    lastLogFrame = Time.frameCount;
                    Debug.Log($"[KSPRaytracing] Native scene: {sources.Count} instances, {scatterGroups.Count} Parallax scatter groups, {meshes.Count} meshes + {skinnedMeshes.Count} skinned ({scanRegistered} new, " +
                              $"{scanReleased} released, {unsupportedMeshes.Count} unsupported), scan {scanMs:F1} ms over {scanFrames} frames " +
                              $"(collect {scanFindMs:F1} ms: {scanCandidates.Count + scanSkinnedCandidates.Count} candidates from {SceneRenderers.GroupCount} groups, " +
                              $"{SceneRenderers.SnapshotCount} in the scene snapshot, {SceneRenderers.TerrainCount} terrain quads; longest frame {maxScanFrameMs:F1} ms)");
                    maxScanFrameMs = 0;
                }

                scanCandidates.Clear();
                scanSkinnedCandidates.Clear();
            }

            return done;
        }

        static void FinishScan()
        {
            scanRemove.Clear();
            foreach (var renderer in sources.Keys)
                if (!scanKeep.Contains(renderer)) scanRemove.Add(renderer);
            foreach (var renderer in scanRemove)
            {
                if (sources[renderer].skinnedId >= 0) NativePlugin.ReleaseMesh(sources[renderer].skinnedId);
                sources.Remove(renderer);
            }

            // Meshes destroyed, or without instances for a while
            scanReleased = 0;
            meshRemove.Clear();
            foreach (var kv in meshes)
                if (kv.Value.mesh == null || Time.unscaledTime - kv.Value.lastUsedTime >= UnusedMeshSeconds) meshRemove.Add(kv.Key);
            foreach (int key in meshRemove)
            {
                NativePlugin.ReleaseMesh(meshes[key].id);
                meshes.Remove(key);
            }
            scanReleased += meshRemove.Count;

            meshRemove.Clear();
            foreach (var kv in skinnedMeshes)
                if (kv.Value.mesh == null || Time.unscaledTime - kv.Value.lastUsedTime >= UnusedMeshSeconds) meshRemove.Add(kv.Key);
            foreach (int key in meshRemove)
            {
                NativePlugin.ReleaseMesh(skinnedMeshes[key].id);
                skinnedMeshes.Remove(key);
            }
            scanReleased += meshRemove.Count;

            meshRemove.Clear();
            foreach (var kv in textures)
                if (kv.Value.texture == null || Time.unscaledTime - kv.Value.lastUsedTime >= UnusedMeshSeconds) meshRemove.Add(kv.Key);
            foreach (int key in meshRemove)
            {
                NativePlugin.ReleaseMesh(textures[key].id);
                textures.Remove(key);
            }

            keyRemove.Clear();
            foreach (var kv in materialSets)
                if (Time.unscaledTime - kv.Value.lastUsedTime >= UnusedMeshSeconds) keyRemove.Add(kv.Key);
            foreach (string key in keyRemove)
            {
                NativePlugin.ReleaseMesh(materialSets[key].id);
                materialSets.Remove(key);
            }

            SceneSources.PruneSourceInfos();
        }

        static void ProcessRenderer(MeshRenderer renderer, int layerMask, float terrainDistance)
        {
            bool known = sources.TryGetValue(renderer, out Source source);
            if (!SceneSources.IsValidSource(renderer, layerMask, terrainDistance, known)) return;

            Mesh mesh = SceneSources.GetSourceMesh(renderer, out _);
            int materialSet = GetMaterialSet(renderer, mesh);
            // Terrain quads swap their triangle list when a neighbour's subdivision changes (edge stitching), without a
            // change of vertex or index count: their edge state is part of what the registration depends on
            PQ quad = SceneSources.GetQuad(renderer);
            MeshEntry entry = GetMeshEntry(mesh, materialSet >= 0, ref scanRegistered, quad != null ? (int)quad.edgeState : -1);
            if (entry == null) return;
            entry.lastUsedTime = Time.unscaledTime;

            if (!known)
            {
                bool isInternal = SceneSources.IsInternalSpaceObject(renderer);
                source = new Source
                {
                    renderer = renderer,
                    isInternal = isInternal,
                    mask = SceneSources.CategoryMask(isInternal, SceneSources.IsTerrain(renderer), false, renderer.gameObject.layer),
                };
                sources[renderer] = source;
            }

            source.entry = entry;
            source.materialSet = entry.alphaData ? materialSet : -1;
            scanKeep.Add(renderer);
        }

        // Alpha testing: a material in the alpha test render queue (or with an alpha test keyword) with a main texture. Not every cutout shader has a
        // _Cutoff property (stock ground scatter, Terrain/PQS/Aerial Cutout, has _texCutoff): the others use DefaultCutoff.
        const float DefaultCutoff = 0.5f;
        static readonly HashSet<Shader> loggedShaders = new HashSet<Shader>();

        // Also by keyword: Parallax's scatter materials enable ALPHA_CUTOFF but stay in the opaque queue
        static bool IsAlphaCut(Material material)
        {
            if (material == null || material.renderQueue >= 3000) return false;

            bool alphaTest = material.renderQueue >= 2400 || material.IsKeywordEnabled("ALPHA_CUTOFF") || material.IsKeywordEnabled("_ALPHATEST_ON");
            return alphaTest && material.HasProperty("_MainTex") && material.GetTexture("_MainTex") is Texture2D;
        }

        static float GetCutoff(Material material)
        {
            if (material.HasProperty("_Cutoff"))
                return material.GetFloat("_Cutoff");
            if (material.HasProperty("_texCutoff")) // stock ground scatter (Terrain/PQS/Aerial Cutout)
                return material.GetFloat("_texCutoff");

            // Diagnostics: the properties of cutout shaders without _Cutoff, once each
            Shader shader = material.shader;
            if (shader != null && loggedShaders.Add(shader))
            {
                var names = new List<string>();
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                    names.Add($"{shader.GetPropertyName(i)} ({shader.GetPropertyType(i)})");
                Debug.Log($"[KSPRaytracing] Alpha cut shader {shader.name} has no _Cutoff, using {DefaultCutoff}. Properties: {string.Join(", ", names)}");
            }
            return DefaultCutoff;
        }

        // The renderer's material set (one entry per submesh), registered once per combination of materials; -1 when
        // none of its materials is alpha cut
        static int GetMaterialSet(Renderer renderer, Mesh mesh) => GetMaterialSet(renderer.sharedMaterials, mesh);

        static int GetMaterialSet(Material[] materials, Mesh mesh)
        {
            int subMeshCount = mesh.subMeshCount;

            bool anyAlpha = false;
            keyBuilder.Length = 0;
            for (int i = 0; i < subMeshCount; i++)
            {
                Material material = i < materials.Length ? materials[i] : null;
                bool alpha = IsAlphaCut(material);
                anyAlpha |= alpha;
                keyBuilder.Append(alpha ? material.GetInstanceID() : 0).Append(',');
            }
            if (!anyAlpha) return -1;

            string key = keyBuilder.ToString();
            if (!materialSets.TryGetValue(key, out MaterialSetEntry set))
            {
                set = new MaterialSetEntry { id = nextMeshId++ };
                var entries = new MaterialEntry[subMeshCount];
                for (int i = 0; i < subMeshCount; i++)
                {
                    Material material = i < materials.Length ? materials[i] : null;
                    if (!IsAlphaCut(material))
                    {
                        entries[i] = new MaterialEntry { textureId = -1 };
                        continue;
                    }

                    Vector2 scale = material.GetTextureScale("_MainTex"), offset = material.GetTextureOffset("_MainTex");
                    TextureEntry texture = GetTexture(material.GetTexture("_MainTex"));
                    set.textures.Add(texture);
                    entries[i] = new MaterialEntry
                    {
                        textureId = texture.id,
                        cutoff = GetCutoff(material),
                        scaleX = scale.x, scaleY = scale.y, offsetX = offset.x, offsetY = offset.y,
                    };
                }

                NativePlugin.RegisterMaterialSet(set.id, entries);
                materialSets[key] = set;
            }

            // The textures stay registered as long as a set using them does (the plugin treats a set whose texture is
            // gone as opaque)
            set.lastUsedTime = Time.unscaledTime;
            foreach (TextureEntry texture in set.textures)
                texture.lastUsedTime = Time.unscaledTime;
            return set.id;
        }

        static TextureEntry GetTexture(Texture texture)
        {
            int key = texture.GetInstanceID();
            if (!textures.TryGetValue(key, out TextureEntry entry))
            {
                entry = new TextureEntry { texture = texture, id = nextMeshId++ };
                NativePlugin.RegisterTexture(entry.id, texture.GetNativeTexturePtr());
                textures[key] = entry;
            }

            entry.lastUsedTime = Time.unscaledTime;
            return entry;
        }

        static void ProcessSkinned(SkinnedMeshRenderer renderer, int layerMask, float terrainDistance)
        {
            bool known = sources.TryGetValue(renderer, out Source source);
            if (!SceneSources.IsValidSource(renderer, layerMask, terrainDistance, known)) return;

            SkinnedEntry skin = GetSkinnedEntry(renderer.sharedMesh, ref scanRegistered);
            if (skin == null) return;
            skin.lastUsedTime = Time.unscaledTime;

            Transform[] bones = renderer.bones;
            if (bones == null || bones.Length == 0 || bones.Length != skin.bindposes.Length) return;

            // New mesh (swapped, rebuilt) or bone count: new instance in the plugin
            if (known && (source.skin != skin || source.bones.Length != bones.Length))
            {
                NativePlugin.ReleaseMesh(source.skinnedId);
                sources.Remove(renderer);
                known = false;
            }

            if (!known)
            {
                bool isInternal = SceneSources.IsInternalSpaceObject(renderer);
                source = new Source
                {
                    renderer = renderer,
                    skinned = renderer,
                    skin = skin,
                    isInternal = isInternal,
                    mask = SceneSources.CategoryMask(isInternal, false, true, renderer.gameObject.layer),
                    skinnedId = nextMeshId++,
                    pose = new float[bones.Length * 12],
                };
                NativePlugin.CreateSkinnedInstance(source.skinnedId, skin.id, bones.Length);
                sources[renderer] = source;
            }

            source.bones = bones;
            scanKeep.Add(renderer);
        }

        // Skinned meshes are registered from their CPU copy (SceneSources only accepts readable ones)
        static SkinnedEntry GetSkinnedEntry(Mesh mesh, ref int registered)
        {
            int key = mesh.GetInstanceID();

            if (skinnedMeshes.TryGetValue(key, out SkinnedEntry entry))
            {
                if (entry.signature.Matches(mesh))
                    return entry;

                NativePlugin.ReleaseMesh(entry.id);
                skinnedMeshes.Remove(key);
            }

            if (unsupportedMeshes.Contains(key))
                return null;

            Vector3[] vertices = mesh.vertices;
            BoneWeight[] weights = mesh.boneWeights;
            Matrix4x4[] bindposes = mesh.bindposes;

            if (weights.Length != vertices.Length || bindposes.Length == 0)
            {
                if (unsupportedMeshes.Add(key))
                    Debug.Log($"[KSPRaytracing] Native scene: skinned mesh {mesh.name} has no usable bones ({weights.Length} weights, {bindposes.Length} bindposes)");
                return null;
            }

            var positions = new float[vertices.Length * 3];
            var boneIndices = new int[vertices.Length * 4];
            var boneWeights = new float[vertices.Length * 4];
            for (int v = 0; v < vertices.Length; v++)
            {
                positions[v * 3] = vertices[v].x;
                positions[v * 3 + 1] = vertices[v].y;
                positions[v * 3 + 2] = vertices[v].z;

                BoneWeight w = weights[v];
                boneIndices[v * 4] = w.boneIndex0; boneWeights[v * 4] = w.weight0;
                boneIndices[v * 4 + 1] = w.boneIndex1; boneWeights[v * 4 + 1] = w.weight1;
                boneIndices[v * 4 + 2] = w.boneIndex2; boneWeights[v * 4 + 2] = w.weight2;
                boneIndices[v * 4 + 3] = w.boneIndex3; boneWeights[v * 4 + 3] = w.weight3;
            }

            var indices = new List<int>();
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                mesh.GetIndices(indexScratch, i, true);
                indices.AddRange(indexScratch);
            }

            entry = new SkinnedEntry
            {
                mesh = mesh,
                id = nextMeshId++,
                signature = SceneSources.MeshSignature.From(mesh),
                bindposes = bindposes,
            };

            NativePlugin.RegisterSkinnedMesh(entry.id, positions, boneIndices, boneWeights, vertices.Length, indices.ToArray());
            skinnedMeshes[key] = entry;
            registered++;
            return entry;
        }

        // The registered mesh, registering it (again, with a new id, when it was rebuilt in place) if needed.
        // Null if it can't be used, or isn't on the GPU yet (retried at the next scan).
        static MeshEntry GetMeshEntry(Mesh mesh, bool alphaData, ref int registered, int edgeState = -1)
        {
            int key = mesh.GetInstanceID();

            if (meshes.TryGetValue(key, out MeshEntry entry))
            {
                // Registered again with its UVs when a renderer with alpha cut materials uses it, and when a terrain
                // quad's triangles changed with its edge state
                if (entry.signature.Matches(mesh) && (entry.alphaData || !alphaData) && entry.edgeState == edgeState)
                    return entry;

                alphaData |= entry.alphaData;
                meshes.Remove(key);
            }
            MeshEntry replaced = entry;

            if (unsupportedMeshes.Contains(key))
            {
                if (replaced != null) NativePlugin.ReleaseMesh(replaced.id);
                return null;
            }

            entry = Register(mesh, key, alphaData);
            if (entry != null) entry.edgeState = edgeState;
            if (entry != null)
            {
                meshes[key] = entry;
                registered++;
            }

            // Changed in place: the previous BLAS stays in use until the new one is built (no hole meanwhile), the plugin
            // releases it then
            if (replaced != null)
            {
                if (entry != null) NativePlugin.ReplaceMesh(entry.id, replaced.id);
                else NativePlugin.ReleaseMesh(replaced.id);
            }
            return entry;
        }

        static MeshEntry Register(Mesh mesh, int key, bool alphaData)
        {
            VertexAttributeDescriptor[] attributes = mesh.GetVertexAttributes();
            int positionIndex = Array.FindIndex(attributes, a => a.attribute == VertexAttribute.Position);
            if (positionIndex < 0)
            {
                unsupportedMeshes.Add(key);
                return null;
            }

            int stream = attributes[positionIndex].stream;
            VertexAttributeFormat format = attributes[positionIndex].format;
            int dimension = attributes[positionIndex].dimension;

            int positionFormat;
            if (format == VertexAttributeFormat.Float32 && dimension >= 3) positionFormat = PositionFloat32;
            else if (format == VertexAttributeFormat.Float16 && dimension >= 3) positionFormat = PositionFloat16;
            else
            {
                if (unsupportedMeshes.Add(key))
                    Debug.Log($"[KSPRaytracing] Native scene: mesh {mesh.name} has unsupported positions ({format} x{dimension}, stream {stream})");
                return null;
            }

            // Unity interleaves a stream's attributes in VertexAttribute order, each one dimension * format size
            int stride = 0, positionOffset = -1;
            foreach (var attribute in attributes)
            {
                if (attribute.stream != stream) continue;
                if (attribute.attribute == VertexAttribute.Position) positionOffset = stride;
                stride += FormatSize(attribute.format) * attribute.dimension;
            }

            IntPtr vertexBuffer = mesh.GetNativeVertexBufferPtr(stream);
            IntPtr indexBuffer = mesh.GetNativeIndexBufferPtr();
            if (positionOffset < 0 || vertexBuffer == IntPtr.Zero || indexBuffer == IntPtr.Zero)
                return null;

            int subMeshCount = mesh.subMeshCount;
            var submeshes = new int[subMeshCount * 3];
            for (int i = 0; i < subMeshCount; i++)
            {
                submeshes[i * 3] = (int)mesh.GetIndexStart(i);
                submeshes[i * 3 + 1] = (int)mesh.GetIndexCount(i);
                submeshes[i * 3 + 2] = (int)mesh.GetBaseVertex(i);
            }

            // UV0 for alpha testing: its stream's buffer, stride and offset
            IntPtr uvBuffer = IntPtr.Zero;
            int uvStride = 0, uvOffset = -1, uvFormat = UvNone;
            int uvIndex = alphaData ? Array.FindIndex(attributes, a => a.attribute == VertexAttribute.TexCoord0) : -1;
            if (uvIndex >= 0 && attributes[uvIndex].dimension >= 2 &&
                (attributes[uvIndex].format == VertexAttributeFormat.Float32 || attributes[uvIndex].format == VertexAttributeFormat.Float16))
            {
                int uvStream = attributes[uvIndex].stream;
                foreach (var attribute in attributes)
                {
                    if (attribute.stream != uvStream) continue;
                    if (attribute.attribute == VertexAttribute.TexCoord0) uvOffset = uvStride;
                    uvStride += FormatSize(attribute.format) * attribute.dimension;
                }

                uvBuffer = uvStream == stream ? vertexBuffer : mesh.GetNativeVertexBufferPtr(uvStream);
                if (uvBuffer != IntPtr.Zero && uvOffset >= 0)
                    uvFormat = attributes[uvIndex].format == VertexAttributeFormat.Float16 ? UvFloat16 : UvFloat32;
            }

            int id = nextMeshId++;
            NativePlugin.RegisterMesh(id, vertexBuffer, indexBuffer, mesh.vertexCount, stride, positionOffset, positionFormat,
                                      mesh.indexFormat == IndexFormat.UInt32, submeshes,
                                      uvFormat != UvNone ? uvBuffer : IntPtr.Zero, uvStride, Math.Max(uvOffset, 0), uvFormat, mesh.bounds);

            return new MeshEntry { mesh = mesh, id = id, signature = SceneSources.MeshSignature.From(mesh), alphaData = uvFormat != UvNone };
        }

        static int FormatSize(VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32:
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    return 4;
                case VertexAttributeFormat.Float16:
                case VertexAttributeFormat.UNorm16:
                case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    return 2;
                default:
                    return 1;
            }
        }
    }
}
