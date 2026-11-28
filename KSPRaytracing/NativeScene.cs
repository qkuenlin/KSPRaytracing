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
    // Skinned meshes aren't supported yet (M4).
    public static class NativeScene
    {
        // Keep in sync with InstanceData in Plugin.cpp
        [StructLayout(LayoutKind.Sequential)]
        public struct Instance
        {
            public float m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23; // 3x4 object to world
            public int meshId;
            public uint mask;
        }

        // Keep in sync with PositionFormat in Plugin.cpp
        const int PositionFloat32 = 0, PositionFloat16 = 1;

        class MeshEntry
        {
            public Mesh mesh;
            public int id;
            public SceneSources.MeshSignature signature;
            public int lastUsedScan;
        }

        class Source
        {
            public Renderer renderer;
            public MeshEntry entry;
            public bool isInternal;
            public uint mask;
        }

        const int ScanInterval = 30;      // frames between scans of the scene for new/changed objects
        const int UnusedMeshScans = 4;    // scans a mesh stays registered without instances (terrain quads come and go)
        const int LogInterval = 300;

        static readonly Dictionary<Renderer, Source> sources = new Dictionary<Renderer, Source>();
        static readonly Dictionary<int, MeshEntry> meshes = new Dictionary<int, MeshEntry>(); // by Mesh instance id
        static readonly HashSet<int> unsupportedMeshes = new HashSet<int>();
        static readonly HashSet<Renderer> scanKeep = new HashSet<Renderer>();
        static readonly List<Renderer> scanRemove = new List<Renderer>();
        static readonly List<int> meshRemove = new List<int>();

        static Instance[] instances = new Instance[1024];
        static int users, lastUpdateFrame = -1, lastScanFrame = -1000, lastLogFrame = -1000, scanCount, nextMeshId = 1;
        static readonly System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();

        public static void AddUser() => users++;

        public static void RemoveUser()
        {
            users = Mathf.Max(0, users - 1);
            if (users == 0)
                Release();
        }

        static void Release()
        {
            foreach (var entry in meshes.Values)
                NativePlugin.ReleaseMesh(entry.id);

            meshes.Clear();
            sources.Clear();
            unsupportedMeshes.Clear();
            NativePlugin.SetInstances(instances, 0);
            lastUpdateFrame = -1;
            lastScanFrame = -1000;
        }

        // Called by every camera, does the work once per frame
        public static void Update(int layerMask, float terrainDistance, Camera camera)
        {
            if (lastUpdateFrame == Time.frameCount) return;
            lastUpdateFrame = Time.frameCount;

            if (Time.frameCount - lastScanFrame >= ScanInterval)
                Scan(layerMask, terrainDistance, camera);

            int count = 0;
            foreach (var source in sources.Values)
            {
                Renderer renderer = source.renderer;
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (!TryGetTransform(source, out Matrix4x4 m)) continue;

                if (count == instances.Length)
                    Array.Resize(ref instances, count * 2);

                instances[count++] = new Instance
                {
                    m00 = m.m00, m01 = m.m01, m02 = m.m02, m03 = m.m03,
                    m10 = m.m10, m11 = m.m11, m12 = m.m12, m13 = m.m13,
                    m20 = m.m20, m21 = m.m21, m22 = m.m22, m23 = m.m23,
                    meshId = source.entry.id,
                    mask = source.mask,
                };
            }

            NativePlugin.SetInstances(instances, count);
        }

        static bool TryGetTransform(Source source, out Matrix4x4 transform)
        {
            if (!source.isInternal)
            {
                transform = source.renderer.localToWorldMatrix;
                return true;
            }

            // IVA: KSP's internal space mapped into the world
            if (InternalSpace.Instance == null || FlightGlobals.ActiveVessel == null)
            {
                transform = Matrix4x4.identity;
                return false;
            }

            Transform t = source.renderer.transform;
            transform = Matrix4x4.TRS(InternalSpace.InternalToWorld(t.position), InternalSpace.InternalToWorld(t.rotation), t.lossyScale);
            return true;
        }

        static void Scan(int layerMask, float terrainDistance, Camera camera)
        {
            lastScanFrame = Time.frameCount;
            scanCount++;
            stopwatch.Restart();

            SceneSources.BeginScan(camera);

            int registered = 0;
            scanKeep.Clear();

            foreach (var renderer in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
            {
                bool known = sources.TryGetValue(renderer, out Source source);
                if (!SceneSources.IsValidSource(renderer, layerMask, terrainDistance, known)) continue;

                Mesh mesh = SceneSources.GetSourceMesh(renderer, out _);
                MeshEntry entry = GetMeshEntry(mesh, ref registered);
                if (entry == null) continue;
                entry.lastUsedScan = scanCount;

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
                scanKeep.Add(renderer);
            }

            scanRemove.Clear();
            foreach (var renderer in sources.Keys)
                if (!scanKeep.Contains(renderer)) scanRemove.Add(renderer);
            foreach (var renderer in scanRemove)
                sources.Remove(renderer);

            // Meshes destroyed, or without instances for a while
            meshRemove.Clear();
            foreach (var kv in meshes)
                if (kv.Value.mesh == null || scanCount - kv.Value.lastUsedScan >= UnusedMeshScans) meshRemove.Add(kv.Key);
            foreach (int key in meshRemove)
            {
                NativePlugin.ReleaseMesh(meshes[key].id);
                meshes.Remove(key);
            }

            SceneSources.PruneSourceInfos();

            if (Time.frameCount - lastLogFrame >= LogInterval)
            {
                lastLogFrame = Time.frameCount;
                Debug.Log($"[KSPRaytracing] Native scene: {sources.Count} instances, {meshes.Count} meshes ({registered} new, " +
                          $"{meshRemove.Count} released, {unsupportedMeshes.Count} unsupported), scan {stopwatch.Elapsed.TotalMilliseconds:F1} ms");
            }
        }

        // The registered mesh, registering it (again, with a new id, when it was rebuilt in place) if needed.
        // Null if it can't be used, or isn't on the GPU yet (retried at the next scan).
        static MeshEntry GetMeshEntry(Mesh mesh, ref int registered)
        {
            int key = mesh.GetInstanceID();

            if (meshes.TryGetValue(key, out MeshEntry entry))
            {
                if (entry.signature.Matches(mesh))
                    return entry;

                NativePlugin.ReleaseMesh(entry.id);
                meshes.Remove(key);
            }

            if (unsupportedMeshes.Contains(key))
                return null;

            entry = Register(mesh, key);
            if (entry != null)
            {
                meshes[key] = entry;
                registered++;
            }
            return entry;
        }

        static MeshEntry Register(Mesh mesh, int key)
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

            int id = nextMeshId++;
            NativePlugin.RegisterMesh(id, vertexBuffer, indexBuffer, mesh.vertexCount, stride, positionOffset, positionFormat,
                                      mesh.indexFormat == IndexFormat.UInt32, submeshes);

            return new MeshEntry { mesh = mesh, id = id, signature = SceneSources.MeshSignature.From(mesh) };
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
