using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KSPRaytracing
{
    // Where NativeScene's candidate renderers come from, without searching the whole scene on every scan
    // (FindObjectsOfType took 2+ ms on the main thread for ~4000 renderers, and Unity's scene API can't run on another
    // thread):
    // - loaded vessels (parts, EVA kerbals, flags, debris, clamps): one cached list per vessel, refreshed on KSP's
    //   vessel and part events
    // - IVA: InternalSpace, refreshed on camera and vessel changes
    // - editors: the ship and the part being held, refreshed on editor events
    // - terrain: the leaf quads of every PQS quadtree, walked on every scan (managed fields only, cheap)
    // - everything else (KSC buildings, scenery): a full snapshot at scene load, again a bit later, and when cities
    //   or KSC buildings change
    // - objects that appear on their own in between (KSP Tethers' ropes): the scene's new root objects, looked for on every
    //   scan
    // One cached group is also refreshed per scan in turn, in case an event was missed. CheckAgainstFullScan logs the
    // valid renderers this collection misses.
    //
    // Parts aren't parented to each other in flight (they're joined by physics joints), only in the editors: vessels
    // and ships are walked part by part, each part's own transforms without descending into other parts.
    public static class SceneRenderers
    {
        class Group
        {
            public Transform root;  // whole hierarchy (IVA), or
            public List<Part> parts; // each part's own transforms (vessels, editor ship)
            public readonly List<MeshRenderer> meshes = new List<MeshRenderer>();
            public readonly List<SkinnedMeshRenderer> skinned = new List<SkinnedMeshRenderer>();
            public readonly List<MeshRenderer> haze = new List<MeshRenderer>(); // the engines' (of meshes)
            public bool dirty = true;
        }

        const int SnapshotDelayFrames = 120;      // second snapshot after a scene load, once everything spawned
        const int CitySnapshotDelayFrames = 30;
        // Another body's surface features (the Mun's craters...) spawn when it becomes the dominant body, over a while
        static readonly int[] BodySnapshotDelayFrames = { 30, 300 };
        const int CheckDelayFrames = 300;         // full scan check after a scene load

        // Keys: Vessel, InternalSpace, ShipConstruct (editor ship), Part (part held in the editor)
        static readonly Dictionary<object, Group> groups = new Dictionary<object, Group>();
        static readonly List<object> groupOrder = new List<object>();
        static readonly List<object> groupRemove = new List<object>();
        static readonly HashSet<object> groupSeen = new HashSet<object>();
        static int roundRobin;

        static readonly List<MeshRenderer> snapshotMeshes = new List<MeshRenderer>();
        static readonly List<SkinnedMeshRenderer> snapshotSkinned = new List<SkinnedMeshRenderer>();
        static readonly List<int> snapshotFrames = new List<int>();

        // Objects made since the last snapshot, not under another one of the scene's
        static readonly List<MeshRenderer> strays = new List<MeshRenderer>();
        static readonly List<MeshRenderer> strayScratch = new List<MeshRenderer>();
        static readonly List<GameObject> rootScratch = new List<GameObject>();
        static HashSet<int> knownRoots = new HashSet<int>(), currentRoots = new HashSet<int>(); // by instance id
        static bool rootsKnown; // false: the next scan's are all in the snapshot

        // Scans requested by events (new vessels, EVA, flags, decoupling...): the next frame, and again a bit later for
        // renderers that spawn after the event
        const int LateScanDelayFrames = 10;
        static readonly List<int> scanFrames = new List<int>();
        static PQS[] spheres = new PQS[0];
        static int checkFrame = -1;

        // KSP's GameEvents need instance methods (they read the delegate's target)
        static EventListener listener;

        static readonly HashSet<Transform> partTransforms = new HashSet<Transform>();
        static readonly List<MeshRenderer> meshScratch = new List<MeshRenderer>();
        static readonly List<SkinnedMeshRenderer> skinnedScratch = new List<SkinnedMeshRenderer>();

        // Stats
        public static int GroupCount => groups.Count;
        public static int SnapshotCount => snapshotMeshes.Count + snapshotSkinned.Count;
        public static int TerrainCount { get; private set; }
        public static double LastSnapshotMs { get; private set; }

        // ------------------------------------------------------------------------------------------------------------
        // Events

        class EventListener
        {
            public void Register()
            {
                GameEvents.onLevelWasLoaded.Add(OnLevelWasLoaded);
                SceneManager.sceneLoaded += OnUnitySceneLoaded;
                GameEvents.onDominantBodyChange.Add(OnDominantBodyChange);
                GameEvents.OnPQSCityLoaded.Add(OnCityChanged);
                GameEvents.OnPQSCityUnloaded.Add(OnCityChanged);
                GameEvents.OnKSCStructureCollapsed.Add(OnStructureChanged);
                GameEvents.OnKSCStructureRepaired.Add(OnStructureChanged);
                GameEvents.OnKSCFacilityUpgraded.Add(OnFacilityUpgraded);

                GameEvents.onVesselCreate.Add(OnVessel);
                GameEvents.onVesselLoaded.Add(OnVessel);
                GameEvents.onVesselGoOffRails.Add(OnVessel);
                GameEvents.onVesselWasModified.Add(OnVessel);
                GameEvents.onVesselPartCountChanged.Add(OnVessel);
                GameEvents.onFlagPlant.Add(OnVessel);
                GameEvents.onPartDeCoupleComplete.Add(OnPart);
                GameEvents.onPartUndockComplete.Add(OnPart);
                GameEvents.onFairingsDeployed.Add(OnPart);
                GameEvents.onPartUnpack.Add(OnPart);
                GameEvents.onVariantApplied.Add(OnVariantApplied);
                GameEvents.onVesselChange.Add(OnVesselChange);
                GameEvents.OnCameraChange.Add(OnCameraChange);

                GameEvents.onEditorShipModified.Add(OnEditorShip);
                GameEvents.onEditorPartEvent.Add(OnEditorPartEvent);
                GameEvents.onEditorVariantApplied.Add(OnVariantApplied);
                GameEvents.onEditorLoad.Add(OnEditorLoad);
            }

            public void Unregister()
            {
                GameEvents.onLevelWasLoaded.Remove(OnLevelWasLoaded);
                SceneManager.sceneLoaded -= OnUnitySceneLoaded;
                GameEvents.onDominantBodyChange.Remove(OnDominantBodyChange);
                GameEvents.OnPQSCityLoaded.Remove(OnCityChanged);
                GameEvents.OnPQSCityUnloaded.Remove(OnCityChanged);
                GameEvents.OnKSCStructureCollapsed.Remove(OnStructureChanged);
                GameEvents.OnKSCStructureRepaired.Remove(OnStructureChanged);
                GameEvents.OnKSCFacilityUpgraded.Remove(OnFacilityUpgraded);

                GameEvents.onVesselCreate.Remove(OnVessel);
                GameEvents.onVesselLoaded.Remove(OnVessel);
                GameEvents.onVesselGoOffRails.Remove(OnVessel);
                GameEvents.onVesselWasModified.Remove(OnVessel);
                GameEvents.onVesselPartCountChanged.Remove(OnVessel);
                GameEvents.onFlagPlant.Remove(OnVessel);
                GameEvents.onPartDeCoupleComplete.Remove(OnPart);
                GameEvents.onPartUndockComplete.Remove(OnPart);
                GameEvents.onFairingsDeployed.Remove(OnPart);
                GameEvents.onPartUnpack.Remove(OnPart);
                GameEvents.onVariantApplied.Remove(OnVariantApplied);
                GameEvents.onVesselChange.Remove(OnVesselChange);
                GameEvents.OnCameraChange.Remove(OnCameraChange);

                GameEvents.onEditorShipModified.Remove(OnEditorShip);
                GameEvents.onEditorPartEvent.Remove(OnEditorPartEvent);
                GameEvents.onEditorVariantApplied.Remove(OnVariantApplied);
                GameEvents.onEditorLoad.Remove(OnEditorLoad);
            }

            void OnLevelWasLoaded(GameScenes scene) => SceneRenderers.OnLevelWasLoaded();
            // Unity scenes arriving without a KSP level load, or after it (the editors' buildings when switching between
            // the VAB and the SPH): their renderers in the next snapshots
            void OnUnitySceneLoaded(Scene scene, LoadSceneMode mode)
            {
                RequestSnapshot(1);
                RequestSnapshot(SnapshotDelayFrames);
            }
            void OnCityChanged(CelestialBody body, string name) => RequestSnapshot(CitySnapshotDelayFrames);
            void OnDominantBodyChange(GameEvents.FromToAction<CelestialBody, CelestialBody> change)
            {
                foreach (int delay in BodySnapshotDelayFrames) RequestSnapshot(delay);
            }
            void OnStructureChanged(DestructibleBuilding building) => RequestSnapshot(CitySnapshotDelayFrames);
            void OnFacilityUpgraded(Upgradeables.UpgradeableFacility facility, int level) => RequestSnapshot(CitySnapshotDelayFrames);
            void OnVessel(Vessel vessel) => MarkDirty(vessel);
            void OnPart(Part part) => MarkDirty(part);
            void OnVariantApplied(Part part, PartVariant variant) => MarkDirty(part);
            void OnVesselChange(Vessel vessel) => MarkDirty(InternalSpace.Instance);
            void OnCameraChange(CameraManager.CameraMode mode) => MarkDirty(InternalSpace.Instance);
            void OnEditorShip(ShipConstruct ship) => MarkEditorDirty();
            void OnEditorPartEvent(ConstructionEventType type, Part part) => MarkEditorDirty();
            void OnEditorLoad(ShipConstruct ship, KSP.UI.Screens.CraftBrowserDialog.LoadType type) => MarkEditorDirty();
        }

        public static void Register()
        {
            if (listener != null) return;

            listener = new EventListener();
            listener.Register();
            OnLevelWasLoaded();
        }

        public static void Unregister()
        {
            if (listener == null) return;

            listener.Unregister();
            listener = null;
            Clear();
        }

        static void Clear()
        {
            groups.Clear();
            groupOrder.Clear();
            snapshotMeshes.Clear();
            snapshotSkinned.Clear();
            snapshotFrames.Clear();
            strays.Clear();
            rootsKnown = false;
            scanFrames.Clear();
            spheres = new PQS[0];
        }

        static void OnLevelWasLoaded()
        {
            Clear();
            detachedDirty = true;
            NativeScene.OnSceneLoaded();
            snapshotFrames.Add(Time.frameCount);
            snapshotFrames.Add(Time.frameCount + SnapshotDelayFrames);
            checkFrame = Time.frameCount + CheckDelayFrames;
        }

        static void RequestSnapshot(int delay)
        {
            snapshotFrames.Add(Time.frameCount + delay);
            RequestScan(delay);
        }

        // Events can come in bursts (a part unpacked per part of a vessel): one request per frame
        public static void RequestScan(int delay = 1)
        {
            int frame = Time.frameCount + delay;
            if (!scanFrames.Contains(frame)) scanFrames.Add(frame);
            if (!scanFrames.Contains(frame + LateScanDelayFrames)) scanFrames.Add(frame + LateScanDelayFrames);
        }

        // True when an event asked for a scan that is due now (consumed)
        public static bool ConsumeScanRequest()
        {
            bool due = false;
            for (int i = scanFrames.Count - 1; i >= 0; i--)
            {
                if (Time.frameCount >= scanFrames[i])
                {
                    scanFrames.RemoveAt(i);
                    due = true;
                }
            }
            return due;
        }

        static void MarkDirty(object key)
        {
            if (key != null && groups.TryGetValue(key, out Group group)) group.dirty = true;
            RequestScan(); // also for new vessels, which get their group at the next scan
        }

        static void MarkDirty(Part part)
        {
            if (part == null) return;
            MarkDirty(part.vessel);
            if (HighLogic.LoadedSceneIsEditor) MarkEditorDirty();
        }

        static void MarkEditorDirty()
        {
            foreach (var kv in groups)
                if (kv.Key is ShipConstruct || kv.Key is Part) kv.Value.dirty = true;
            detachedDirty = true;
            RequestScan();
        }

        // Editors: parts left detached (neither the ship nor held), each the root of its own assembly. Found by a search
        // of the scene's parts when the editor changes (on layer 1 meanwhile, so not in the snapshot either); the part
        // list icons (UI layers) aren't parts of the scene.
        static readonly List<Part> detachedParts = new List<Part>();
        internal static List<Part> DetachedParts => detachedParts;
        static bool detachedDirty = true;

        static void FindDetachedParts(ShipConstruct ship, Part held)
        {
            detachedDirty = false;
            detachedParts.Clear();
            foreach (Part part in Object.FindObjectsOfType<Part>())
            {
                if (part == null || part.parent != null || part == held) continue;
                int layer = part.gameObject.layer;
                if (layer == 5 || layer == 25) continue;
                if (ship != null && ship.parts.Contains(part)) continue;
                detachedParts.Add(part);
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Collection

        // The candidates of a scan (renderers may be null, disabled or invalid: NativeScene checks them)
        public static void Collect(List<MeshRenderer> meshes, List<SkinnedMeshRenderer> skinned, bool includeSkinned)
        {
            meshes.Clear();
            skinned.Clear();

            TakeDueSnapshots();
            FindStrays();

            // Cached groups for what exists now (first: what changes, new objects are checked in a scan's first frame)
            groupSeen.Clear();
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ready)
            {
                foreach (Vessel vessel in FlightGlobals.VesselsLoaded)
                    if (vessel != null) UseGroup(vessel, null, vessel.parts);

                if (InternalSpace.Instance != null)
                    UseGroup(InternalSpace.Instance, InternalSpace.Instance.transform, null);
            }
            else if (HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null)
            {
                ShipConstruct ship = EditorLogic.fetch.ship;
                if (ship != null) UseGroup(ship, null, ship.parts);

                // Held part and the parts attached to it (parented to it in the editor), not in the ship meanwhile
                Part selected = EditorLogic.SelectedPart;
                if (selected != null && (ship == null || !ship.parts.Contains(selected)))
                    UseGroup(selected, selected.transform, null);

                if (detachedDirty) FindDetachedParts(ship, selected);
                foreach (Part part in detachedParts)
                    if (part != null && part != selected && part.parent == null)
                        UseGroup(part, part.transform, null);
            }

            // Groups gone (vessels unloaded or destroyed, parts dropped)
            groupRemove.Clear();
            foreach (var key in groupOrder)
                if (!groupSeen.Contains(key)) groupRemove.Add(key);
            foreach (var key in groupRemove)
            {
                groups.Remove(key);
                groupOrder.Remove(key);
            }

            // One group refreshed per scan in turn, the dirty ones now
            if (groupOrder.Count > 0)
                groups[groupOrder[roundRobin++ % groupOrder.Count]].dirty = true;

            foreach (var key in groupOrder)
            {
                Group group = groups[key];
                if (group.dirty) Refresh(group);
                meshes.AddRange(group.meshes);
                if (includeSkinned) skinned.AddRange(group.skinned);
            }

            meshes.AddRange(snapshotMeshes);
            meshes.AddRange(strays);
            if (includeSkinned) skinned.AddRange(snapshotSkinned);

            // Terrain
            int terrainStart = meshes.Count;
            foreach (PQS sphere in spheres)
            {
                if (sphere == null || !sphere.isActive || sphere.quads == null) continue;
                foreach (PQ quad in sphere.quads)
                    AddLeafQuads(quad, meshes);
            }
            TerrainCount = meshes.Count - terrainStart;

            if (checkFrame >= 0 && Time.frameCount >= checkFrame)
            {
                checkFrame = -1;
                CheckAgainstFullScan(meshes, skinned, includeSkinned);
            }
        }

        // The parts' heat haze (TransparentLayers), by its shader: Waterfall's effects, on or off
        const string HazeShader = "Waterfall/Distortion (Dynamic)";
        static readonly Dictionary<Shader, bool> hazeShaders = new Dictionary<Shader, bool>();

        public static void CollectHaze(List<MeshRenderer> result)
        {
            result.Clear();
            foreach (Group group in groups.Values) result.AddRange(group.haze);
        }

        static void FindHaze(Group group)
        {
            group.haze.Clear();
            foreach (MeshRenderer renderer in group.meshes)
            {
                if (renderer == null) continue;
                Material material = renderer.sharedMaterial;
                Shader shader = material != null ? material.shader : null;
                if (shader == null) continue;
                // Its name once: each time a new string
                if (!hazeShaders.TryGetValue(shader, out bool haze)) hazeShaders[shader] = haze = shader.name == HazeShader;
                if (haze) group.haze.Add(renderer);
            }
        }

        static void UseGroup(object key, Transform root, List<Part> parts)
        {
            groupSeen.Add(key);

            if (!groups.TryGetValue(key, out Group group))
            {
                group = new Group();
                groups[key] = group;
                groupOrder.Add(key);
            }

            group.root = root;
            group.parts = parts;
        }

        static void Refresh(Group group)
        {
            group.dirty = false;
            group.meshes.Clear();
            group.skinned.Clear();

            // Inactive ones too: parts and variants toggle objects, the checks skip them while they're inactive
            if (group.root != null)
            {
                group.root.GetComponentsInChildren(true, group.meshes);
                group.root.GetComponentsInChildren(true, group.skinned);
            }

            if (group.parts != null)
            {
                partTransforms.Clear();
                foreach (Part part in group.parts)
                    if (part != null) partTransforms.Add(part.transform);

                foreach (Part part in group.parts)
                    if (part != null) AddPartRenderers(part.transform, group);
                FindHaze(group);
            }
        }

        // A part's own transforms: stops at other parts (children of this one in the editors)
        static void AddPartRenderers(Transform transform, Group group)
        {
            transform.GetComponents(meshScratch);
            group.meshes.AddRange(meshScratch);
            transform.GetComponents(skinnedScratch);
            group.skinned.AddRange(skinnedScratch);

            for (int i = 0; i < transform.childCount; i++)
            {
                Transform child = transform.GetChild(i);
                if (!partTransforms.Contains(child))
                    AddPartRenderers(child, group);
            }
        }

        static void AddLeafQuads(PQ quad, List<MeshRenderer> meshes)
        {
            if (quad == null) return;

            if (quad.isSubdivided && quad.subNodes != null)
            {
                foreach (PQ child in quad.subNodes)
                    AddLeafQuads(child, meshes);
            }
            else if (quad.meshRenderer != null)
            {
                meshes.Add(quad.meshRenderer);

                // Parallax's subdivided copy of a quad near the vessel: a child with its own renderer (the quad itself
                // is then hidden with Parallax's discard material, see SceneSources)
                Transform transform = quad.transform;
                for (int i = 0; i < transform.childCount; i++)
                {
                    var renderer = transform.GetChild(i).GetComponent<MeshRenderer>();
                    if (renderer != null) meshes.Add(renderer);
                }
            }
        }

        static void TakeDueSnapshots()
        {
            bool due = false;
            for (int i = snapshotFrames.Count - 1; i >= 0; i--)
            {
                if (Time.frameCount >= snapshotFrames[i])
                {
                    snapshotFrames.RemoveAt(i);
                    due = true;
                }
            }
            if (!due) return;

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            snapshotMeshes.Clear();
            foreach (var renderer in Object.FindObjectsOfType<MeshRenderer>())
                if (KeepInSnapshot(renderer)) snapshotMeshes.Add(renderer);
            snapshotSkinned.Clear();
            foreach (var renderer in Object.FindObjectsOfType<SkinnedMeshRenderer>())
                if (KeepInSnapshot(renderer)) snapshotSkinned.Add(renderer);
            spheres = Object.FindObjectsOfType<PQS>();
            strays.Clear(); // in it now
            rootsKnown = false;
            LastSnapshotMs = stopwatch.Elapsed.TotalMilliseconds;
        }

        static void FindStrays()
        {
            for (int i = strays.Count - 1; i >= 0; i--)
                if (strays[i] == null) strays.RemoveAt(i);

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return;
            scene.GetRootGameObjects(rootScratch);
            currentRoots.Clear();
            foreach (GameObject root in rootScratch)
            {
                int id = root.GetInstanceID();
                currentRoots.Add(id);
                if (!rootsKnown || knownRoots.Contains(id) || root.GetComponent<Part>() != null) continue;
                root.GetComponentsInChildren(true, strayScratch);
                foreach (MeshRenderer renderer in strayScratch)
                {
                    if (!KeepInSnapshot(renderer)) continue;
                    strays.Add(renderer);
                    RequestScan(3); // whether it changes shape (NativeScene.Deforming.cs)
                }
            }
            rootsKnown = true;
            var previous = knownRoots;
            knownRoots = currentRoots;
            currentRoots = previous;
            rootScratch.Clear();
            strayScratch.Clear();
        }

        // The snapshot only keeps what no other source covers and that can ever be used: terrain comes from the quadtree
        // walk, parts from the vessel and editor groups, IVA from InternalSpace, other layers are never traced
        static bool KeepInSnapshot(Renderer renderer)
        {
            if (renderer == null) return false;

            int layer = renderer.gameObject.layer;
            if ((NativeScene.LastLayerMask & (1 << layer)) == 0) return false;
            if (SceneSources.IsTerrain(renderer)) return false;
            return renderer.GetComponentInParent<Part>() == null;
        }

        // Debug: valid renderers a full scene search finds that the collection above misses, logged by name
        public static void RequestCheck() => checkFrame = Time.frameCount;

        static void CheckAgainstFullScan(List<MeshRenderer> meshes, List<SkinnedMeshRenderer> skinned, bool includeSkinned)
        {
            var collected = new HashSet<Renderer>();
            foreach (var renderer in meshes) if (renderer != null) collected.Add(renderer);
            foreach (var renderer in skinned) if (renderer != null) collected.Add(renderer);

            var missed = new List<string>();
            int missedCount = 0;

            // Every renderer left out, by the filter that rejected it, with a few names
            var rejected = new Dictionary<string, List<string>>();
            var rejectedCounts = new Dictionary<string, int>();

            string Describe(Renderer renderer) =>
                $"{renderer.name} (layer {renderer.gameObject.layer}, parent {(renderer.transform.parent != null ? renderer.transform.parent.name : "none")})";

            void Check(Renderer renderer)
            {
                if (renderer == null) return;

                string reason = SceneSources.RejectionReason(renderer, NativeScene.LastLayerMask, NativeScene.LastTerrainDistance);
                if (reason != null)
                {
                    if (reason == "renderer disabled" || reason == "inactive") return;
                    rejectedCounts[reason] = rejectedCounts.TryGetValue(reason, out int n) ? n + 1 : 1;
                    if (!rejected.TryGetValue(reason, out var names)) rejected[reason] = names = new List<string>();
                    if (names.Count < 6) names.Add(Describe(renderer));
                    return;
                }

                if (collected.Contains(renderer)) return;

                missedCount++;
                if (missed.Count < 20)
                    missed.Add(Describe(renderer));
            }

            foreach (var renderer in Object.FindObjectsOfType<MeshRenderer>()) Check(renderer);
            if (includeSkinned)
                foreach (var renderer in Object.FindObjectsOfType<SkinnedMeshRenderer>()) Check(renderer);

            foreach (var entry in rejectedCounts.OrderByDescending(e => e.Value))
                Debug.Log($"[KSPRaytracing] Scene renderers check: {entry.Value} left out: {entry.Key}, e.g. {string.Join(", ", rejected[entry.Key])}");

            if (missedCount == 0)
                Debug.Log($"[KSPRaytracing] Scene renderers check: nothing missed ({collected.Count} collected)");
            else
                Debug.LogWarning($"[KSPRaytracing] Scene renderers check: {missedCount} valid renderers missed ({collected.Count} collected), e.g. " +
                                 string.Join(", ", missed));
        }
    }
}
