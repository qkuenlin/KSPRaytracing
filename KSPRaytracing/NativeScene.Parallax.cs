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
    // with the quad's current transform. Ground clutter (grass, ferns, flowers) only near the camera: registered for close
    // quads only, culled per instance by the plugin, with its own instance budget. Everything through reflection: no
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

        // Scatter types drawn closer than this (their distribution range, meters) are ground clutter (grass, ferns, flowers:
        // clumps several meters wide, range 200-400 m, millions of instances), the others trees (range 10 km, thousands)
        public static float ParallaxMinScatterRange
        {
            get => parallaxMinScatterRange;
            set
            {
                if (value == parallaxMinScatterRange) return;
                parallaxMinScatterRange = value;

                // Scatter types are classified once: classify again, the next scan rebuilds the groups
                scatterKinds.Clear();
                ReleaseParallax();
            }
        }
        static float parallaxMinScatterRange = 1000f;

        // Parallax Continued was found and its scatters are handled
        public static bool ParallaxActive => parallax != null;

        // Ground clutter within this distance of the camera only (meters, 0 = none): its quads are registered when this
        // close, released beyond ClutterReleaseFactor times it, and the plugin culls its instances to this radius
        public static float ParallaxClutterDistance
        {
            get => parallaxClutterDistance;
            set
            {
                if (value > 0f && parallaxClutterDistance <= 0f)
                    scatterKinds.Clear(); // clutter types were classified as left out
                parallaxClutterDistance = value;
                NativePlugin.SetClutterDistance(value);
            }
        }
        static float parallaxClutterDistance = 200f;
        const float ClutterReleaseFactor = 1.5f;

        // Ground clutter instances in the TLAS at most (trees always go first)
        public static int ParallaxMaxClutterInstances
        {
            get => parallaxMaxClutterInstances;
            set
            {
                parallaxMaxClutterInstances = value;
                NativePlugin.SetClutterLimit(value);
            }
        }
        static int parallaxMaxClutterInstances = 100000;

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
            public bool clutter;       // ground clutter: near the camera only
            public Source pickSource;  // pick tool label
            public Color terrainColor = Color.white; // coloredByTerrain: the quad's (TerrainColorOf), the instances' InstanceEmissive
        }

        enum ScatterKind { LeftOut, Tree, Clutter }

        class ParallaxReflection
        {
            public FieldInfo scatterQuadData;                                                     // ScatterComponent, static Dictionary<PQ, ScatterSystemQuadData>
            public FieldInfo quadQuad, quadScatters, quadRuntimePlanetNormal;                     // ScatterSystemQuadData
            public FieldInfo quadSourceVertices, quadSourceTriangles;                             // its mesh as Parallax distributed on
            public FieldInfo dataBuffer, dataRealCount, dataScatter, dataRenderer, dataCleaned, dataPaused; // ScatterData
            public FieldInfo rendererMesh, rendererMaterial, rendererScatter;                     // ScatterRenderer
            public FieldInfo scatterName, scatterDistribution, distributionAlign, distributionColored; // Scatter, distributionParams
            public FieldInfo managerInstance, managerRenderers, sharedParent;                     // ScatterManager, SharedScatter
        }

        static ParallaxReflection parallax;

        // Parallax before its rotation fix (1.0.5) builds each instance's orientation in world space (world up to the
        // normal), later ones in the quad's frame: the same up, a different turn around the normal. The fix came with
        // CollisionManager.RotationFromUp.
        static bool parallaxWorldAligned;
        static bool parallaxChecked;
        static readonly Dictionary<object, ScatterGroup> scatterGroups = new Dictionary<object, ScatterGroup>();
        static readonly HashSet<object> scatterSeen = new HashSet<object>();
        static readonly List<object> scatterRemove = new List<object>();
        static readonly Dictionary<string, ScatterKind> scatterKinds = new Dictionary<string, ScatterKind>();

        // Shared scatters (e.g. a tree's canopy) reuse their parent's instances with their own mesh and material, and
        // have no per quad data of their own: one more group per shared renderer, on the parent's buffer
        static readonly Dictionary<object, List<object>> sharedRenderers = new Dictionary<object, List<object>>();
        static readonly List<object> scatterRenderersScratch = new List<object>();
        static bool loggedPlanetNormal, loggedSourceMesh;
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
                quadSourceVertices = Field(quadData, "sourceVertsBuffer"),
                quadSourceTriangles = Field(quadData, "sourceTrianglesBuffer"),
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
            p.distributionColored = distribution?.GetField("coloredByTerrain", AnyInstance);   // optional

            bool complete = p.scatterQuadData != null && p.quadQuad != null && p.quadScatters != null && p.quadRuntimePlanetNormal != null &&
                            p.dataBuffer != null && p.dataRealCount != null && p.dataScatter != null && p.dataRenderer != null &&
                            p.rendererMesh != null && p.rendererMaterial != null && p.scatterName != null;

            parallax = complete ? p : null;
            Type collisionManager = assembly.GetType("Parallax.CollisionManager");
            parallaxWorldAligned = collisionManager?.GetMethod("RotationFromUp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) == null;
            Debug.Log("[KSPRaytracing] Parallax scatter orientation built in " + (parallaxWorldAligned ? "world space (older Parallax)" : "the quad's frame"));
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
                                // Ground clutter released once its quad is well beyond the clutter distance
                                if (group.clutter && !IsQuadNear(quad, ParallaxClutterDistance * ClutterReleaseFactor))
                                    continue;

                                // Keeps its mesh, material set and textures in the caches; its material set built again
                                // (its textures changed): registered again with the new one
                                int set = group.material != null && group.sourceMesh != null ?
                                    GetMaterialSet(new[] { group.material }, group.sourceMesh) : -1;
                                if (ReferenceEquals(group.buffer, buffer) && (group.materialSet < 0 || set == group.materialSet))
                                {
                                    group.mesh.lastUsedTime = Time.unscaledTime;
                                    scatterSeen.Add(key);
                                    continue;
                                }

                                NativePlugin.ReleaseMesh(group.id); // redistributed (new buffer), or new material set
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

            // Trees vs ground clutter, by draw range; small instances are also left out by the plugin
            string name = p.scatterName.GetValue(scatter) as string ?? mesh.name;
            if (!scatterKinds.TryGetValue(name, out ScatterKind kind))
            {
                object distributionSettings = p.scatterDistribution?.GetValue(scatter);
                FieldInfo rangeField = distributionSettings?.GetType().GetField("range", AnyInstance);
                float range = rangeField?.GetValue(distributionSettings) is float r ? r : float.MaxValue;
                kind = range >= ParallaxMinScatterRange ? ScatterKind.Tree : ParallaxClutterDistance > 0f ? ScatterKind.Clutter : ScatterKind.LeftOut;
                scatterKinds[name] = kind;
                Debug.Log($"[KSPRaytracing] Parallax scatter {name}: mesh {mesh.name}, {mesh.vertexCount} vertices, range {range} m, " +
                          (kind == ScatterKind.Tree ? "ray traced" : kind == ScatterKind.Clutter ? $"ground clutter, ray traced within {ParallaxClutterDistance} m" : "left out"));
            }
            if (kind == ScatterKind.LeftOut) return null;

            // Ground clutter: only for quads near the camera
            bool clutter = kind == ScatterKind.Clutter;
            if (clutter && !IsQuadNear(quad, ParallaxClutterDistance)) return null;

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
            MeshEntry entry = GetMeshEntry(mesh, NeedsVertexData(materialSet), ref registered);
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

            bool align = false, colored = false;
            object distribution = p.scatterDistribution?.GetValue(scatter);
            if (distribution != null && p.distributionAlign != null)
            {
                object value = p.distributionAlign.GetValue(distribution);
                align = value is bool b ? b : value is int i ? i != 0 : value is float f && f != 0f;
            }
            if (distribution != null && p.distributionColored != null)
                colored = p.distributionColored.GetValue(distribution) is bool c && c;

            // Aligned to the terrain: the normal of the triangle each instance stands on, from the mesh Parallax distributed on
            // (its own source buffers: its subdivision can make it finer than the quad's mesh, the instances' triangle
            // indices refer to it), read back by the plugin with the instances
            ComputeBuffer sourceVertices = null, sourceTriangles = null;
            if (align)
            {
                sourceVertices = p.quadSourceVertices?.GetValue(quadData) as ComputeBuffer;
                sourceTriangles = p.quadSourceTriangles?.GetValue(quadData) as ComputeBuffer;
                if (sourceVertices == null || sourceTriangles == null || !sourceVertices.IsValid() || !sourceTriangles.IsValid() ||
                    sourceVertices.stride != 12 || sourceTriangles.stride != 4)
                {
                    sourceVertices = sourceTriangles = null; // planet normal instead
                }

                if (!loggedSourceMesh)
                {
                    loggedSourceMesh = true;
                    Debug.Log($"[KSPRaytracing] Parallax aligned scatter source mesh: quad mesh {quad.mesh.vertexCount} vertices, {quad.mesh.triangles.Length} indices; " +
                              $"Parallax's buffers {(sourceVertices != null ? $"{sourceVertices.count} vertices, {sourceTriangles.count} indices" : "unusable")}");
                }
            }

            float[] worldRotation = null;
            if (parallaxWorldAligned)
            {
                Matrix4x4 r = RotationOnly(quadToWorld);
                worldRotation = new[] { r.m00, r.m01, r.m02, r.m10, r.m11, r.m12, r.m20, r.m21, r.m22 };
            }

            int id = nextMeshId++;
            NativePlugin.RegisterScatterGroup(id, buffer.GetNativeBufferPtr(), count, buffer.stride, entry.id, entry.alphaData ? materialSet : -1,
                                              scale, localNormal, sourceVertices, sourceTriangles, clutter ? ParallaxClutterDistance : 0f, worldRotation);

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
                clutter = clutter,
                terrainColor = colored ? TerrainColorOf(quad) : Color.white,
                pickSource = new Source
                {
                    label = $"Parallax scatter {name} ({count} instances), mesh {mesh.name}, material {(material != null ? material.shader.name : "none")}",
                    labelMaterial = material,
                    materialSet = entry.alphaData ? materialSet : -1,
                    entry = entry,
                },
            };
        }

        // Parallax's coloredByTerrain: each instance times the average of the vertex colors of the terrain triangle it
        // stands on (TerrainScatters.compute's OUTPUT_TERRAIN_COLOR, in its matrix's last row; the shader's
        // mainTex.rgb *= _Color; mainTex.rgb *= i.color). Here per group: the quad's average vertex color.
        static Color TerrainColorOf(PQ quad)
        {
            Mesh mesh = quad != null ? quad.mesh : null;
            if (mesh == null || !mesh.isReadable) return Color.white;
            Color[] colors = mesh.colors;
            if (colors == null || colors.Length == 0) return Color.white;
            float r = 0f, g = 0f, b = 0f;
            foreach (Color color in colors) { r += color.r; g += color.g; b += color.b; }
            return new Color(r / colors.Length, g / colors.Length, b / colors.Length, 0f);
        }

        static bool IsQuadNear(PQ quad, float distance)
        {
            return quad.meshRenderer != null && quad.meshRenderer.bounds.SqrDistance(lastScanCameraPosition) <= distance * distance;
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
        static void AddParallaxInstances(ref int count, List<Source> frameSources, Vector3 cameraPosition)
        {
            float maxDistance = Mathf.Min(LastTerrainDistance, ParallaxMaxDistance);
            float maxDistanceSqr = maxDistance * maxDistance;
            float clutterDistanceSqr = ParallaxClutterDistance * ParallaxClutterDistance;

            // Trees, then ground clutter, nearest first: the plugin's instance limits drop the last ones
            nearGroups.Clear();
            foreach (ScatterGroup group in scatterGroups.Values)
            {
                if (group.quad == null || group.quad.meshRenderer == null || !group.quad.gameObject.activeInHierarchy) continue;

                // Trees only within the terrain range (beyond it there's no terrain to stand on), clutter within its distance
                float distanceSqr = group.quad.meshRenderer.bounds.SqrDistance(cameraPosition);
                if (distanceSqr <= (group.clutter ? clutterDistanceSqr : maxDistanceSqr))
                    nearGroups.Add(new KeyValuePair<float, ScatterGroup>(group.clutter ? float.MaxValue / 2 + distanceSqr : distanceSqr, group));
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
                    key = ScatterKey(group.id),
                    // Parallax's instanced shaders' albedo times it (MaterialTerrainTint); no owner (w 0)
                    emissive = new Color(group.terrainColor.r, group.terrainColor.g, group.terrainColor.b, 0f),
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
