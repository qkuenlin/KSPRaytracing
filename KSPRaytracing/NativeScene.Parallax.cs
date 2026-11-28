using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KSPRaytracing
{
    // Parallax Continued scatters (trees, rocks...) in the native ray tracing world. Parallax draws them with indirect
    // instancing, no renderers: their instances live in per quad GPU buffers (ScatterData.outputScatterDataBuffer,
    // PositionData: quad local position, scale, rotation, triangle index), written once when a quad's scatter is
    // distributed. Each such buffer becomes a scatter group in the plugin: read back once and turned into quad relative
    // instance matrices with Parallax's own transform (see Evaluate in its TerrainScatters.compute), placed every frame
    // with the quad's current transform. Small scatters (grass) are left out. Everything through reflection: no
    // dependency on Parallax, nothing happens without it.
    public static partial class NativeScene
    {
        // Scatter instances smaller than this (mesh diameter times their scale, meters) are left out by the plugin:
        // Parallax meshes are authored large and scaled down per instance, only the instances tell their real size
        public static float ParallaxMinScatterSize
        {
            get => parallaxMinScatterSize;
            set
            {
                parallaxMinScatterSize = value;
                NativePlugin.SetScatterMinSize(value);
            }
        }
        static float parallaxMinScatterSize = 1f;

        // Scatter types drawn closer than this (their distribution range, meters) are left out entirely: ground clutter
        // (grass, ferns, flowers: clumps several meters wide, range 200-400 m, millions of instances) vs trees (range
        // 10 km, a few thousand)
        public static float ParallaxMinScatterRange = 1000f;

        // Scatter quads farther than this from the camera are left out (never beyond the terrain range)
        public static float ParallaxMaxDistance = 7500f;

        class ScatterGroup
        {
            public object scatterData;
            public object buffer;      // the ComputeBuffer it was read from: a new one means redistributed
            public int id;
            public PQ quad;
            public MeshEntry mesh;
            public int materialSet;
            public Mesh sourceMesh;
            public Material material;
            public Source pickSource;  // pick tool label
        }

        class ParallaxReflection
        {
            public FieldInfo scatterQuadData;                                                     // ScatterComponent, static Dictionary<PQ, ScatterSystemQuadData>
            public FieldInfo quadQuad, quadScatters, quadRuntimePlanetNormal;                     // ScatterSystemQuadData
            public FieldInfo dataBuffer, dataRealCount, dataScatter, dataRenderer, dataCleaned, dataPaused; // ScatterData
            public FieldInfo rendererMesh, rendererMaterial, rendererScatter;                     // ScatterRenderer
            public FieldInfo scatterName, scatterDistribution, distributionAlign;                 // Scatter, distributionParams
            public FieldInfo managerInstance, managerRenderers, sharedParent;                     // ScatterManager, SharedScatter
        }

        static ParallaxReflection parallax;
        static bool parallaxChecked;
        static readonly Dictionary<object, ScatterGroup> scatterGroups = new Dictionary<object, ScatterGroup>();
        static readonly HashSet<object> scatterSeen = new HashSet<object>();
        static readonly List<object> scatterRemove = new List<object>();
        static readonly Dictionary<string, bool> scatterTypeIncluded = new Dictionary<string, bool>();

        // Shared scatters (e.g. a tree's canopy) reuse their parent's instances with their own mesh and material, and
        // have no per quad data of their own: one more group per shared renderer, on the parent's buffer
        static readonly Dictionary<object, List<object>> sharedRenderers = new Dictionary<object, List<object>>();
        static readonly List<object> scatterRenderersScratch = new List<object>();
        static bool loggedPlanetNormal;
        static readonly HashSet<string> loggedScatterMaterials = new HashSet<string>();

        public static int ScatterGroupCount => scatterGroups.Count;

        const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        static FieldInfo Field(Type type, string name, BindingFlags flags = AnyInstance)
        {
            FieldInfo field = type?.GetField(name, flags);
            if (field == null)
                Debug.LogWarning($"[KSPRaytracing] Parallax: field {type?.Name}.{name} not found, scatters not ray traced");
            return field;
        }

        // Parallax's types and fields, once; null without Parallax or when its layout changed
        static ParallaxReflection GetParallax()
        {
            if (parallaxChecked) return parallax;
            parallaxChecked = true;

            var assembly = AssemblyLoader.loadedAssemblies.FirstOrDefault(a => a.assembly.GetType("Parallax.ScatterComponent") != null)?.assembly;
            if (assembly == null) return null;

            Type component = assembly.GetType("Parallax.ScatterComponent");
            Type quadData = assembly.GetType("Parallax.ScatterSystemQuadData");
            Type scatterData = assembly.GetType("Parallax.ScatterData");
            Type renderer = assembly.GetType("Parallax.ScatterRenderer");
            Type scatter = assembly.GetType("Parallax.Scatter");
            Type sharedScatter = assembly.GetType("Parallax.SharedScatter");
            Type manager = assembly.GetType("Parallax.ScatterManager");

            var p = new ParallaxReflection
            {
                scatterQuadData = Field(component, "scatterQuadData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
                quadQuad = Field(quadData, "quad"),
                quadScatters = Field(quadData, "quadScatters"),
                quadRuntimePlanetNormal = Field(quadData, "runtimePlanetNormal"),
                dataBuffer = Field(scatterData, "outputScatterDataBuffer"),
                dataRealCount = Field(scatterData, "realCount"),
                dataScatter = Field(scatterData, "scatter"),
                dataRenderer = Field(scatterData, "scatterRenderer"),
                dataCleaned = Field(scatterData, "cleaned"),
                dataPaused = Field(scatterData, "paused"),
                rendererMesh = Field(renderer, "meshLOD0"),
                rendererMaterial = Field(renderer, "instancedMaterialLOD0"),
                rendererScatter = Field(renderer, "scatter"),
                managerInstance = Field(manager, "Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
                managerRenderers = Field(manager, "scatterRenderers"),
                sharedParent = Field(sharedScatter, "parent"),
                scatterName = Field(scatter, "scatterName"),
                scatterDistribution = Field(scatter, "distributionParams"),
            };

            Type distribution = p.scatterDistribution?.FieldType;
            p.distributionAlign = distribution?.GetField("alignToTerrainNormal", AnyInstance); // optional

            bool complete = p.scatterQuadData != null && p.quadQuad != null && p.quadScatters != null && p.quadRuntimePlanetNormal != null &&
                            p.dataBuffer != null && p.dataRealCount != null && p.dataScatter != null && p.dataRenderer != null &&
                            p.rendererMesh != null && p.rendererMaterial != null && p.scatterName != null;

            parallax = complete ? p : null;
            Debug.Log("[KSPRaytracing] Parallax Continued " + (complete ? "found, its scatters are ray traced" : "found, but its scatter layout isn't supported"));
            return parallax;
        }

        static bool IsTrue(FieldInfo field, object target) => field != null && field.GetValue(target) is bool b && b;

        // During scans: scatter groups for the distributed scatters of every quad, released when they go
        static Vector3 lastScanCameraPosition;
        static readonly List<KeyValuePair<float, ScatterGroup>> nearGroups = new List<KeyValuePair<float, ScatterGroup>>();

        static void ScanParallax(Camera camera)
        {
            lastScanCameraPosition = camera.transform.position;

            ParallaxReflection p = GetParallax();
            if (p == null) return;

            scatterSeen.Clear();

            // Shared renderers by parent scatter
            sharedRenderers.Clear();
            object managerObject = p.managerInstance?.GetValue(null);
            if (managerObject != null && p.managerRenderers?.GetValue(managerObject) is IList allRenderers && p.rendererScatter != null && p.sharedParent != null)
            {
                foreach (object renderer in allRenderers)
                {
                    object rendererScatter = renderer != null ? p.rendererScatter.GetValue(renderer) : null;
                    if (rendererScatter == null || !p.sharedParent.DeclaringType.IsInstanceOfType(rendererScatter)) continue;

                    object parent = p.sharedParent.GetValue(rendererScatter);
                    if (parent == null) continue;
                    if (!sharedRenderers.TryGetValue(parent, out List<object> list))
                        sharedRenderers[parent] = list = new List<object>();
                    list.Add(renderer);
                }
            }

            if (p.scatterQuadData.GetValue(null) is IDictionary quads)
            {
                foreach (DictionaryEntry kv in quads)
                {
                    object quadData = kv.Value;
                    if (quadData == null) continue;

                    PQ quad = p.quadQuad.GetValue(quadData) as PQ;
                    if (quad == null || !(p.quadScatters.GetValue(quadData) is IList scatters)) continue;

                    foreach (object data in scatters)
                    {
                        if (data == null || IsTrue(p.dataCleaned, data) || IsTrue(p.dataPaused, data)) continue;
                        if (!(p.dataBuffer.GetValue(data) is ComputeBuffer buffer) || !buffer.IsValid()) continue;
                        if (!(p.dataRealCount.GetValue(data) is int count) || count <= 0) continue; // not distributed yet

                        object scatter = p.dataScatter.GetValue(data);
                        object ownRenderer = p.dataRenderer.GetValue(data);
                        if (scatter == null || ownRenderer == null) continue;

                        scatterRenderersScratch.Clear();
                        scatterRenderersScratch.Add(ownRenderer);
                        if (sharedRenderers.TryGetValue(scatter, out List<object> shared))
                            scatterRenderersScratch.AddRange(shared);

                        foreach (object renderer in scatterRenderersScratch)
                        {
                            var key = Tuple.Create(data, renderer);
                            if (scatterGroups.TryGetValue(key, out ScatterGroup group))
                            {
                                if (ReferenceEquals(group.buffer, buffer))
                                {
                                    // Keeps its mesh, material set and textures in the caches
                                    group.mesh.lastUsedTime = Time.unscaledTime;
                                    if (group.material != null && group.sourceMesh != null)
                                        GetMaterialSet(new[] { group.material }, group.sourceMesh);
                                    scatterSeen.Add(key);
                                    continue;
                                }

                                NativePlugin.ReleaseMesh(group.id); // redistributed: new buffer
                                scatterGroups.Remove(key);
                            }

                            group = CreateScatterGroup(p, data, scatter, renderer, quadData, quad, buffer, count);
                            if (group == null) continue;

                            scatterGroups[key] = group;
                            scatterSeen.Add(key);
                        }
                    }
                }
            }

            scatterRemove.Clear();
            foreach (var kv in scatterGroups)
                if (!scatterSeen.Contains(kv.Key)) scatterRemove.Add(kv.Key);
            foreach (object key in scatterRemove)
            {
                NativePlugin.ReleaseMesh(scatterGroups[key].id);
                scatterGroups.Remove(key);
            }
        }

        // scatter: the one whose instances these are (the parent for shared renderers), renderer: whose mesh and material
        static ScatterGroup CreateScatterGroup(ParallaxReflection p, object data, object scatter, object renderer, object quadData, PQ quad,
                                               ComputeBuffer buffer, int count)
        {
            Mesh mesh = p.rendererMesh.GetValue(renderer) as Mesh;
            Material material = p.rendererMaterial.GetValue(renderer) as Material;
            if (mesh == null || mesh.vertexCount == 0 || quad.mesh == null) return null;

            // Ground clutter (short draw range) stays out; small instances are also left out by the plugin
            string name = p.scatterName.GetValue(scatter) as string ?? mesh.name;
            if (!scatterTypeIncluded.TryGetValue(name, out bool included))
            {
                object distributionSettings = p.scatterDistribution?.GetValue(scatter);
                FieldInfo rangeField = distributionSettings?.GetType().GetField("range", AnyInstance);
                float range = rangeField?.GetValue(distributionSettings) is float r ? r : float.MaxValue;
                included = range >= ParallaxMinScatterRange;
                scatterTypeIncluded[name] = included;
                Debug.Log($"[KSPRaytracing] Parallax scatter {name}: mesh {mesh.name}, {mesh.vertexCount} vertices, range {range} m, " +
                          (included ? "ray traced" : "left out (range under parallaxMinScatterRange)"));
            }
            if (!included) return null;

            // Shared renderer: named after its own scatter, included with its parent
            object rendererScatter = p.rendererScatter?.GetValue(renderer);
            if (rendererScatter != null && rendererScatter != scatter)
                name = (p.scatterName.GetValue(rendererScatter) as string ?? mesh.name) + " (shared with " + name + ")";

            int materialSet = material != null ? GetMaterialSet(new[] { material }, mesh) : -1;

            // Diagnostics: how its material looks to the alpha cut detection, once per scatter type
            if (loggedScatterMaterials.Add(name) && material != null)
            {
                Texture mainTexture = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
                Debug.Log($"[KSPRaytracing] Parallax scatter {name} material: shader {material.shader.name}, queue {material.renderQueue}, " +
                          $"keywords [{string.Join(" ", material.shaderKeywords)}], _Cutoff {(material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff").ToString() : "none")}, " +
                          $"_MainTex {(mainTexture != null ? $"{mainTexture.name} ({mainTexture.GetType().Name})" : "none")}, submeshes {mesh.subMeshCount}, " +
                          $"alpha cut: {(materialSet >= 0 ? "yes" : "no")}");
            }
            int registered = 0;
            MeshEntry entry = GetMeshEntry(mesh, materialSet >= 0, ref registered);
            if (entry == null) return null;
            entry.lastUsedTime = Time.unscaledTime;

            // Parallax's transform, relative to the quad (see the plugin): quad scale, and the planet normal in the quad's
            // rotated space, or the terrain triangles for scatters aligned to the terrain
            Matrix4x4 quadToWorld = quad.meshRenderer.localToWorldMatrix;
            float scale = ((Vector3)quadToWorld.GetColumn(0)).magnitude;
            // The planet normal at the quad, from the planet's center (Parallax's runtimePlanetNormal is only updated by its
            // per frame evaluation, and may not be set yet)
            Vector3 planetCenter = quad.sphereRoot != null ? quad.sphereRoot.transform.position : Vector3.zero;
            Vector3 planetNormal = (quad.meshRenderer.bounds.center - planetCenter).normalized;
            if (!loggedPlanetNormal)
            {
                loggedPlanetNormal = true;
                Debug.Log($"[KSPRaytracing] Parallax planet normal: computed {planetNormal:F3}, Parallax's runtimePlanetNormal {p.quadRuntimePlanetNormal.GetValue(quadData)}");
            }
            Vector3 localNormal = ((Matrix4x4)RotationOnly(quadToWorld)).transpose.MultiplyVector(planetNormal).normalized;

            bool align = false;
            object distribution = p.scatterDistribution?.GetValue(scatter);
            if (distribution != null && p.distributionAlign != null)
            {
                object value = p.distributionAlign.GetValue(distribution);
                align = value is bool b ? b : value is int i ? i != 0 : value is float f && f != 0f;
            }

            float[] vertices = null;
            int[] triangles = null;
            if (align)
            {
                Vector3[] quadVertices = quad.mesh.vertices;
                vertices = new float[quadVertices.Length * 3];
                for (int v = 0; v < quadVertices.Length; v++)
                {
                    vertices[v * 3] = quadVertices[v].x;
                    vertices[v * 3 + 1] = quadVertices[v].y;
                    vertices[v * 3 + 2] = quadVertices[v].z;
                }
                triangles = quad.mesh.triangles;
            }

            int id = nextMeshId++;
            NativePlugin.RegisterScatterGroup(id, buffer.GetNativeBufferPtr(), count, buffer.stride, entry.id, entry.alphaData ? materialSet : -1,
                                              scale, localNormal, vertices, triangles);

            return new ScatterGroup
            {
                scatterData = data,
                buffer = buffer,
                id = id,
                quad = quad,
                mesh = entry,
                materialSet = entry.alphaData ? materialSet : -1,
                sourceMesh = mesh,
                material = material,
                pickSource = new Source { label = $"Parallax scatter {name} ({count} instances), mesh {mesh.name}, material {(material != null ? material.shader.name : "none")}" },
            };
        }

        static Matrix4x4 RotationOnly(Matrix4x4 m)
        {
            Vector3 x = ((Vector3)m.GetColumn(0)).normalized, y = ((Vector3)m.GetColumn(1)).normalized, z = ((Vector3)m.GetColumn(2)).normalized;
            var r = Matrix4x4.identity;
            r.SetColumn(0, x);
            r.SetColumn(1, y);
            r.SetColumn(2, z);
            r.SetColumn(3, m.GetColumn(3));
            return r;
        }

        // Every frame: one instance per scatter group, with its quad's current transform without scale (the plugin
        // expands it into the group's instances)
        static void AddParallaxInstances(ref int count, List<Source> frameSources)
        {
            Vector3 cameraPosition = lastScanCameraPosition;
            float maxDistance = Mathf.Min(LastTerrainDistance, ParallaxMaxDistance);
            float maxDistanceSqr = maxDistance * maxDistance;

            // Nearest first: the plugin's instance limit drops the last ones, so the far ones
            nearGroups.Clear();
            foreach (ScatterGroup group in scatterGroups.Values)
            {
                if (group.quad == null || group.quad.meshRenderer == null || !group.quad.gameObject.activeInHierarchy) continue;

                // Only within the terrain range: beyond it there's no terrain in the ray tracing world to stand on
                float distanceSqr = group.quad.meshRenderer.bounds.SqrDistance(cameraPosition);
                if (distanceSqr <= maxDistanceSqr)
                    nearGroups.Add(new KeyValuePair<float, ScatterGroup>(distanceSqr, group));
            }
            nearGroups.Sort((a, b) => a.Key.CompareTo(b.Key));

            foreach (var near in nearGroups)
            {
                ScatterGroup group = near.Value;

                Matrix4x4 m = RotationOnly(group.quad.meshRenderer.localToWorldMatrix);

                if (count == instances.Length)
                    Array.Resize(ref instances, count * 2);

                instances[count++] = new Instance
                {
                    m00 = m.m00, m01 = m.m01, m02 = m.m02, m03 = m.m03,
                    m10 = m.m10, m11 = m.m11, m12 = m.m12, m13 = m.m13,
                    m20 = m.m20, m21 = m.m21, m22 = m.m22, m23 = m.m23,
                    meshId = group.id,
                    mask = RaytracingScene.MaskScenery,
                    materialSet = group.materialSet,
                };
                frameSources.Add(group.pickSource);
            }
        }

        static void ReleaseParallax()
        {
            foreach (ScatterGroup group in scatterGroups.Values)
                NativePlugin.ReleaseMesh(group.id);
            scatterGroups.Clear();
        }
    }
}
