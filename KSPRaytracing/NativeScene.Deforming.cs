using System.Collections.Generic;
using UnityEngine;

namespace KSPRaytracing
{
    // Meshes another mod changes the shape of in place, all the time (KSP Tethers' ropes): registering them again at every
    // change would build a new BLAS for each and leave them behind between two scans. They go through the plugin's skinning
    // instead (Skinning.hlsl: refit every frame, with their motion), one bone per vertex: the matrix that takes the vertex as
    // it was registered to where it is now, and its normal with it.
    public static partial class NativeScene
    {
        const int MaxDeformingVertices = 30000;  // 48 bytes each sent per frame they move
        const int DeformingChanges = 2;          // changes seen before a mesh is one of them
        const int DeformingStillFrames = 60;     // once still that long, only looked at every DeformingStillPeriod frames
        const int DeformingStillPeriod = 8;      // or when its bounds change

        class Deforming
        {
            public Mesh mesh;
            public int meshId = -1;        // the plugin's skinned mesh; the instance is Source.skinnedId
            public int vertexCount;
            public long indexCount;
            public Bounds bounds;
            public Vector3[] bindPositions, bindNormals; // as registered (normals null: none)
            public float[] pose;
            public readonly List<Vector3> positions = new List<Vector3>(), normals = new List<Vector3>();
            public Vector3[] sent;         // the last pose's positions
            public int still;              // frames without a change
        }

        static readonly HashSet<int> deformingMeshes = new HashSet<int>();                  // by Mesh instance id
        static readonly Dictionary<int, int> meshChanges = new Dictionary<int, int>();      // the others' changes seen

        static long IndexCountOf(Mesh mesh)
        {
            long count = 0;
            for (int i = 0; i < mesh.subMeshCount; i++) count += (long)mesh.GetIndexCount(i);
            return count;
        }

        // A mesh (not terrain) seen changing over the scans, before it is registered again
        static bool IsDeforming(Mesh mesh)
        {
            int key = mesh.GetInstanceID();
            if (deformingMeshes.Contains(key)) return mesh.vertexCount <= MaxDeformingVertices;
            if (!meshes.TryGetValue(key, out MeshEntry entry) || entry.signature.Matches(mesh)) return false;
            if (!mesh.isReadable || mesh.vertexCount > MaxDeformingVertices) return false;

            meshChanges.TryGetValue(key, out int changes);
            meshChanges[key] = ++changes;
            if (changes < DeformingChanges)
            {
                SceneRenderers.RequestScan(2); // soon enough to tell
                return false;
            }
            meshChanges.Remove(key);
            deformingMeshes.Add(key);
            if (deformingMeshes.Count <= 20)
                Debug.Log($"[KSPRaytracing] Native scene: {mesh.name} ({mesh.vertexCount} vertices) changes shape, followed every frame");
            return true;
        }

        static void SetDeforming(Source source, Mesh mesh)
        {
            source.entry = null;
            if (source.deforming != null && source.deforming.mesh == mesh) return;
            ReleaseOwnMeshes(source);
            source.deforming = new Deforming { mesh = mesh };
        }

        // What a source has registered for itself alone
        static void ReleaseOwnMeshes(Source source)
        {
            if (source.skinnedId >= 0) NativePlugin.ReleaseMesh(source.skinnedId);
            if (source.deforming != null && source.deforming.meshId >= 0) NativePlugin.ReleaseMesh(source.deforming.meshId);
            source.skinnedId = -1;
            source.deforming = null;
        }

        static void RegisterDeforming(Source source, Deforming deforming)
        {
            if (source.skinnedId >= 0) NativePlugin.ReleaseMesh(source.skinnedId);
            if (deforming.meshId >= 0) NativePlugin.ReleaseMesh(deforming.meshId);

            Mesh mesh = deforming.mesh;
            Vector3[] vertices = mesh.vertices, normals = mesh.normals;
            int count = vertices.Length;
            var boneIndices = new int[count * 4];
            var boneWeights = new float[count * 4];
            for (int v = 0; v < count; v++)
            {
                boneIndices[v * 4] = v;
                boneWeights[v * 4] = 1f;
            }
            deforming.vertexCount = count;
            deforming.indexCount = IndexCountOf(mesh);
            deforming.bindPositions = vertices;
            deforming.bindNormals = normals.Length == count ? normals : null;
            deforming.pose = new float[count * 12];
            deforming.sent = new Vector3[count];
            deforming.still = 0;
            deforming.meshId = nextMeshId++;
            RegisterSkinnedData(deforming.meshId, mesh, vertices, boneIndices, boneWeights);
            source.skinnedId = nextMeshId++;
            NativePlugin.CreateSkinnedInstance(source.skinnedId, deforming.meshId, count);
        }

        // Every frame, before the instances are sent. False: nothing to trace
        static bool SendDeformed(Source source)
        {
            Deforming deforming = source.deforming;
            Mesh mesh = deforming.mesh;
            if (mesh == null || mesh.vertexCount == 0 || mesh.vertexCount > MaxDeformingVertices) return false;

            // Longer or shorter: other triangles
            bool changed = mesh.vertexCount != deforming.vertexCount || IndexCountOf(mesh) != deforming.indexCount;
            if (changed) RegisterDeforming(source, deforming);
            else if (deforming.still > DeformingStillFrames && Time.frameCount % DeformingStillPeriod != 0 && mesh.bounds == deforming.bounds) return true;

            deforming.bounds = mesh.bounds;
            mesh.GetVertices(deforming.positions);
            List<Vector3> positions = deforming.positions;
            Vector3[] sent = deforming.sent;
            int count = deforming.vertexCount;
            if (positions.Count != count) return false;
            for (int v = 0; v < count && !changed; v++)
            {
                Vector3 a = positions[v], b = sent[v];
                changed = a.x != b.x || a.y != b.y || a.z != b.z;
            }
            if (changed) deforming.still = 0;
            else if (++deforming.still > 1) return true; // the first still frame is sent: its motion is none

            mesh.GetNormals(deforming.normals);
            List<Vector3> normals = deforming.normals;
            bool turned = deforming.bindNormals != null && normals.Count == count;
            float[] pose = deforming.pose;
            for (int v = 0, o = 0; v < count; v++, o += 12)
            {
                Vector3 p = positions[v];
                sent[v] = p;
                // n b^T: b, the registered normal, becomes n; then the translation that leaves the vertex at p. Without
                // normals the matrix is only that (the plugin keeps its own ones)
                Vector3 n = default, b = default;
                float d = 0f;
                if (turned)
                {
                    n = normals[v];
                    b = deforming.bindNormals[v];
                    Vector3 from = deforming.bindPositions[v];
                    d = b.x * from.x + b.y * from.y + b.z * from.z;
                }
                pose[o] = n.x * b.x; pose[o + 1] = n.x * b.y; pose[o + 2] = n.x * b.z; pose[o + 3] = p.x - n.x * d;
                pose[o + 4] = n.y * b.x; pose[o + 5] = n.y * b.y; pose[o + 6] = n.y * b.z; pose[o + 7] = p.y - n.y * d;
                pose[o + 8] = n.z * b.x; pose[o + 9] = n.z * b.y; pose[o + 10] = n.z * b.z; pose[o + 11] = p.z - n.z * d;
            }
            NativePlugin.SetSkinnedPose(source.skinnedId, pose, count);
            return true;
        }
    }
}
