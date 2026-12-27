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
        // In the VAB and the SPH: skinned poses updated per frame, in turn (0: no skinned meshes there)
        public static int EditorSkinnedPerFrame = 2;
        static int lastSkinnedCount;
        // The oceans (their PQS quads, layer 4) as a flat one sided surface, a dark smooth water material
        public static bool IncludeWater = true;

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
            public Color emissive;  // RTGI: the emitted color of its MaterialInstanceEmissive submeshes (EmissiveDriver), rgb;
                                    // a: minus its owner (OwnerIdOf), >= 0 for none. Parallax terrain: the planet
                                    // (InstancePlanetOf: its center in object space, its radius in a)
        }

        // The owner of a renderer or light: in an IVA its prop (none outside a prop: the whole interior would lose the
        // light's shadows), else its part. Shadow rays towards a light skip its owner's instances (a lamp sits inside its
        // part's mesh). Small numbers from 1 (exact in a float), 0: none.
        static readonly Dictionary<int, int> ownerIds = new Dictionary<int, int>();

        public static int OwnerIdOf(Component component)
        {
            if (component == null) return 0;
            Component owner = component.GetComponentInParent<InternalProp>();
            if (owner == null && component.GetComponentInParent<InternalModel>() != null) return 0;
            if (owner == null) owner = component.GetComponentInParent<Part>();
            if (owner == null) return 0;
            int key = owner.GetInstanceID();
            if (!ownerIds.TryGetValue(key, out int id))
            {
                id = ownerIds.Count + 1;
                ownerIds[key] = id;
            }
            return id;
        }

        // Instance keys of scatter groups, apart from Unity's instance ids
        public static int ScatterKey(int groupId) => int.MinValue + groupId;

        // Keep in sync with MaterialEntry in Plugin.cpp: one per submesh of a material set
        [StructLayout(LayoutKind.Sequential)]
        public struct MaterialEntry
        {
            public int textureId; // alpha test texture, < 0: opaque submesh
            public float cutoff;
            public float scaleX, scaleY, offsetX, offsetY; // _MainTex_ST (both textures)
            public int albedoTextureId; // _MainTex (VertexDataForAll), < 0: none
            public Color color;         // _Color
            public int flags;           // MaterialVertexColor, MaterialBlend
            public int albedo2TextureId, maskTextureId; // MaterialBlend: lerp(first, second, mask.r), < 0: none
            public Vector4 st2;   // the second texture's scale (xy) and offset (zw)
            public Color color2;
            public Vector4 maskSt;
            public int specularTextureId, emissiveTextureId; // < 0: none (the colors alone)
            public Vector4 specularSt, emissiveSt;
            public Color specular; // rgb: specular color (MaterialMetallic: r = metallic), a: smoothness (0 rough - 1 mirror)
            public Color emissive; // rgb: emitted color, times the emissive texture
        }

        // Keep in sync with MaterialFlags in Plugin.cpp
        const int MaterialVertexColor = 1, MaterialBlend = 2, MaterialFirstObjectXZ = 4;
        const int MaterialSpecularInAlbedoAlpha = 8;  // KSP's specular shaders: the specular mask is the main texture's alpha
        const int MaterialMetallic = 16;              // Unity's Standard: specular.r and the specular texture's r are metallic
        const int MaterialSmoothnessInSpecularAlpha = 32; // smoothness times the specular texture's alpha
        const int MaterialInstanceEmissive = 64;          // emission times the instance's color (Instance.emissive, EmissiveDriver)
        const int MaterialParallaxTerrain = 128;          // Parallax's terrain (SetParallaxTerrain), the planet in Instance.emissive
        const int MaterialParallaxInfluence = 256;
        const int MaterialTerrainTint = 512;              // Parallax's scatters: albedo times the instance's color (its terrain color, white without coloredByTerrain)        // Parallax's KSC ground: the terrain texture mixed by the influence map

        // The KSC ground's grass, per meter on the ground pieces' XZ plane: their UV0 densities differ (the VAB's is 5.5x
        // the others') while the grass tiling is 1 everywhere, so the game can't be mapping it with UV0. 0.029 is the UV0
        // density of most pieces (the fillers, the tracking station's), measured with the pick tool. Tarmac keeps UV0:
        // its tiling compensates each piece's density (about 0.3 per meter everywhere).
        const float KscGrassPerMeter = 0.029f;

        // Keep in sync with PositionFormat and AttributeFormat in Plugin.cpp
        const int PositionFloat32 = 0, PositionFloat16 = 1;
        const int FormatNone = 0, FormatFloat32 = 1, FormatFloat16 = 2, FormatUNorm8 = 3;

        // RTGI: every mesh registered with its vertex data (UVs, normals), every renderer with its material set (main
        // texture and color), not only the alpha tested ones. Set before the scene is built (Settings.rtgi).
        public static bool VertexDataForAll;

        // What a mesh is registered with (or'd): its UVs, normals and colors, and its UV1 too for the materials that need it
        const int VertexDataBasic = 1, VertexDataUv1 = 2;
        static readonly HashSet<int> uv1MaterialSets = new HashSet<int>(); // material sets with a mask on UV1

        static int NeedsVertexData(int materialSet) =>
            (VertexDataForAll || materialSet >= 0 ? VertexDataBasic : 0) | (uv1MaterialSets.Contains(materialSet) ? VertexDataUv1 : 0);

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
            public bool needsUv1; // a material samples a texture with UV1 (the KSC ground's blend mask)
            public int textureSignature; // its materials' textures when built (TextureSignature)
            public int colorSignature;   // and their colors (ColorSignature)
            public MaterialEntry[] entries; // as registered (pick tool)
            public float checkedTime;    // when that was last compared
        }

        // RTGI: what changes a renderer's emitted color at runtime. Its emissive submeshes under that driver are flagged
        // MaterialInstanceEmissive: the material set holds what doesn't change (texture, and the color for NightLight,
        // white otherwise), the instance the color, every frame (InstanceEmissiveOf)
        enum EmissiveDriver { None, NightLight, PropertyBlock, LightMaterial, Animated }

        struct EmissiveSetup
        {
            public EmissiveDriver driver;
            public string property; // the color property it drives
            // Animated: the part has animations, which write animated material colors into the renderer's property block,
            // so a black there is their value (off), not "unset" (NFE's reactors under Kerbalism: cold, glowing in the
            // RT world from their material's white)
            public bool partAnimated;
        }

        // KSP/Scenery/Emissive/* (the KSC's lights): on at night only. Their _EmissiveColor stays the same all day, the
        // shaders fade them with the sun (nothing in KSP's code switches them). Approximated from the sun's elevation at
        // the camera: off above +6 degrees, fully on below -6 degrees.
        public static float NightFactor { get; private set; } = 1f;

        static void UpdateNightFactor(Vector3 cameraPosition)
        {
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            CelestialBody body = FlightGlobals.Bodies != null && FlightGlobals.Bodies.Count > 0 ? FlightGlobals.getMainBody((Vector3d)cameraPosition) : null;
            if (sun == null || body == null || body == sun)
            {
                NightFactor = 1f;
                return;
            }
            Vector3d up = ((Vector3d)cameraPosition - body.position).normalized;
            Vector3d toSun = (sun.position - (Vector3d)cameraPosition).normalized;
            float sinElevation = (float)Vector3d.Dot(up, toSun);
            NightFactor = Mathf.Clamp01((0.1f - sinElevation) / 0.2f);
        }

        // The KSC's night lights: KSP/Scenery/Emissive/*, but the editors' interiors (KSP/Scenery/Emissive/Lightmapper*, and
        // our stand-in for it): their windows and lamps glow day and night
        static bool IsNightLight(Material material) =>
            material != null && material.shader != null && material.shader.name.StartsWith("KSP/Scenery/Emissive/") &&
            !material.shader.name.StartsWith("KSP/Scenery/Emissive/Lightmapper");

        static readonly Dictionary<int, EmissiveSetup> rendererEmissive = new Dictionary<int, EmissiveSetup>(); // by renderer id
        static EmissiveSetup currentEmissive; // the renderer GetMaterialSet makes a set for
        static MaterialPropertyBlock propertyBlock;

        // A renderer's driver: a part's ModuleColorChanger on an emissive color (cockpit and cabin lights: in the renderer's
        // property block, off = black), a part's ModuleLight (lamps: their material's color), other emissive part materials
        // (animated: engines' heat glow, by Animation clips, in the property block or the material), the KSC's night lights
        static EmissiveSetup EmissiveSetupOf(Renderer renderer, Material[] materials)
        {
            if (!VertexDataForAll || renderer == null) return default;
            int id = renderer.GetInstanceID();
            if (rendererEmissive.TryGetValue(id, out EmissiveSetup setup)) return setup;

            Part part = renderer.GetComponentInParent<Part>();
            if (part != null && part.Modules != null)
            {
                foreach (PartModule module in part.Modules)
                {
                    string driven = DrivenEmissiveProperty(module);
                    if (driven != null)
                    {
                        setup = new EmissiveSetup { driver = EmissiveDriver.PropertyBlock, property = driven };
                        break;
                    }
                    if (module is ModuleLight && setup.driver == EmissiveDriver.None)
                        setup = new EmissiveSetup { driver = EmissiveDriver.LightMaterial, property = "_EmissiveColor" };
                }
            }
            if (setup.driver == EmissiveDriver.None && part != null)
            {
                foreach (Material material in materials)
                {
                    if (material == null) continue;
                    string property = material.HasProperty("_EmissiveColor") ? "_EmissiveColor" : material.HasProperty("_EmissionColor") ? "_EmissionColor" : null;
                    if (property == null) continue;
                    setup = new EmissiveSetup
                    {
                        driver = EmissiveDriver.Animated, property = property,
                        partAnimated = part.GetComponentInChildren<Animation>(true) != null || part.GetComponentInChildren<Animator>(true) != null,
                    };
                    break;
                }
            }
            if (setup.driver == EmissiveDriver.None) setup = NightLightSetupOf(materials);
            rendererEmissive[id] = setup;
            return setup;
        }

        // The emissive color a part module drives in its renderers' property blocks (black: off), null if none: stock's
        // ModuleColorChanger (cockpit lights), and any module with a shaderProperty field on it (Restock's radiators'
        // heat glow, SystemHeat's ModuleSystemHeatColorAnimator), unless its enableHeatEmissive is off
        static readonly Dictionary<System.Type, (System.Reflection.FieldInfo property, System.Reflection.FieldInfo enabled)> emissiveFields =
            new Dictionary<System.Type, (System.Reflection.FieldInfo, System.Reflection.FieldInfo)>();

        static string DrivenEmissiveProperty(PartModule module)
        {
            if (module == null) return null;
            System.Type type = module.GetType();
            if (!emissiveFields.TryGetValue(type, out var fields))
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                                             System.Reflection.BindingFlags.Instance;
                System.Reflection.FieldInfo property = type.GetField("shaderProperty", flags);
                System.Reflection.FieldInfo enabled = type.GetField("enableHeatEmissive", flags);
                fields = (property != null && property.FieldType == typeof(string) ? property : null,
                          enabled != null && enabled.FieldType == typeof(bool) ? enabled : null);
                emissiveFields[type] = fields;
            }
            if (fields.property == null) return null;
            if (fields.enabled != null && !(bool)fields.enabled.GetValue(module)) return null;
            string name = fields.property.GetValue(module) as string;
            return name == "_EmissiveColor" || name == "_EmissionColor" ? name : null;
        }

        static EmissiveSetup NightLightSetupOf(Material[] materials)
        {
            if (VertexDataForAll)
                foreach (Material material in materials)
                    if (IsNightLight(material)) return new EmissiveSetup { driver = EmissiveDriver.NightLight, property = "_EmissiveColor" };
            return default;
        }

        // The instance's emitted color for its MaterialInstanceEmissive submeshes, this frame
        static Color InstanceEmissiveOf(Source source)
        {
            switch (source.emissive.driver)
            {
                case EmissiveDriver.NightLight:
                    return new Color(NightFactor, NightFactor, NightFactor, 1f);
                case EmissiveDriver.PropertyBlock:
                    if (source.renderer.HasPropertyBlock())
                    {
                        if (propertyBlock == null) propertyBlock = new MaterialPropertyBlock();
                        source.renderer.GetPropertyBlock(propertyBlock);
                        // All zero, alpha too: what Unity gives for a property the block doesn't hold (a module writing
                        // the material instance itself instead: SterlingSystems' radiators' heat glow), the material's then
                        Color color = propertyBlock.GetColor(source.emissive.property);
                        if (color != new Color(0f, 0f, 0f, 0f)) return Emitted(color, source.emissive.property);
                    }
                    return MaterialEmissiveOf(source.renderer, source.emissive.property); // not set: the material's
                case EmissiveDriver.LightMaterial:
                    return MaterialEmissiveOf(source.renderer, source.emissive.property);
                case EmissiveDriver.Animated:
                {
                    // The property block's when set, else the material's. Unity can't tell a black value from an unset one:
                    // black is trusted on parts with animations (theirs, off), taken as unset on the others.
                    if (source.renderer.HasPropertyBlock())
                    {
                        if (propertyBlock == null) propertyBlock = new MaterialPropertyBlock();
                        source.renderer.GetPropertyBlock(propertyBlock);
                        Color color = propertyBlock.GetColor(source.emissive.property);
                        if (color.maxColorComponent > 0f || source.emissive.partAnimated) return Emitted(color, source.emissive.property);
                    }
                    return MaterialEmissiveOf(source.renderer, source.emissive.property);
                }
            }
            return Color.white;
        }

        // The color of the renderer's first material with the property
        static Color MaterialEmissiveOf(Renderer renderer, string property)
        {
            foreach (Material material in renderer.sharedMaterials)
            {
                if (material != null && material.HasProperty(property))
                {
                    return Emitted(material.GetColor(property), property);
                }
            }
            return Color.white;
        }

        // The color a material's emissive color property emits: KSP's part and scenery shaders (Deferred's
        // ReplacementShader.cginc) scale _EmissiveColor by its alpha (NFE's reactors: white, alpha 0, dark in the render);
        // Unity's _EmissionColor as is
        static Color Emitted(Color color, string property)
        {
            float scale = property == "_EmissiveColor" ? Mathf.Clamp01(color.a) : 1f;
            return new Color(color.r * scale, color.g * scale, color.b * scale, 1f);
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
            public int vertexData; // VertexData* registered with: alpha testing, RTGI
            public bool alphaData => vertexData != 0;
            // What else than its signature it was read with: terrain, the quad's edge state (its triangles depend on it);
            // layers over parts, their UVs (OverlayUvState)
            public int contentState = -1;
            public int[] subset; // the submeshes registered, by geometry index (null: every submesh)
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
            public EmissiveSetup emissive; // RTGI: what drives its emitted color (with a material set)
            public int ownerId = -1;       // OwnerIdOf, -1: not looked up yet
            public string label; // pick tool, for instances without a renderer (Parallax scatter groups)
            public Material labelMaterial; // pick tool: a scatter group's material
            public int uvState;            // a layer over a part: OverlayUvState, and when it was last compared
            public float uvCheckedTime = float.NegativeInfinity;
            public bool staticBatch; // a static batch's combined mesh (renderer: one of its members), vertices in world space
            public bool parallaxTerrain; // Parallax terrain (MaterialParallaxTerrain): its instance carries the planet (InstancePlanetOf)
            public bool parallaxGround;  // Parallax's KSC ground (MaterialParallaxInfluence): its instance carries its terrain color (InstanceTerrainColorOf)
            public InternalModel internalModel; // IVA: the interior the renderer belongs to (placed with its part)
            public bool internalModelChecked;

            // Skinned renderers: their own instance id in the plugin (used as the instance's mesh id) and pose
            public SkinnedMeshRenderer skinned;
            public SkinnedEntry skin;
            public Transform[] bones;
            public int skinnedId = -1;
            public Deforming deforming; // a mesh changing shape all the time (NativeScene.Deforming.cs): skinnedId too, no entry
            public bool posed; // a pose was sent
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

        // Static batching: Unity merges static renderers into combined meshes, vertices in world space, each renderer drawing
        // its own range of submeshes. Registering the whole combined mesh per renderer, placed with the renderer's transform,
        // made displaced copies of the whole batch (the VAB interior, dozens of times): instead, one instance per combined
        // mesh, without transform, with the submeshes of its valid members. Collected per scan.
        static readonly Dictionary<Mesh, List<MeshRenderer>> scanStaticBatches = new Dictionary<Mesh, List<MeshRenderer>>();

        // Instance mask bit (above the ray mask and the category) making an instance one sided for shadow rays, like
        // terrain: static batches are building shells, shadow rays starting a hair under their floors (depth precision,
        // grazing light) hit them from behind otherwise. Keep in sync with OneSidedFlag in Plugin.cpp.
        const uint OneSidedFlag = 1u << 24;

        // Above the category too. Keep in sync with Helpers.hlsli and HelperMask in Plugin.cpp
        const uint DepthMaskFlag = 1u << 8, BehindDepthMaskFlag = 1u << 9, OverlayFlag = 1u << 10, OverlaidFlag = 1u << 11;

        // Scenery and props (closed meshes: buildings, crates, vehicles) are one sided too, like static batches; parts,
        // kerbals, skinned meshes and IVA stay two sided (thin parts such as solar panels shadow from behind as well)
        static uint OneSided(uint mask) =>
            (mask & (RaytracingScene.MaskScenery | RaytracingScene.MaskOther | RaytracingScene.MaskWater)) != 0 ? mask | OneSidedFlag : mask;
        static readonly List<Renderer> scanRemove = new List<Renderer>();
        static readonly List<int> meshRemove = new List<int>();

        static Instance[] instances = new Instance[1024];

        // Pick tool: the sources of the instance lists of the last frames, by generation
        const int PickHistory = 8;
        static readonly List<Source>[] historySources = new List<Source>[PickHistory];
        static readonly long[] historyGenerations = new long[PickHistory];
        static int users, lastUpdateFrame = -1, lastScanFrame = -1000, lastLogFrame = -1000, scanCount, nextMeshId = 1;
        static readonly System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();

        // Glass (transparent: not traced), drawn into RT glass reflections' own G-buffer (RaytracingCamera), from the
        // candidates of each finished scan: renderers with at least one material of a glass shader (GlassShaders)
        public static readonly List<Renderer> GlassRenderers = new List<Renderer>();
        // (Settings.glassShaders: KSP's translucent ones, Unity's Standard of the kerbals' visors, the legacy transparent ones of
        // mods' IVA windows), not the flags and decals that share them
        public static readonly HashSet<string> GlassShaders = new HashSet<string>();
        static readonly HashSet<string> transparentShadersSeen = new HashSet<string>();

        // Glass: a transparent material of a glass shader, or named as glass (its material or renderer: the IVA windows of
        // generic shaders, Unity's Unlit/Transparent "Glass" of the Mk1 cockpit), not additive effects
        public static bool IsGlassMaterial(Material material, Renderer renderer)
        {
            if (material == null || material.shader == null || material.renderQueue <= (int)UnityEngine.Rendering.RenderQueue.GeometryLast)
                return false;
            if (IsFlagOrDecal(material.name)) return false;
            string shader = material.shader.name;
            if (GlassShaders.Contains(shader) || shader == DeferredLighting.GlassShader) return true;
            if (shader.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0 || shader.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return IsGlassName(material.name) || (renderer != null && IsGlassName(renderer.name));
        }

        static readonly string[] GlassNames = { "glass", "window", "canopy", "visor" };

        static bool IsGlassName(string name)
        {
            foreach (string glass in GlassNames)
                if (name.IndexOf(glass, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static bool IsFlagOrDecal(string name) =>
            name.IndexOf("flag", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("decal", StringComparison.OrdinalIgnoreCase) >= 0;

        static void AddGlass(Renderer renderer)
        {
            if (renderer == null) return;
            bool glass = false;
            foreach (Material material in renderer.sharedMaterials)
            {
                if (material == null || material.shader == null) continue;
                if (IsGlassMaterial(material, renderer)) glass = true;
                else if (material.renderQueue > (int)UnityEngine.Rendering.RenderQueue.GeometryLast && transparentShadersSeen.Add(material.shader.name))
                    Debug.Log($"[KSPRaytracing] Transparent shader not taken as glass: {material.shader.name} ({renderer.name}, {material.name})");
            }
            if (glass && !IsFlagOrDecal(renderer.name)) GlassRenderers.Add(renderer);
        }

        static void CollectGlass()
        {
            int previous = GlassRenderers.Count;
            GlassRenderers.Clear();
            foreach (MeshRenderer renderer in scanCandidates) AddGlass(renderer);
            foreach (SkinnedMeshRenderer renderer in scanSkinnedCandidates) AddGlass(renderer);
            if (GlassRenderers.Count != previous)
                Debug.Log($"[KSPRaytracing] {GlassRenderers.Count} glass renderers");
        }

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
            internalOffsets.Clear();
            structureTerrainColors.Clear();
            rendererTerrainColors.Clear();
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
                ReleaseOwnMeshes(source);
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
            Overlays.Clear();
            unsupportedMeshes.Clear();
            deformingMeshes.Clear();
            meshChanges.Clear();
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
            if (camera != null) UpdateNightFactor(camera.transform.position);

            // Internal space to the world for this frame, used for the interior and the IVA camera alike: KSP can move
            // the internal space between the cameras' renders while the vessel moves (IVA shadows a frame off, flicker)
            if (InternalSpace.Instance != null && FlightGlobals.ActiveVessel != null)
            {
                FrameInternalToWorld = Matrix4x4.TRS(InternalSpace.InternalToWorld(Vector3.zero), InternalSpace.InternalToWorld(Quaternion.identity), Vector3.one);
                FrameInternalToWorldFrame = Time.frameCount;
            }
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

            // The editors' skinned meshes (the crowd of kerbals around the VAB and the SPH): EditorSkinnedPerFrame poses a
            // frame, in turn (their transforms every frame, their animation less often); 0 leaves them out
            bool editor = HighLogic.LoadedSceneIsEditor;
            int posePeriod = editor && EditorSkinnedPerFrame > 0 ? Mathf.Max(1, (lastSkinnedCount + EditorSkinnedPerFrame - 1) / EditorSkinnedPerFrame) : 1;
            int poseTurn = Time.frameCount % posePeriod, skinnedIndex = 0;

            int count = 0;
            foreach (var source in sources.Values)
            {
                Renderer renderer = source.renderer;
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                if (source.skinned != null && editor && EditorSkinnedPerFrame <= 0)
                    continue;
                if (!TryGetTransform(source, out Matrix4x4 m))
                    continue;

                if (source.skinned != null)
                {
                    // Every pose at least once (a new instance has none)
                    if (!source.posed || skinnedIndex % posePeriod == poseTurn)
                    {
                        SendPose(source);
                        source.posed = true;
                    }
                    skinnedIndex++;
                }
                else if (source.deforming != null && !SendDeformed(source))
                    continue;
                if (source.ownerId < 0)
                    source.ownerId = OwnerIdOf(renderer);
                Color emissive;
                if (source.parallaxTerrain)
                {
                    emissive = InstancePlanetOf(renderer); // no owner, no emission
                }
                else
                {
                    emissive = source.parallaxGround ? InstanceTerrainColorOf(renderer) :
                               source.materialSet >= 0 ? InstanceEmissiveOf(source) : Color.white;
                    emissive.a = -source.ownerId;
                }

                if (count == instances.Length)
                    Array.Resize(ref instances, count * 2);

                instances[count++] = new Instance
                {
                    m00 = m.m00, m01 = m.m01, m02 = m.m02, m03 = m.m03,
                    m10 = m.m10, m11 = m.m11, m12 = m.m12, m13 = m.m13,
                    m20 = m.m20, m21 = m.m21, m22 = m.m22, m23 = m.m23,
                    meshId = source.skinned != null || source.deforming != null ? source.skinnedId : source.entry.id,
                    mask = source.mask,
                    materialSet = source.materialSet,
                    key = renderer.GetInstanceID(),
                    emissive = emissive,
                };
                frameSources.Add(source);
            }

            lastSkinnedCount = skinnedIndex;
            NativePlugin.SetCameraPosition(camera.transform.position);
            AddParallaxInstances(ref count, frameSources, camera.transform.position);

            NativePlugin.SetInstances(instances, count);
            historyGenerations[slot] = NativePlugin.InstancesGeneration;
            LastUpdateMs = updateStopwatch.Elapsed.TotalMilliseconds;
        }

        // Pick tool: what the instance at this index of that generation's list is
        // geometry: the BLAS geometry hit (a submesh, in order: exact unless a submesh had no usable triangles)
        // hitPoint: where the pick ray hit (world space), the textures are sampled there
        // shadowPick: the shadow ray that hit it (the shadow caster pick), compared with the triangle
        public static string DescribeInstance(long generation, int index, int geometry = -1, int primitive = -1, Vector3? hitPoint = null,
                                              RaytracingCamera.ShadowPick shadowPick = null)
        {
            int slot = (int)(generation % PickHistory);
            if (generation < 0 || historyGenerations[slot] != generation || historySources[slot] == null || index < 0 || index >= historySources[slot].Count)
                return "instance list no longer known, pick again";

            Source source = historySources[slot][index];
            if (source.label != null)
                return source.label + (source.labelMaterial != null ? "\nmaterial properties: " + DescribeMaterialProperties(source.labelMaterial) : "") +
                       DescribeRtMaterial(source);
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

            string submesh = "";
            // The BLAS geometry is the submesh, or its position in the registered subset
            int[] subset = source.entry?.subset;
            if (geometry >= 0 && subset != null) geometry = geometry < subset.Length ? subset[geometry] : -1;
            if (geometry >= 0 && !source.staticBatch && source.skinned == null)
            {
                Material[] shared = renderer.sharedMaterials;
                Material hitMaterial = geometry < shared.Length ? shared[geometry] : null;
                submesh = $"\nhit submesh {geometry}: " + (hitMaterial == null ? "no material" :
                          $"{hitMaterial.name} ({(hitMaterial.shader != null ? hitMaterial.shader.name : "no shader")}, queue {hitMaterial.renderQueue}), " +
                          $"alpha tested {(source.materialSet >= 0 && IsAlphaTested(hitMaterial) ? (IsGlass(hitMaterial) ? "yes (glass mask)" : "yes") : "no")}");
                submesh += DescribeTriangle(renderer, mesh, geometry, primitive, hitMaterial, hitPoint, shadowPick);
            }
            else if (geometry >= 0)
                submesh = $"\nhit geometry {geometry}" + (source.staticBatch ? " of the static batch" : "");

            string emission = "";
            if (source.emissive.driver != EmissiveDriver.None)
            {
                emission = $"\nemission driver {source.emissive.driver} ({source.emissive.property}): instance color {InstanceEmissiveOf(source)}";
                if (renderer.HasPropertyBlock())
                {
                    if (propertyBlock == null) propertyBlock = new MaterialPropertyBlock();
                    renderer.GetPropertyBlock(propertyBlock);
                    emission += $", property block {source.emissive.property} {propertyBlock.GetColor(source.emissive.property)}";
                }
                else emission += ", no property block";
            }

            string rt = DescribeRtMaterial(source);

            return $"{string.Join("/", path)}\n" +
                   $"layer {renderer.gameObject.layer}, {origin}, {(source.skinned != null ? "skinned, " : "")}shadows {renderer.shadowCastingMode}, " +
                   $"mask 0x{source.mask:X}, mesh id {source.entry?.id}\n" +
                   $"mesh {(mesh != null ? $"{mesh.name} ({mesh.vertexCount} vertices{(mesh.isReadable ? "" : ", not readable")})" : "none")}, size {renderer.bounds.size}\n" +
                   $"materials: {string.Join(", ", materials)}" + emission + submesh + rt;
        }

        static string DescribeMaterialProperties(Material material)
        {
            var properties = new List<string>();
            Shader shader = material.shader;
            for (int i = 0; shader != null && i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                switch (shader.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color: properties.Add($"{name}={material.GetColor(name)}"); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Vector: properties.Add($"{name}={material.GetVector(name)}"); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture:
                        Texture texture = material.GetTexture(name);
                        properties.Add($"{name}={(texture != null ? texture.name : "none")}"); break;
                    default: properties.Add($"{name}={material.GetFloat(name)}"); break;
                }
            }
            return $"keywords [{string.Join(" ", material.shaderKeywords)}], " + string.Join(", ", properties);
        }

        // Pick tool: what the ray tracing world has for the source: its material set's entries and their textures
        static string DescribeRtMaterial(Source source)
        {
            string text = $"\nRT: material set {source.materialSet}, mesh {(source.entry == null ? "none" : source.entry.alphaData ? "with vertex data" : "without vertex data")}" +
                          (source.parallaxGround ? $", Parallax ground, instance color {InstanceTerrainColorOf(source.renderer)}" : "") +
                          (source.parallaxTerrain ? ", Parallax terrain" : "");
            MaterialSetEntry set = null;
            foreach (MaterialSetEntry candidate in materialSets.Values)
                if (candidate.id == source.materialSet) { set = candidate; break; }
            if (source.materialSet >= 0 && set == null) return text + " (not in the cache)";
            if (set == null || set.entries == null) return text;

            for (int i = 0; i < set.entries.Length; i++)
            {
                MaterialEntry e = set.entries[i];
                text += $"\n  entry {i}: flags {e.flags}, color {e.color}, albedo {DescribeRtTexture(e.albedoTextureId)}, alpha {DescribeRtTexture(e.textureId)} cutoff {e.cutoff}";
                if (e.albedo2TextureId >= 0 || e.maskTextureId >= 0)
                    text += $", albedo2 {DescribeRtTexture(e.albedo2TextureId)} color2 {e.color2}, mask {DescribeRtTexture(e.maskTextureId)}";
                if (e.specularTextureId >= 0 || e.emissiveTextureId >= 0)
                    text += $", specular {DescribeRtTexture(e.specularTextureId)}, emissive {DescribeRtTexture(e.emissiveTextureId)}";
            }
            return text;
        }

        static string DescribeRtTexture(int id)
        {
            if (id < 0) return "none";
            foreach (TextureEntry entry in textures.Values)
            {
                if (entry.id != id) continue;
                Texture texture = entry.texture;
                if (texture == null) return $"{id} (destroyed)";
                string format = texture is Texture2D t2 ? t2.format.ToString() : texture.GetType().Name;
                return $"{id} ({texture.name}, {format} {texture.width}x{texture.height}, {texture.mipmapCount} mips, ptr 0x{texture.GetNativeTexturePtr().ToInt64():X})";
            }
            return $"{id} (released)";
        }

        // Pick tool: the triangle hit, its UVs and texel (to tell glass apart from what shares its submesh and material)
        static string DescribeTriangle(Renderer renderer, Mesh mesh, int submesh, int primitive, Material material, Vector3? hitPoint,
                                       RaytracingCamera.ShadowPick shadowPick)
        {
            if (mesh == null || primitive < 0 || submesh >= mesh.subMeshCount) return "";
            if (!mesh.isReadable) return $"\ntriangle {primitive} (mesh not readable)";
            try
            {
                int[] indices = mesh.GetIndices(submesh);
                int triangles = indices.Length / 3;
                if (primitive >= triangles) return $"\ntriangle {primitive} of {triangles}?";

                int a = indices[primitive * 3], b = indices[primitive * 3 + 1], c = indices[primitive * 3 + 2];
                Vector3[] vertices = mesh.vertices;
                // In the ray traced world (an interior: through its internal space mapping, as TryGetTransform)
                Matrix4x4 toWorld = renderer.localToWorldMatrix;
                InternalModel interior = renderer.GetComponentInParent<InternalModel>();
                if (interior != null && InternalSpace.Instance != null && FlightGlobals.ActiveVessel != null)
                    toWorld = InternalToWorld(interior) * toWorld;
                Vector3 pa = toWorld.MultiplyPoint3x4(vertices[a]), pb = toWorld.MultiplyPoint3x4(vertices[b]), pc = toWorld.MultiplyPoint3x4(vertices[c]);
                Vector3 normal = Vector3.Cross(pb - pa, pc - pa);
                string text = $"\ntriangle {primitive} of {triangles} (vertices {a}, {b}, {c}), area {normal.magnitude * 0.5f:F2} m², " +
                              $"normal {normal.normalized:F2}, local center {(vertices[a] + vertices[b] + vertices[c]) / 3f:F2}" +
                              (toWorld.determinant < 0f ? ", mirrored" : "");
                if (shadowPick != null)
                {
                    // Out of the front face (mirrored: the winding turns with it). Exact while paused: the craft as it is now
                    Vector3 front = toWorld.determinant < 0f ? -normal.normalized : normal.normalized;
                    Vector3 origin = shadowPick.origin, pixelNormal = shadowPick.normal;
                    text += $"\nshadow ray from {origin.ToString("F3")}, {Vector3.Dot(origin - pa, front):F4} m in front of the triangle's plane, " +
                            $"view depth {shadowPick.origin.w:F3}, {(origin - shadowPick.cameraPosition).magnitude:F3} m from the camera, " +
                            $"camera {Vector3.Dot(shadowPick.cameraPosition - pa, front):F3} m in front of the plane | towards the light {shadowPick.towardsLight.ToString("F3")}, " +
                            $"facing it: triangle {Vector3.Dot(front, shadowPick.towardsLight):F3}, pixel {Vector3.Dot(pixelNormal, shadowPick.towardsLight):F3} " +
                            $"(pixel normal {pixelNormal.ToString("F3")}, triangle {front.ToString("F3")})";
                }

                var uvs = new List<Vector2>();
                for (int channel = 0; channel < 2; channel++)
                {
                    mesh.GetUVs(channel, uvs);
                    if (uvs.Count != mesh.vertexCount) continue;
                    Vector2 center = (uvs[a] + uvs[b] + uvs[c]) / 3f;
                    string at = "the center";
                    if (hitPoint.HasValue)
                    {
                        // The hit's barycentrics on the triangle (world space), its UV
                        Vector3 e1 = pb - pa, e2 = pc - pa, d = hitPoint.Value - pa;
                        float d11 = Vector3.Dot(e1, e1), d12 = Vector3.Dot(e1, e2), d22 = Vector3.Dot(e2, e2);
                        float d1 = Vector3.Dot(d, e1), d2 = Vector3.Dot(d, e2), det = d11 * d22 - d12 * d12;
                        if (Mathf.Abs(det) > 1e-12f)
                        {
                            float v = (d22 * d1 - d12 * d2) / det, w = (d11 * d2 - d12 * d1) / det;
                            center = uvs[a] * (1f - v - w) + uvs[b] * v + uvs[c] * w;
                            at = $"the hit (barycentrics {v:F3}, {w:F3}, {(hitPoint.Value - pa - e1 * v - e2 * w).magnitude:F3} m off the plane)";
                        }
                    }
                    // UV units per world meter along the triangle's edges (texture tiling as seen in the world)
                    float worldEdges = (pb - pa).magnitude + (pc - pb).magnitude + (pa - pc).magnitude;
                    float uvEdges = (uvs[b] - uvs[a]).magnitude + (uvs[c] - uvs[b]).magnitude + (uvs[a] - uvs[c]).magnitude;
                    text += $"\nuv{channel}: {Uv(uvs[a])} {Uv(uvs[b])} {Uv(uvs[c])}, at {at} {Uv(center)}, " +
                            $"{(worldEdges > 0f ? uvEdges / worldEdges : 0f):F4} per m";

                    if (channel != 0 || material == null) continue;
                    foreach (string property in new[] { "_MainTex", "_Illum", "_Emissive", "_EmissionMap", "_SpecMap" })
                    {
                        var texture = material.HasProperty(property) ? material.GetTexture(property) as Texture2D : null;
                        if (texture == null) continue;
                        Texture2D copy = ReadableCopy(texture);
                        Color texel = copy.GetPixelBilinear(center.x, center.y);
                        string file = SaveTriangleTexture(copy, $"{texture.name}_tri{primitive}", uvs[a], uvs[b], uvs[c]);
                        text += $"\n{property} {texture.name} {texture.width}x{texture.height} {texture.format}: texel at {at} " +
                                $"({texel.r:F3}, {texel.g:F3}, {texel.b:F3}, {texel.a:F3}), saved to {file}";
                    }
                }

                var colors = mesh.colors32;
                if (colors != null && colors.Length == mesh.vertexCount)
                    text += $"\nvertex colors {colors[a]} {colors[b]} {colors[c]}";

                if (material != null)
                {
                    var properties = new List<string>();
                    Shader shader = material.shader;
                    for (int i = 0; shader != null && i < shader.GetPropertyCount(); i++)
                    {
                        string name = shader.GetPropertyName(i);
                        switch (shader.GetPropertyType(i))
                        {
                            case UnityEngine.Rendering.ShaderPropertyType.Texture:
                                Texture t = material.GetTexture(name);
                                Vector2 scale = material.GetTextureScale(name), offset = material.GetTextureOffset(name);
                                properties.Add($"{name}={(t != null ? $"{t.name} {t.width}x{t.height}" : "none")} " +
                                               $"(scale {scale.x:G4}x{scale.y:G4}, offset {offset.x:G4}, {offset.y:G4})");
                                break;
                            case UnityEngine.Rendering.ShaderPropertyType.Color:
                            case UnityEngine.Rendering.ShaderPropertyType.Vector:
                                properties.Add($"{name}={material.GetVector(name)}");
                                break;
                            default:
                                properties.Add($"{name}={material.GetFloat(name)}");
                                break;
                        }
                    }
                    text += $"\nmaterial properties: {string.Join(", ", properties)}";
                }
                return text;
            }
            catch (System.Exception e)
            {
                return $"\ntriangle {primitive}: {e.Message}";
            }
        }

        static string Uv(Vector2 uv) => $"({uv.x:F4}, {uv.y:F4})";

        // Pick tool: CPU copies of textures (most aren't readable), through a render texture, kept for later picks
        static readonly Dictionary<Texture, Texture2D> readableCopies = new Dictionary<Texture, Texture2D>();

        static Texture2D ReadableCopy(Texture2D texture)
        {
            if (texture.isReadable) return texture;
            if (readableCopies.TryGetValue(texture, out Texture2D copy) && copy != null) return copy;

            var target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            RenderTexture previous = RenderTexture.active;
            Graphics.Blit(texture, target);
            RenderTexture.active = target;
            copy = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, true);
            copy.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            copy.Apply();
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            readableCopies[texture] = copy;
            return copy;
        }

        // The texture with the triangle's UV outline in magenta (alpha in a second file), next to KSP.log
        static string SaveTriangleTexture(Texture2D source, string name, Vector2 a, Vector2 b, Vector2 c)
        {
            foreach (char invalid in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
            int width = source.width, height = source.height;
            Color32[] pixels = source.GetPixels32();
            var alpha = new Color32[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                byte value = pixels[i].a;
                alpha[i] = new Color32(value, value, value, 255);
                pixels[i].a = 255;
            }

            void Line(Vector2 from, Vector2 to)
            {
                int steps = Mathf.Max(2, Mathf.CeilToInt(Mathf.Max(Mathf.Abs(to.x - from.x) * width, Mathf.Abs(to.y - from.y) * height) * 2f));
                for (int i = 0; i <= steps; i++)
                {
                    Vector2 uv = Vector2.Lerp(from, to, i / (float)steps);
                    int x = ((int)Mathf.Floor(uv.x * width) % width + width) % width;
                    int y = ((int)Mathf.Floor(uv.y * height) % height + height) % height;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int px = Mathf.Clamp(x + dx, 0, width - 1), py = Mathf.Clamp(y + dy, 0, height - 1);
                        pixels[py * width + px] = alpha[py * width + px] = new Color32(255, 0, 255, 255);
                    }
                }
            }
            Line(a, b); Line(b, c); Line(c, a);

            string folder = System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "Logs", "KSPRaytracing");
            System.IO.Directory.CreateDirectory(folder);
            var image = new Texture2D(width, height, TextureFormat.RGBA32, false);
            image.SetPixels32(pixels);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, name + ".png"), image.EncodeToPNG());
            image.SetPixels32(alpha);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, name + "_alpha.png"), image.EncodeToPNG());
            UnityEngine.Object.Destroy(image);
            return System.IO.Path.Combine(folder, name + ".png");
        }

        static bool TryGetTransform(Source source, out Matrix4x4 transform)
        {
            // Combined meshes of static batches are in world space
            if (source.staticBatch)
            {
                transform = Matrix4x4.identity;
                return true;
            }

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

            // The renderer's exact matrix in internal space (as the IVA camera draws it): a TRS of lossyScale loses mirrored
            // and skewed (non-uniform scale under a rotation) hierarchies, the traced interior then apart from the drawn one
            Transform t = source.renderer.transform;
            Matrix4x4 local = skinned ? Matrix4x4.TRS(t.position, t.rotation, Vector3.one) : source.renderer.localToWorldMatrix;

            if (!source.internalModelChecked)
            {
                source.internalModelChecked = true;
                source.internalModel = source.renderer.GetComponentInParent<InternalModel>();
            }
            transform = InternalToWorld(source.internalModel) * local;

            return true;
        }

        // Internal space to the world for an interior: through its part's transform, which moves like the rest of the
        // vessel every frame (KSP's InternalSpace.InternalToWorld can be a frame apart from the parts while the vessel
        // moves: the interior's shadows flickered against the outside parts). The fixed offset between the part and
        // its interior is measured once with KSP's mapping, its rotation snapped to the exact 90 degree steps.
        static readonly Dictionary<InternalModel, Matrix4x4> internalOffsets = new Dictionary<InternalModel, Matrix4x4>();

        public static Matrix4x4 InternalToWorld(InternalModel model)
        {
            if (model == null || model.part == null)
                return FrameInternalToWorldFrame == Time.frameCount ? FrameInternalToWorld :
                       Matrix4x4.TRS(InternalSpace.InternalToWorld(Vector3.zero), InternalSpace.InternalToWorld(Quaternion.identity), Vector3.one);

            Transform part = model.part.transform, interior = model.transform;
            if (!internalOffsets.TryGetValue(model, out Matrix4x4 offset))
            {
                // part local <- world <- internal space <- interior local
                Matrix4x4 ksp = Matrix4x4.TRS(InternalSpace.InternalToWorld(Vector3.zero), InternalSpace.InternalToWorld(Quaternion.identity), Vector3.one);
                offset = part.worldToLocalMatrix * ksp * interior.localToWorldMatrix;
                for (int row = 0; row < 3; row++)
                    for (int column = 0; column < 3; column++)
                    {
                        float v = offset[row, column];
                        if (Mathf.Abs(v) < 0.02f) offset[row, column] = 0f;
                        else if (Mathf.Abs(Mathf.Abs(v) - 1f) < 0.02f) offset[row, column] = Mathf.Sign(v);
                    }
                internalOffsets[model] = offset;
                Debug.Log($"[KSPRaytracing] Native scene: interior {model.internalName} of {model.part.partInfo?.name} placed with its part, offset\n{offset}");
            }
            return part.localToWorldMatrix * offset * interior.worldToLocalMatrix;
        }

        // The internal space to world mapping of this frame's scene (see Update)
        public static Matrix4x4 FrameInternalToWorld = Matrix4x4.identity;
        public static int FrameInternalToWorldFrame = -1;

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
            scanStaticBatches.Clear();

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

                CollectGlass();
                scanCandidates.Clear();
                scanSkinnedCandidates.Clear();
            }

            return done;
        }

        // What the helpers (SceneSources.Helper) concern: the renderers near a part with a depth mask that are drawn after
        // the mask, and the ones with layers over them. The rays that hit those look for the helpers.
        static readonly List<(Bounds bounds, int queue)> depthMasks = new List<(Bounds, int)>();

        // The layers over parts in the scene (SceneSources.Helper.Overlay), as of the last scan
        public static readonly List<Renderer> Overlays = new List<Renderer>();

        static void FlagHelpedSources()
        {
            depthMasks.Clear();
            Overlays.Clear();
            foreach (var source in sources.Values)
            {
                source.mask &= ~(BehindDepthMaskFlag | OverlaidFlag);
                if ((source.mask & DepthMaskFlag) == 0 || source.renderer == null) continue;
                Part part = SceneSources.MaskedPart(source.renderer);
                if (part == null || source.renderer.sharedMaterial == null) continue;

                Bounds bounds = source.renderer.bounds;
                foreach (Renderer renderer in part.FindModelComponents<Renderer>())
                    if (renderer is MeshRenderer && renderer.enabled) bounds.Encapsulate(renderer.bounds);
                depthMasks.Add((bounds, source.renderer.sharedMaterial.renderQueue));
            }

            foreach (var source in sources.Values)
            {
                if (source.renderer == null) continue;
                if ((source.mask & OverlayFlag) != 0)
                {
                    Overlays.Add(source.renderer);
                    Renderer overlaid = SceneSources.OverlaidBase(source.renderer);
                    if (overlaid != null && sources.TryGetValue(overlaid, out Source below)) below.mask |= OverlaidFlag;
                    continue;
                }
                if (depthMasks.Count == 0 || source.staticBatch || source.isInternal ||
                    (source.mask & (DepthMaskFlag | RaytracingScene.MaskTerrain | RaytracingScene.MaskWater)) != 0) continue;

                Material material = source.renderer.sharedMaterial;
                if (material == null) continue;
                Bounds bounds = source.renderer.bounds;
                foreach (var mask in depthMasks)
                {
                    if (material.renderQueue <= mask.queue || !mask.bounds.Intersects(bounds)) continue;
                    source.mask |= BehindDepthMaskFlag;
                    break;
                }
            }
        }

        static void FinishScan()
        {
            ProcessStaticBatches();

            scanRemove.Clear();
            foreach (var renderer in sources.Keys)
                if (!scanKeep.Contains(renderer)) scanRemove.Add(renderer);
            foreach (var renderer in scanRemove)
            {
                ReleaseOwnMeshes(sources[renderer]);
                sources.Remove(renderer);
            }
            FlagHelpedSources();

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

        static readonly HashSet<int> loggedLightmaps = new HashSet<int>();

        // RTGI diagnostics: renderers lit by Unity's baked lightmaps (their light isn't in the ray tracing world)
        static void LogLightmap(MeshRenderer renderer)
        {
            int index = renderer.lightmapIndex;
            if (index < 0 || index >= 0xFFFE || loggedLightmaps.Count > 50 || !loggedLightmaps.Add(renderer.GetInstanceID())) return;

            LightmapData[] maps = LightmapSettings.lightmaps;
            Texture2D map = maps != null && index < maps.Length ? maps[index].lightmapColor : null;
            Material material = renderer.sharedMaterial;
            Debug.Log($"[KSPRaytracing] RTGI: {renderer.name} (shader {(material != null && material.shader != null ? material.shader.name : "none")}) " +
                      $"uses baked lightmap {index} of {(maps != null ? maps.Length : 0)}, scale offset {renderer.lightmapScaleOffset}, " +
                      (map != null ? $"{map.name} {map.width}x{map.height} {map.format}" : "no texture") +
                      $", static batch {renderer.isPartOfStaticBatch}, lightmaps mode {LightmapSettings.lightmapsMode}");
        }

        static void ProcessRenderer(MeshRenderer renderer, int layerMask, float terrainDistance)
        {
            if (renderer != null) LogLightmap(renderer);
            if (renderer != null && renderer.isPartOfStaticBatch)
            {
                // No size filter: the batch's submeshes would change with the camera distance (registered again)
                if (!SceneSources.IsValidSource(renderer, layerMask, terrainDistance, true, ignoreSize: true)) return;
                Mesh combined = SceneSources.GetSourceMesh(renderer, out _);
                if (combined == null) return;
                if (!scanStaticBatches.TryGetValue(combined, out var members))
                    scanStaticBatches[combined] = members = new List<MeshRenderer>();
                members.Add(renderer);
                return;
            }

            bool known = sources.TryGetValue(renderer, out Source source);
            if (!SceneSources.IsValidSource(renderer, layerMask, terrainDistance, known, helpers: true)) return;

            SceneSources.Helper helper = SceneSources.HelperOf(renderer);
            if (helper == SceneSources.Helper.Overlay && !VertexDataForAll) return; // no materials: nothing to blend

            Mesh mesh = SceneSources.GetSourceMesh(renderer, out _);
            int materialSet;
            MeshEntry entry;
            EmissiveSetup emissive;
            float overlayChecked = 0f;
            bool deforming = false;

            HashSet<int> shadowless = SceneSources.ShadowlessSubmeshes(mesh);
            Material[] materials = renderer.sharedMaterials;
            if (helper != SceneSources.Helper.None)
            {
                emissive = default;
                materialSet = helper == SceneSources.Helper.Overlay ? GetMaterialSet(materials, mesh) : -1;
                entry = helper == SceneSources.Helper.Overlay
                    ? GetMeshEntry(mesh, NeedsVertexData(materialSet), ref scanRegistered, OverlayUvState(mesh, known ? source : null, out overlayChecked))
                    : GetMeshEntry(mesh, 0, ref scanRegistered);
            }
            else if (shadowless != null || HasUntracedSubmesh(materials, mesh.subMeshCount))
            {
                // Some submeshes cast no shadow (settings), aren't drawn or are blended over the others: registered without
                // them, the material set in the same order
                var subset = new List<int>();
                var subsetMaterials = new List<Material>();
                int hash = mesh.GetInstanceID();
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    if (shadowless != null && shadowless.Contains(i) || IsUntracedSubmesh(materials, i)) continue;
                    subset.Add(i);
                    subsetMaterials.Add(materials[i]);
                    hash = hash * 31 + i;
                }
                if (subset.Count == 0) return;

                emissive = EmissiveSetupOf(renderer, materials);
                currentEmissive = emissive;
                try { materialSet = GetMaterialSet(subsetMaterials.ToArray(), subset.Count); }
                finally { currentEmissive = default; }
                entry = GetSubsetEntry(mesh, subset, hash, NeedsVertexData(materialSet));
            }
            else
            {
                emissive = EmissiveSetupOf(renderer, materials);
                currentEmissive = emissive;
                try { materialSet = GetMaterialSet(materials, mesh); }
                finally { currentEmissive = default; }
                // Terrain quads swap their triangle list when a neighbour's subdivision changes (edge stitching), without a
                // change of vertex or index count: their edge state is part of what the registration depends on
                PQ quad = SceneSources.GetQuad(renderer);
                deforming = !SceneSources.IsTerrain(renderer) && IsDeforming(mesh);
                entry = deforming ? null : GetMeshEntry(mesh, NeedsVertexData(materialSet), ref scanRegistered, quad != null ? (int)quad.edgeState : -1);
            }
            if (entry == null && !deforming) return;
            if (entry != null) entry.lastUsedTime = Time.unscaledTime;

            if (!known)
            {
                bool isInternal = SceneSources.IsInternalSpaceObject(renderer);
                source = new Source
                {
                    renderer = renderer,
                    isInternal = isInternal,
                    mask = OneSided(SceneSources.CategoryMask(isInternal, SceneSources.IsTerrain(renderer), false, SceneSources.EffectiveLayer(renderer))) |
                           (helper == SceneSources.Helper.DepthMask ? DepthMaskFlag : helper == SceneSources.Helper.Overlay ? OverlayFlag : 0),
                };
                sources[renderer] = source;
            }

            if (deforming)
            {
                SetDeforming(source, mesh);
                source.materialSet = materialSet;
                source.emissive = materialSet >= 0 ? emissive : default;
                source.parallaxTerrain = source.parallaxGround = false;
                scanKeep.Add(renderer);
                return;
            }
            if (source.deforming != null) ReleaseOwnMeshes(source); // another mesh since

            source.entry = entry;
            if (helper == SceneSources.Helper.Overlay)
            {
                source.uvState = entry.contentState;
                source.uvCheckedTime = overlayChecked;
            }
            source.materialSet = entry.alphaData ? materialSet : -1;
            source.emissive = source.materialSet >= 0 ? emissive : default;
            source.parallaxTerrain = source.materialSet >= 0 && IsParallaxTerrain(renderer.sharedMaterial);
            source.parallaxGround = source.materialSet >= 0 && IsParallaxGround(renderer.sharedMaterials);
            scanKeep.Add(renderer);
        }

        // The UVs of a layer over a part, hashed: mods project them again on the same mesh (the soot streaks of Procedural
        // Tiled Heatshields, along the airflow), nothing in its signature changes. Compared every OverlayUvCheckSeconds.
        const float OverlayUvCheckSeconds = 2f;
        static readonly List<Vector2> uvScratch = new List<Vector2>();

        static int OverlayUvState(Mesh mesh, Source source, out float checkedTime)
        {
            checkedTime = source != null ? source.uvCheckedTime : 0f;
            if (source != null && Time.unscaledTime - checkedTime < OverlayUvCheckSeconds) return source.uvState;
            checkedTime = Time.unscaledTime;
            if (!mesh.isReadable) return -1;

            mesh.GetUVs(0, uvScratch);
            int hash = 17;
            for (int i = 0; i < uvScratch.Count; i++)
                hash = (hash * 31 + uvScratch[i].x.GetHashCode()) * 31 + uvScratch[i].y.GetHashCode();
            // Out of the camera's view Unity hasn't sent them to the GPU yet, where they're read
            if (source == null || hash != source.uvState) mesh.UploadMeshData(false);
            return hash;
        }

        // Without a material Unity doesn't draw a submesh
        static bool IsUntracedSubmesh(Material[] materials, int submesh) =>
            submesh >= materials.Length || SceneSources.IsBlendedOverlay(materials[submesh]);

        static bool HasUntracedSubmesh(Material[] materials, int subMeshCount)
        {
            for (int i = 0; i < subMeshCount; i++)
                if (IsUntracedSubmesh(materials, i)) return true;
            return false;
        }

        static bool IsParallaxTerrain(Material material) =>
            VertexDataForAll && material != null && material.shader != null && material.shader.name == ParallaxTerrainShader;

        static bool IsParallaxGround(Material[] materials)
        {
            if (!VertexDataForAll) return false;
            foreach (Material material in materials)
                if (material != null && material.shader != null && material.shader.name == ParallaxKscTerrainShader) return true;
            return false;
        }

        // The terrain color Parallax gives a KSC ground renderer (StructureGroundTerrain: the PQS's vertex color at its
        // structure), in the renderer's property block as _TerrainColor. Parallax fills it in only for the current main
        // body, when it gets to it, and leaves white otherwise (the white grass seen in flight): then ours, the same way
        // (StructureTerrainColorOf).
        static readonly int TerrainColorProperty = Shader.PropertyToID("_TerrainColor");

        static Color InstanceTerrainColorOf(Renderer renderer)
        {
            if (renderer.HasPropertyBlock())
            {
                if (propertyBlock == null) propertyBlock = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(propertyBlock);
                Color color = propertyBlock.GetColor(TerrainColorProperty);
                // Unset (Unity's zero) or Parallax's white placeholder: no terrain's vertex color is exactly white
                if (color != new Color(0f, 0f, 0f, 0f) && (color.r < 1f || color.g < 1f || color.b < 1f))
                    return color;
            }
            return StructureTerrainColorOf(renderer);
        }

        // Per structure (the renderer's ancestor right under its PQS), as Parallax's GetStructureTerrainColor and
        // GetTerrainColor: the PQS mods' vertex build at the structure's position, its vertex color. Cleared with the scene.
        static readonly Dictionary<Transform, Color> structureTerrainColors = new Dictionary<Transform, Color>();
        // Not public in KSP's assembly (Parallax builds against a publicized one)
        static readonly System.Reflection.FieldInfo PqsModsField = typeof(PQS).GetField("mods",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.MethodInfo PqsBuildHeightMethod = typeof(PQS).GetMethod("Mod_OnVertexBuildHeight",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            null, new[] { typeof(PQS.VertexBuildData), typeof(bool) }, null);
        static readonly Dictionary<Renderer, Color> rendererTerrainColors = new Dictionary<Renderer, Color>();

        static Color StructureTerrainColorOf(Renderer renderer)
        {
            if (rendererTerrainColors.TryGetValue(renderer, out Color known))
                return known;
            known = ComputeStructureTerrainColor(renderer);
            rendererTerrainColors[renderer] = known;
            return known;
        }

        static Color ComputeStructureTerrainColor(Renderer renderer)
        {
            PQS pqs = renderer.GetComponentInParent<PQS>();
            if (pqs == null) return Color.white;
            Transform structure = renderer.transform;
            while (structure.parent != null && structure.parent != pqs.transform)
                structure = structure.parent;
            if (structureTerrainColors.TryGetValue(structure, out Color color))
                return color;

            color = Color.white;
            var mods = PqsModsField?.GetValue(pqs) as PQSMod[];
            if (mods != null && PqsBuildHeightMethod != null)
            {
                try
                {
                    var data = new PQS.VertexBuildData
                    {
                        directionFromCenter = ((Vector3d)pqs.transform.InverseTransformPoint(structure.position)).normalized,
                        vertHeight = pqs.radius,
                    };
                    PqsBuildHeightMethod.Invoke(pqs, new object[] { data, true });
                    foreach (PQSMod mod in mods)
                        mod.OnVertexBuild(data);
                    color = data.vertColor;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[KSPRaytracing] Parallax KSC ground: terrain color of {structure.name} failed: {e.Message}");
                    color = Color.white;
                }
            }
            structureTerrainColors[structure] = color;
            Debug.Log($"[KSPRaytracing] Parallax KSC ground: {structure.name}'s terrain color {color} (computed: Parallax's property block " +
                      $"had none for {renderer.name})");
            return color;
        }

        // Alpha testing: a material in the alpha test render queue (or with an alpha test keyword) with a main texture. Not every cutout shader has a
        // _Cutoff property (stock ground scatter, Terrain/PQS/Aerial Cutout, has _texCutoff): the others use DefaultCutoff.
        const float DefaultCutoff = 0.5f;
        static readonly HashSet<Shader> loggedShaders = new HashSet<Shader>();

        // Also by keyword: Parallax's scatter materials enable ALPHA_CUTOFF but stay in the opaque queue
        // Glass drawn with an opaque emissive shader (the SPH's glass walls and roof share their material with the walls):
        // its emissive map lights the panes, used as a mask where rays pass (Settings.glassMaterials, by material name)
        public static readonly HashSet<string> GlassMaterials = new HashSet<string>();
        const float GlassThreshold = 0.25f; // emissive brightness above which a texel is glass

        static bool IsGlass(Material material) =>
            material != null && GlassMaterials.Count > 0 && GlassMaterials.Contains(material.name) &&
            material.HasProperty("_Illum") && material.GetTexture("_Illum") is Texture2D;

        static bool IsAlphaTested(Material material) => IsAlphaCut(material) || IsGlass(material);

        static bool IsAlphaCut(Material material)
        {
            if (material == null || material.renderQueue >= 3000) return false;

            bool alphaTest = material.renderQueue >= 2400 || material.IsKeywordEnabled("ALPHA_CUTOFF") || material.IsKeywordEnabled("_ALPHATEST_ON");
            // KSP's fairing shaders (KSP/Specular (Cutoff), KSP/Bumped Specular Opaque (Cutoff)...): no _Cutoff, they clip
            // on _Opacity (the editor's see-through panels), their texture's alpha is the specular: opaque
            if (alphaTest && !material.HasProperty("_Cutoff") && !material.HasProperty("_texCutoff") && material.HasProperty("_Opacity"))
                return false;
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

        // How often a material set's textures are compared with its materials' (TextureSignature)
        const float TextureCheckSeconds = 2f;
        static int rebuiltSetsLogged;
        static readonly List<int> texturePropertyIds = new List<int>();

        // The textures of the materials (their instance ids, 0 for none or destroyed), hashed
        static int TextureSignature(Material[] materials, int count)
        {
            int hash = 17;
            for (int i = 0; i < count && i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null) continue;
                texturePropertyIds.Clear();
                material.GetTexturePropertyNameIDs(texturePropertyIds);
                foreach (int property in texturePropertyIds)
                {
                    Texture texture = material.GetTexture(property);
                    hash = hash * 31 + (texture != null ? texture.GetInstanceID() : 0);
                }
            }
            return hash;
        }

        // The colors and factors of the materials that mods change at runtime (tiles charred by a reentry, soot building up),
        // hashed in steps too small to see, so a slow change doesn't build the set again each time
        static readonly int ColorProperty = Shader.PropertyToID("_Color");
        static readonly int[] FactorProperties = { Shader.PropertyToID("_Metal"), Shader.PropertyToID("_Smoothness"), Shader.PropertyToID("_GlossMapScale") };

        static int ColorSignature(Material[] materials, int count)
        {
            int hash = 17;
            for (int i = 0; i < count && i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null) continue;
                if (material.HasProperty(ColorProperty))
                {
                    Color color = material.GetColor(ColorProperty);
                    hash = (((hash * 31 + Mathf.RoundToInt(color.r * 32f)) * 31 + Mathf.RoundToInt(color.g * 32f)) * 31 +
                            Mathf.RoundToInt(color.b * 32f)) * 31 + Mathf.RoundToInt(color.a * 32f);
                }
                foreach (int property in FactorProperties)
                    if (material.HasProperty(property)) hash = hash * 31 + Mathf.RoundToInt(material.GetFloat(property) * 32f);
            }
            return hash;
        }

        static string MaterialNames(Material[] materials, int count)
        {
            var names = new List<string>();
            for (int i = 0; i < count && i < materials.Length; i++)
                names.Add(materials[i] != null ? materials[i].name : "none");
            return string.Join(", ", names);
        }

        // The renderer's material set (one entry per submesh), registered once per combination of materials; -1 when
        // none of its materials is alpha cut (always one with VertexDataForAll, unless it has no material)
        static int GetMaterialSet(Renderer renderer, Mesh mesh) => GetMaterialSet(renderer.sharedMaterials, mesh.subMeshCount);

        static int GetMaterialSet(Material[] materials, Mesh mesh) => GetMaterialSet(materials, mesh.subMeshCount);

        static int GetMaterialSet(Material[] materials, int subMeshCount)
        {

            bool anyAlpha = false, anyMaterial = false;
            keyBuilder.Length = 0;
            for (int i = 0; i < subMeshCount; i++)
            {
                Material material = i < materials.Length ? materials[i] : null;
                bool alpha = IsAlphaTested(material);
                anyAlpha |= alpha;
                anyMaterial |= material != null;
                keyBuilder.Append(alpha || (VertexDataForAll && material != null) ? material.GetInstanceID() : 0).Append(',');
            }
            if (!anyAlpha && !(VertexDataForAll && anyMaterial)) return -1;

            if (currentEmissive.driver != EmissiveDriver.None)
                keyBuilder.Append((int)currentEmissive.driver).Append(currentEmissive.property);
            string key = keyBuilder.ToString();
            if (materialSets.TryGetValue(key, out MaterialSetEntry set) && Time.unscaledTime - set.checkedTime >= TextureCheckSeconds)
            {
                // Its materials' textures replaced or destroyed since (Parallax's, through KSPTextureLoader, unloaded and
                // loaded again, or assigned once loaded): built again, or its textures gone it would be opaque and
                // untextured (the plugin's no data geometry info: flat white looking KSC ground, square tree leaves)
                set.checkedTime = Time.unscaledTime;
                int signature = TextureSignature(materials, subMeshCount);
                int colors = ColorSignature(materials, subMeshCount);
                if (signature == set.textureSignature && colors != set.colorSignature)
                {
                    // Only its colors: replaced under the same id, nothing using it is without materials meanwhile
                    set.colorSignature = colors;
                    RegisterMaterials(set, materials, subMeshCount);
                }
                if (signature != set.textureSignature)
                {
                    if (rebuiltSetsLogged < 20)
                    {
                        rebuiltSetsLogged++;
                        Debug.Log($"[KSPRaytracing] Native scene: material set {set.id} ({MaterialNames(materials, subMeshCount)}) built again, its textures changed");
                    }
                    NativePlugin.ReleaseMesh(set.id);
                    uv1MaterialSets.Remove(set.id);
                    materialSets.Remove(key);
                    set = null;
                }
            }
            if (set == null)
            {
                set = new MaterialSetEntry { id = nextMeshId++, checkedTime = Time.unscaledTime, textureSignature = TextureSignature(materials, subMeshCount),
                                             colorSignature = ColorSignature(materials, subMeshCount) };
                RegisterMaterials(set, materials, subMeshCount);
                materialSets[key] = set;
                if (set.needsUv1) uv1MaterialSets.Add(set.id);
            }

            // The textures stay registered as long as a set using them does (the plugin treats a set whose texture is
            // gone as opaque)
            set.lastUsedTime = Time.unscaledTime;
            foreach (TextureEntry texture in set.textures)
                texture.lastUsedTime = Time.unscaledTime;
            return set.id;
        }

        static void RegisterMaterials(MaterialSetEntry set, Material[] materials, int subMeshCount)
        {
            set.textures.Clear();
            var entries = new MaterialEntry[subMeshCount];
            for (int i = 0; i < subMeshCount; i++)
            {
                Material material = i < materials.Length ? materials[i] : null;
                entries[i] = MaterialEntryOf(material, set);
            }

            NativePlugin.RegisterMaterialSet(set.id, entries);
            set.entries = entries;
        }

        // A submesh's material: its main texture and color (VertexDataForAll), and the alpha test texture of alpha cut
        // materials (the main texture, or the emissive map of glass, both with the main texture's tiling)
        // The emissive color property MaterialEntryOf's material uses, null without
        static string emissiveProperty;

        static MaterialEntry MaterialEntryOf(Material material, MaterialSetEntry set)
        {
            emissiveProperty = null;
            var entry = new MaterialEntry
            {
                textureId = -1, albedoTextureId = -1, albedo2TextureId = -1, maskTextureId = -1,
                specularTextureId = -1, emissiveTextureId = -1,
                scaleX = 1f, scaleY = 1f, color = Color.white, color2 = Color.white,
                specularSt = new Vector4(1f, 1f, 0f, 0f), emissiveSt = new Vector4(1f, 1f, 0f, 0f),
                specular = Color.clear, emissive = Color.clear,
            };
            if (material == null) return entry;

            if (VertexDataForAll && SetSpecialMaterial(material, set, ref entry))
                return entry;

            Texture mainTexture = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
            string albedoProperty = "_MainTex";
            if (VertexDataForAll && !(mainTexture is Texture2D))
            {
                // Shaders without a main texture (terrain, KSC ground): the first color-like texture, if any
                albedoProperty = FallbackAlbedoProperty(material);
                mainTexture = albedoProperty != null ? material.GetTexture(albedoProperty) : null;
            }
            if (mainTexture != null)
            {
                Vector2 scale = material.GetTextureScale(albedoProperty), offset = material.GetTextureOffset(albedoProperty);
                entry.scaleX = scale.x; entry.scaleY = scale.y; entry.offsetX = offset.x; entry.offsetY = offset.y;
            }

            if (VertexDataForAll)
            {
                // Without a main texture or color (PQS terrain shaders): mid grey
                if (material.HasProperty("_Color")) entry.color = material.GetColor("_Color");
                else if (!(mainTexture is Texture2D)) entry.color = new Color(0.5f, 0.5f, 0.5f, 1f);

                if (mainTexture is Texture2D)
                {
                    TextureEntry albedo = GetTexture(mainTexture);
                    set.textures.Add(albedo);
                    entry.albedoTextureId = albedo.id;
                }

                SetSpecularAndEmissive(material, set, ref entry, IsAlphaCut(material) || material.renderQueue >= 3000);

                // Driven at runtime: the instance's color (InstanceEmissiveOf) times this one's (NightLight: the material's,
                // a factor; otherwise white, the instance's is the color)
                if (emissiveProperty != null && currentEmissive.driver != EmissiveDriver.None && emissiveProperty == currentEmissive.property &&
                    (currentEmissive.driver != EmissiveDriver.NightLight || IsNightLight(material)))
                {
                    entry.flags |= MaterialInstanceEmissive;
                    if (currentEmissive.driver != EmissiveDriver.NightLight) entry.emissive = Color.white;
                }
            }

            // Parallax's scatters (Custom/ParallaxInstanced*): times their terrain color, carried by the instance
            if (VertexDataForAll && material.shader != null && material.shader.name.StartsWith("Custom/ParallaxInstanced"))
                entry.flags |= MaterialTerrainTint;

            if (IsGlass(material))
            {
                TextureEntry mask = GetTexture(material.GetTexture("_Illum"));
                set.textures.Add(mask);
                entry.textureId = mask.id;
                entry.cutoff = -GlassThreshold;
            }
            else if (IsAlphaCut(material))
            {
                TextureEntry texture = GetTexture(mainTexture);
                set.textures.Add(texture);
                entry.textureId = texture.id;
                entry.cutoff = GetCutoff(material);
            }
            return entry;
        }

        // RTGI: materials whose albedo isn't a main texture times a color. The KSC ground (KSP/Scenery/Diffuse Ground KSC*):
        // grass and tarmac, each with its color, blended by a mask. PQS terrain (Terrain/PQS/*): the vertex colors, the
        // planet's color map (its textures are a world space atlas, the mesh UVs aren't theirs).
        static bool SetSpecialMaterial(Material material, MaterialSetEntry set, ref MaterialEntry entry)
        {
            string shader = material.shader != null ? material.shader.name : "";
            if (shader.StartsWith("Terrain/PQS/") && shader.Contains("Ocean"))
            {
                // Water (IncludeWater): deep blue-green, Fresnel-ish dielectric specular, smooth
                entry.flags = 0;
                entry.color = WaterColor;
                entry.specular = new Color(0.02f, 0.02f, 0.02f, 0.92f);
                return true;
            }
            if (shader.StartsWith("Terrain/PQS/") && material.HasProperty("_texCutoff") &&
                material.HasProperty("_MainTex") && material.GetTexture("_MainTex") is Texture2D scatterTexture)
            {
                // Stock land scatter (Terrain/PQS/Aerial Cutout: trees, rocks): its texture, alpha cut at _texCutoff, not
                // the terrain's vertex colors (white squares). Its _Color is no albedo tint (0.1 grey, alpha 0.4).
                TextureEntry texture = GetTexture(scatterTexture);
                set.textures.Add(texture);
                entry.flags = 0;
                entry.albedoTextureId = entry.textureId = texture.id;
                Vector2 scale = material.GetTextureScale("_MainTex"), offset = material.GetTextureOffset("_MainTex");
                entry.scaleX = scale.x; entry.scaleY = scale.y; entry.offsetX = offset.x; entry.offsetY = offset.y;
                entry.cutoff = GetCutoff(material);
                return true;
            }
            if (shader.StartsWith("Terrain/PQS/"))
            {
                entry.flags = MaterialVertexColor;
                return true;
            }

            if (shader == ParallaxTerrainShader && material.HasProperty("_MainTexLow"))
            {
                SetParallaxTerrain(material, set, ref entry);
                return true;
            }
            if (shader == ParallaxKscTerrainShader && material.HasProperty("_TarmacTexture"))
            {
                SetParallaxKscTerrain(material, set, ref entry);
                return true;
            }

            if (shader.StartsWith("KSP/Scenery/Diffuse Ground KSC") && material.HasProperty("_NearGrassTexture"))
            {
                entry.flags = MaterialBlend | MaterialFirstObjectXZ;
                entry.albedoTextureId = TextureIdOf(material, "_NearGrassTexture", set, out Vector4 grassSt);
                entry.scaleX = grassSt.x * KscGrassPerMeter; entry.scaleY = grassSt.y * KscGrassPerMeter;
                entry.offsetX = grassSt.z; entry.offsetY = grassSt.w;
                if (material.HasProperty("_GrassColor")) entry.color = material.GetColor("_GrassColor");
                entry.albedo2TextureId = TextureIdOf(material, "_TarmacTexture", set, out entry.st2);
                // _TarmacColor left out: 0.887 on the facility grounds, 1 on the fillers, while the game shows the tarmac
                // evenly (it would be 11% darker around the VAB and tracking station otherwise)
                entry.maskTextureId = TextureIdOf(material, "_BlendMaskTexture", set, out entry.maskSt);
                set.needsUv1 = true; // the mask covers the whole ground piece in UV1, UV0 tiles the grass and tarmac
                return true;
            }
            return false;
        }

        // Parallax Continued's terrain shaders, which replace the PQS terrain's (Terrain/PQS/*) and the KSC ground's
        // (KSP/Scenery/Diffuse Ground KSC*). Without them both fell back to one texture on the mesh UVs: the terrain a
        // flat sand color (_MainTexLow on the quads' UVs, which aren't its), the KSC grounds flat tarmac grey.
        const string ParallaxTerrainShader = "Custom/Parallax", ParallaxKscTerrainShader = "Custom/ParallaxKSCTerrain";

        // Parallax's texture blend keywords (set from the body's terrain altitudes against the blend ranges), in
        // MaterialEntry.maskSt.w for Surface.hlsli: 0 all three by altitude, 1 low and mid, 2 mid and high, 3-5 one of them
        static readonly string[] ParallaxBlendKeywords =
            { "PARALLAX_FULL", "PARALLAX_DOUBLE_LOWMID", "PARALLAX_DOUBLE_MIDHIGH", "PARALLAX_SINGLE_LOW", "PARALLAX_SINGLE_MID", "PARALLAX_SINGLE_HIGH" };

        static int ParallaxBlendMode(Material material)
        {
            for (int i = 0; i < ParallaxBlendKeywords.Length; i++)
                if (material.IsKeywordEnabled(ParallaxBlendKeywords[i])) return i;
            return 0;
        }

        static float FloatOf(Material material, string property, float fallback) =>
            material.HasProperty(property) ? material.GetFloat(property) : fallback;

        // Custom/Parallax (MaterialParallaxTerrain, see Surface.hlsli): its low, mid, high and steep textures, world mapped
        // (biplanar on the planet relative position, _Tiling per meter), blended by altitude (_LowMidBlend*, _MidHighBlend*)
        // and slope (_Steep*), each mixed with the vertex colors by its channel of the influence map (Parallax always
        // enables INFLUENCE_MAPPING on the terrain). The texture slots: albedo low, albedo2 mid, mask high, specular steep,
        // emissive the influence map. The instance gives the planet's center and radius (NativeScene's instances of
        // Parallax terrain, InstancePlanetOf).
        static void SetParallaxTerrain(Material material, MaterialSetEntry set, ref MaterialEntry entry)
        {
            entry.flags = MaterialParallaxTerrain;
            entry.albedoTextureId = TextureIdOf(material, "_MainTexLow", set, out _);
            entry.albedo2TextureId = TextureIdOf(material, "_MainTexMid", set, out _);
            entry.maskTextureId = TextureIdOf(material, "_MainTexHigh", set, out _);
            entry.specularTextureId = TextureIdOf(material, "_MainTexSteep", set, out _);
            entry.emissiveTextureId = TextureIdOf(material, "_InfluenceMap", set, out _);

            float tiling = FloatOf(material, "_Tiling", 0.2f);
            entry.scaleX = tiling; entry.scaleY = tiling; entry.offsetX = 0f; entry.offsetY = 0f;
            entry.st2 = new Vector4(FloatOf(material, "_LowMidBlendStart", 1f), FloatOf(material, "_LowMidBlendEnd", 2f),
                                    FloatOf(material, "_MidHighBlendStart", 4f), FloatOf(material, "_MidHighBlendEnd", 5f));
            entry.maskSt = new Vector4(FloatOf(material, "_SteepPower", 1f), FloatOf(material, "_SteepContrast", 1f),
                                       FloatOf(material, "_SteepMidpoint", 0f), ParallaxBlendMode(material));
            entry.color = Color.white;
            entry.specular = Color.clear;
            entry.emissive = Color.clear;

            Shader shader = material.shader;
            if (loggedSurfaceShaders.Add(shader))
                Debug.Log($"[KSPRaytracing] RTGI: Parallax terrain (material {material.name}): blend {ParallaxBlendKeywords[(int)entry.maskSt.w]}, " +
                          $"tiling {tiling}, altitudes {entry.st2}, steep {entry.maskSt}, textures low {entry.albedoTextureId}, " +
                          $"mid {entry.albedo2TextureId}, high {entry.maskTextureId}, steep {entry.specularTextureId}, influence {entry.emissiveTextureId}");
        }

        // Custom/ParallaxKSCTerrain: as the stock KSC ground (MaterialBlend), its tarmac (_TarmacTexture times
        // _TarmacColor, UV0) over the terrain by _BlendMaskTexture (UV1, or UV0 with _BlendMaskUsesUV0). The terrain part is
        // one of Parallax's textures, mapped on the pieces' XZ plane at _Tiling per meter: the mid one (Kerbin's grass,
        // where the KSC stands), or the only one of a single texture body, mixed towards _TerrainColor times its luminance
        // by its channel of the influence map (MaterialParallaxInfluence: the texture alone is a saturated lime green).
        // _TerrainColor is per renderer (its property block, Parallax's terrain color under the KSC): the instance's
        // (InstanceTerrainColorOf), times the material's (white) here.
        // Its altitude and slope blend are left out (no slots left).
        static void SetParallaxKscTerrain(Material material, MaterialSetEntry set, ref MaterialEntry entry)
        {
            int mode = ParallaxBlendMode(material);
            string terrain = mode == 3 ? "_MainTexLow" : mode == 5 ? "_MainTexHigh" : "_MainTexMid";
            entry.flags = MaterialBlend | MaterialFirstObjectXZ;
            entry.albedoTextureId = TextureIdOf(material, terrain, set, out _);
            float tiling = FloatOf(material, "_Tiling", 0.2f);
            entry.scaleX = tiling; entry.scaleY = tiling; entry.offsetX = 0f; entry.offsetY = 0f;
            Color terrainColor = material.HasProperty("_TerrainColor") ? material.GetColor("_TerrainColor") : Color.white;
            entry.color = new Color(terrainColor.r, terrainColor.g, terrainColor.b, 1f);
            entry.emissiveTextureId = TextureIdOf(material, "_InfluenceMap", set, out _);
            if (entry.emissiveTextureId >= 0)
            {
                entry.flags |= MaterialParallaxInfluence;
                entry.emissiveSt = terrain == "_MainTexLow" ? new Vector4(1f, 0f, 0f, 0f) : terrain == "_MainTexHigh" ? new Vector4(0f, 0f, 1f, 0f) : new Vector4(0f, 1f, 0f, 0f);
            }
            entry.emissive = Color.clear;

            entry.albedo2TextureId = TextureIdOf(material, "_TarmacTexture", set, out entry.st2);
            Color tarmac = material.HasProperty("_TarmacColor") ? material.GetColor("_TarmacColor") : Color.white;
            entry.color2 = new Color(tarmac.r, tarmac.g, tarmac.b, 1f);
            entry.maskTextureId = TextureIdOf(material, "_BlendMaskTexture", set, out entry.maskSt);
            set.needsUv1 = FloatOf(material, "_BlendMaskUsesUV0", 0f) <= 0.5f;

            Shader shader = material.shader;
            if (loggedSurfaceShaders.Add(shader))
                Debug.Log($"[KSPRaytracing] RTGI: Parallax KSC ground (material {material.name}): terrain {terrain} at {tiling} per meter, " +
                          $"influence {entry.emissiveTextureId} channel {entry.emissiveSt}, terrain color {entry.color}, " +
                          $"tarmac {entry.albedo2TextureId} times {entry.color2}, mask {entry.maskTextureId} on {(set.needsUv1 ? "UV1" : "UV0")}");
        }

        // The planet a Parallax terrain instance's material needs (MaterialParallaxTerrain): its center in the renderer's
        // object space, its radius in w (positive: Lights.hlsli's owners are in w too, negative). Parallax's own: the
        // current main body (_PlanetOrigin, _PlanetRadius). The center is found in doubles: hundreds of km away.
        static Color InstancePlanetOf(Renderer renderer)
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null) return Color.clear;
            Transform t = renderer.transform;
            Vector3 center = t.InverseTransformVector((Vector3)(body.position - (Vector3d)t.position));
            return new Color(center.x, center.y, center.z, (float)body.Radius);
        }

        public static Color WaterColor = new Color(0.02f, 0.06f, 0.08f, 1f);

        static readonly HashSet<Shader> loggedSurfaceShaders = new HashSet<Shader>();

        // RTGI: the material's specular (color and smoothness) and emission, from KSP's shaders (_SpecColor and _Shininess
        // with the mask in the main texture's alpha, or _SpecMap and _SpecTint; _Emissive times _EmissiveColor) or Unity's
        // Standard (_Metallic/_MetallicGlossMap, _SpecColor/_SpecGlossMap, _Glossiness; _EmissionMap times _EmissionColor).
        // Material values only: what KSP drives through property blocks (thermal glow, animated lights) isn't seen.
        // transparentAlpha: the main texture's alpha is coverage, not a specular mask. Logs each shader's sources once.
        static void SetSpecularAndEmissive(Material material, MaterialSetEntry set, ref MaterialEntry entry, bool transparentAlpha)
        {
            var mainSt = new Vector4(entry.scaleX, entry.scaleY, entry.offsetX, entry.offsetY);
            string specularSource = "none", emissiveSource = "none";

            bool standard = material.HasProperty("_Glossiness") || material.HasProperty("_GlossMapScale");
            if (standard && material.HasProperty("_Metallic"))
            {
                // Metallic workflow: the map's r is metallic and its alpha the smoothness (both on the main UVs)
                entry.flags |= MaterialMetallic;
                entry.specularTextureId = TextureIdOf(material, "_MetallicGlossMap", set, out _);
                bool map = entry.specularTextureId >= 0;
                float metallic = map ? 1f : material.GetFloat("_Metallic");
                float smoothness = map && material.HasProperty("_GlossMapScale") ? material.GetFloat("_GlossMapScale") :
                                   material.HasProperty("_Glossiness") ? material.GetFloat("_Glossiness") : 0.5f;
                if (map) { entry.flags |= MaterialSmoothnessInSpecularAlpha; entry.specularSt = mainSt; }
                entry.specular = new Color(metallic, 0f, 0f, smoothness);
                specularSource = map ? "_MetallicGlossMap" : $"_Metallic {metallic:F2}";
            }
            else if (standard && material.HasProperty("_SpecColor"))
            {
                entry.specularTextureId = TextureIdOf(material, "_SpecGlossMap", set, out _);
                bool map = entry.specularTextureId >= 0;
                Color color = map ? Color.white : material.GetColor("_SpecColor");
                float smoothness = map && material.HasProperty("_GlossMapScale") ? material.GetFloat("_GlossMapScale") :
                                   material.HasProperty("_Glossiness") ? material.GetFloat("_Glossiness") : 0.5f;
                if (map) { entry.flags |= MaterialSmoothnessInSpecularAlpha; entry.specularSt = mainSt; }
                entry.specular = new Color(color.r, color.g, color.b, smoothness);
                specularSource = map ? "_SpecGlossMap" : "_SpecColor";
            }
            else if (material.HasProperty("_MetallicGlossMap") && material.HasProperty("_Metal") && material.HasProperty("_Smoothness"))
            {
                // TexturesUnlimited's TU/Metallic: as Unity's, both factors times the map (white without one). With its stock
                // specular keyword the smoothness is in the main texture's alpha: the middle, for want of it
                entry.flags |= MaterialMetallic;
                entry.specularTextureId = TextureIdOf(material, "_MetallicGlossMap", set, out _);
                bool map = entry.specularTextureId >= 0, stockSpecular = material.IsKeywordEnabled("TU_STOCK_SPEC");
                if (map) entry.specularSt = mainSt;
                if (map && !stockSpecular) entry.flags |= MaterialSmoothnessInSpecularAlpha;
                entry.specular = new Color(material.GetFloat("_Metal"), 0f, 0f, material.GetFloat("_Smoothness") * (stockSpecular ? 0.5f : 1f));
                specularSource = $"TU {(map ? "_MetallicGlossMap" : "without a map")}, _Metal {entry.specular.r:F2}, _Smoothness {entry.specular.a:F2}";
            }
            else if (material.HasProperty("_Shininess") && (material.HasProperty("_SpecColor") || material.HasProperty("_SpecTint")))
            {
                // KSP (Blinn-Phong, exponent _Shininess * 128): the smoothness of a GGX lobe of about the same width
                float exponent = Mathf.Max(material.GetFloat("_Shininess") * 128f, 1f);
                float smoothness = 1f - Mathf.Sqrt(Mathf.Sqrt(2f / (exponent + 2f)));
                Color color = material.GetColor(material.HasProperty("_SpecTint") ? "_SpecTint" : "_SpecColor");
                entry.specular = new Color(color.r, color.g, color.b, smoothness);

                entry.specularTextureId = TextureIdOf(material, "_SpecMap", set, out entry.specularSt);
                if (entry.specularTextureId >= 0)
                {
                    specularSource = "_SpecMap";
                }
                else if (entry.albedoTextureId >= 0 && !transparentAlpha)
                {
                    entry.flags |= MaterialSpecularInAlbedoAlpha;
                    specularSource = "_MainTex alpha";
                }
                else
                {
                    specularSource = "the color";
                }
                specularSource += $", shininess {material.GetFloat("_Shininess"):F3}";
            }

            if (material.HasProperty("_EmissiveColor") && material.HasProperty("_Illum") && material.GetTexture("_Illum") is Texture2D)
            {
                // KSP/Scenery/Emissive/Lightmapper (the VAB's and SPH's interiors, and our stand-in for it): _Illum times
                // _EmissiveColor times _Emission, the lit window panes and lamps (the panes also glass: see through for the
                // shadow rays only, AlphaTest.hlsli)
                entry.emissive = material.GetColor("_EmissiveColor") * (material.HasProperty("_Emission") ? material.GetFloat("_Emission") : 1f);
                entry.emissiveTextureId = TextureIdOf(material, "_Illum", set, out _);
                entry.emissiveSt = mainSt;
                emissiveSource = $"_Illum {material.GetTexture("_Illum").name} times _EmissiveColor {entry.emissive}";
                emissiveProperty = "_EmissiveColor";
            }
            else if (material.HasProperty("_EmissiveColor") && material.HasProperty("_Emissive"))
            {
                entry.emissive = Emitted(material.GetColor("_EmissiveColor"), "_EmissiveColor");
                entry.emissiveTextureId = TextureIdOf(material, "_Emissive", set, out _);
                entry.emissiveSt = mainSt; // on the main UVs (the shaders have no _Emissive_ST)
                emissiveSource = $"_Emissive {material.GetTexture("_Emissive")?.name ?? "none"} times _EmissiveColor {entry.emissive}";
                emissiveProperty = "_EmissiveColor";
            }
            else if (material.HasProperty("_EmissionColor") && material.IsKeywordEnabled("_EMISSION"))
            {
                entry.emissive = material.GetColor("_EmissionColor");
                entry.emissiveTextureId = TextureIdOf(material, "_EmissionMap", set, out _);
                entry.emissiveSt = mainSt;
                emissiveSource = entry.emissiveTextureId >= 0 ? "_EmissionMap" : "_EmissionColor";
                emissiveProperty = "_EmissionColor";
            }
            if (entry.emissive.maxColorComponent <= 0f && entry.emissiveTextureId < 0) entry.emissive = Color.clear;

            Shader shader = material.shader;
            if (shader != null && loggedSurfaceShaders.Add(shader))
                Debug.Log($"[KSPRaytracing] RTGI: shader {shader.name} (material {material.name}): specular from {specularSource}, " +
                          $"emission from {emissiveSource}");
        }

        // A texture property's registered texture (-1 without a 2D texture) and its scale and offset
        static int TextureIdOf(Material material, string property, MaterialSetEntry set, out Vector4 st)
        {
            st = new Vector4(1f, 1f, 0f, 0f);
            if (!material.HasProperty(property) || !(material.GetTexture(property) is Texture2D texture)) return -1;

            Vector2 scale = material.GetTextureScale(property), offset = material.GetTextureOffset(property);
            st = new Vector4(scale.x, scale.y, offset.x, offset.y);
            TextureEntry entry = GetTexture(texture);
            set.textures.Add(entry);
            return entry.id;
        }

        // Texture properties that hold no albedo
        static readonly string[] NonAlbedoNames = { "bump", "normal", "spec", "mask", "illum", "emiss", "occlusion", "_ao", "detail", "noise",
                                                    "height", "displac", "parallax", "cube", "reflect", "ramp", "influence", "fog", "light" };
        static readonly HashSet<Shader> loggedAlbedoShaders = new HashSet<Shader>();

        // RTGI: the albedo texture of a material without a _MainTex, null without one. Logs the shader's texture and color
        // properties once (what the choice was made from)
        static string FallbackAlbedoProperty(Material material)
        {
            Shader shader = material.shader;
            if (shader == null) return null;

            string chosen = null;
            var described = new List<string>();
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                if (type == UnityEngine.Rendering.ShaderPropertyType.Color)
                {
                    described.Add($"{name} = {material.GetColor(name)}");
                    continue;
                }
                if (type != UnityEngine.Rendering.ShaderPropertyType.Texture) continue;

                Texture texture = material.GetTexture(name);
                described.Add($"{name} = {(texture != null ? $"{texture.name} ({texture.GetType().Name})" : "none")}");
                string lower = name.ToLowerInvariant();
                if (chosen == null && texture is Texture2D && Array.TrueForAll(NonAlbedoNames, n => !lower.Contains(n)))
                    chosen = name;
            }

            if (loggedAlbedoShaders.Add(shader))
                Debug.Log($"[KSPRaytracing] RTGI: shader {shader.name} (material {material.name}) has no _MainTex, albedo from " +
                          $"{chosen ?? "its color only"}. Properties: {string.Join(", ", described)}");
            return chosen;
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
                    mask = SceneSources.CategoryMask(isInternal, false, true, SceneSources.EffectiveLayer(renderer)),
                    skinnedId = nextMeshId++,
                    pose = new float[bones.Length * 12],
                };
                NativePlugin.CreateSkinnedInstance(source.skinnedId, skin.id, bones.Length);
                sources[renderer] = source;
            }

            source.bones = bones;

            // Its materials (albedo, emission) for the vertex data the plugin skins with it
            EmissiveSetup emissive = EmissiveSetupOf(renderer, renderer.sharedMaterials);
            currentEmissive = emissive;
            try { source.materialSet = GetMaterialSet(renderer, renderer.sharedMesh); }
            finally { currentEmissive = default; }
            source.emissive = source.materialSet >= 0 ? emissive : default;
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

            var boneIndices = new int[vertices.Length * 4];
            var boneWeights = new float[vertices.Length * 4];
            for (int v = 0; v < vertices.Length; v++)
            {
                BoneWeight w = weights[v];
                boneIndices[v * 4] = w.boneIndex0; boneWeights[v * 4] = w.weight0;
                boneIndices[v * 4 + 1] = w.boneIndex1; boneWeights[v * 4 + 1] = w.weight1;
                boneIndices[v * 4 + 2] = w.boneIndex2; boneWeights[v * 4 + 2] = w.weight2;
                boneIndices[v * 4 + 3] = w.boneIndex3; boneWeights[v * 4 + 3] = w.weight3;
            }

            entry = new SkinnedEntry
            {
                mesh = mesh,
                id = nextMeshId++,
                signature = SceneSources.MeshSignature.From(mesh),
                bindposes = bindposes,
            };
            RegisterSkinnedData(entry.id, mesh, vertices, boneIndices, boneWeights);
            skinnedMeshes[key] = entry;
            registered++;
            return entry;
        }

        // A mesh for the plugin to skin, from its CPU copy: 4 bones and weights per vertex
        static void RegisterSkinnedData(int id, Mesh mesh, Vector3[] vertices, int[] boneIndices, float[] boneWeights)
        {
            var positions = new float[vertices.Length * 3];
            for (int v = 0; v < vertices.Length; v++)
            {
                positions[v * 3] = vertices[v].x;
                positions[v * 3 + 1] = vertices[v].y;
                positions[v * 3 + 2] = vertices[v].z;
            }

            var indices = new List<int>();
            var submeshIndexCounts = new int[mesh.subMeshCount];
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                mesh.GetIndices(indexScratch, i, true);
                indices.AddRange(indexScratch);
                submeshIndexCounts[i] = indexScratch.Count;
            }

            // Vertex data (world debug view, RTGI hits): normals (skinned by the plugin), UVs and colors, as the other
            // meshes' (KSPRT_RegisterMesh's attributes)
            float[] normals = null, uv0 = null, uv1 = null, colors = null;
            Vector3[] meshNormals = mesh.normals;
            if (meshNormals.Length == vertices.Length)
            {
                normals = new float[vertices.Length * 3];
                for (int v = 0; v < meshNormals.Length; v++)
                {
                    normals[v * 3] = meshNormals[v].x;
                    normals[v * 3 + 1] = meshNormals[v].y;
                    normals[v * 3 + 2] = meshNormals[v].z;
                }
            }
            var uvs = new List<Vector2>();
            for (int channel = 0; channel < 2; channel++)
            {
                mesh.GetUVs(channel, uvs);
                if (uvs.Count != vertices.Length) continue;
                var packed = new float[vertices.Length * 2];
                for (int v = 0; v < uvs.Count; v++)
                {
                    packed[v * 2] = uvs[v].x;
                    packed[v * 2 + 1] = uvs[v].y;
                }
                if (channel == 0) uv0 = packed; else uv1 = packed;
            }
            Color[] meshColors = mesh.colors;
            if (meshColors.Length == vertices.Length)
            {
                colors = new float[vertices.Length * 4];
                for (int v = 0; v < meshColors.Length; v++)
                {
                    colors[v * 4] = meshColors[v].r;
                    colors[v * 4 + 1] = meshColors[v].g;
                    colors[v * 4 + 2] = meshColors[v].b;
                    colors[v * 4 + 3] = meshColors[v].a;
                }
            }

            NativePlugin.RegisterSkinnedMesh(id, positions, boneIndices, boneWeights, vertices.Length, indices.ToArray(),
                                             submeshIndexCounts, normals, uv0, uv1, colors);
        }

        // The registered mesh, registering it (again, with a new id, when it was rebuilt in place) if needed.
        // Null if it can't be used, or isn't on the GPU yet (retried at the next scan).
        static MeshEntry GetMeshEntry(Mesh mesh, int vertexData, ref int registered, int contentState = -1)
        {
            int key = mesh.GetInstanceID();

            if (meshes.TryGetValue(key, out MeshEntry entry))
            {
                // Registered again with more vertex data when a renderer needs it (alpha cut materials, UV1), and when its
                // content changed (a terrain quad's triangles with its edge state, a layer's UVs)
                if (entry.signature.Matches(mesh) && (entry.vertexData & vertexData) == vertexData && entry.contentState == contentState)
                    return entry;

                vertexData |= entry.vertexData;
                meshes.Remove(key);
            }
            MeshEntry replaced = entry;

            if (unsupportedMeshes.Contains(key))
            {
                if (replaced != null) NativePlugin.ReleaseMesh(replaced.id);
                return null;
            }

            entry = Register(mesh, key, vertexData);
            if (entry != null) entry.contentState = contentState;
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

        // A static batch's combined mesh: one instance per mesh, the submeshes of the members that passed the filters this
        // scan, materials from the member owning each submesh (subMeshStartIndex, one submesh per material)
        static void ProcessStaticBatches()
        {
            foreach (var batch in scanStaticBatches)
            {
                Mesh mesh = batch.Key;
                List<MeshRenderer> members = batch.Value;
                if (mesh == null || members.Count == 0) continue;

                int count = mesh.subMeshCount;
                var owners = new Material[count];
                var included = new bool[count];
                MeshRenderer keyRenderer = null;
                foreach (MeshRenderer member in members)
                {
                    if (member == null) continue;
                    if (keyRenderer == null || member.GetInstanceID() < keyRenderer.GetInstanceID()) keyRenderer = member;

                    Material[] materials = member.sharedMaterials;
                    int start = member.subMeshStartIndex;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        int submesh = start + i;
                        if (submesh < 0 || submesh >= count) continue;
                        included[submesh] = true;
                        owners[submesh] = materials[i];
                    }
                }
                if (keyRenderer == null) continue;

                var subset = new List<int>();
                int hash = mesh.GetInstanceID();
                for (int i = 0; i < count; i++)
                {
                    if (!included[i]) continue;
                    subset.Add(i);
                    hash = hash * 31 + i;
                }
                if (subset.Count == 0) continue;

                var subsetMaterials = new Material[subset.Count];
                for (int i = 0; i < subset.Count; i++) subsetMaterials[i] = owners[subset[i]];
                EmissiveSetup emissive = NightLightSetupOf(subsetMaterials);
                currentEmissive = emissive;
                int materialSet;
                try { materialSet = GetMaterialSet(subsetMaterials, subset.Count); }
                finally { currentEmissive = default; }

                MeshEntry entry = GetSubsetEntry(mesh, subset, hash, NeedsVertexData(materialSet));
                if (entry == null) continue;
                entry.lastUsedTime = Time.unscaledTime;

                if (!sources.TryGetValue(keyRenderer, out Source source))
                {
                    source = new Source
                    {
                        renderer = keyRenderer,
                        staticBatch = true,
                        mask = SceneSources.CategoryMask(false, false, false, keyRenderer.gameObject.layer) | OneSidedFlag,
                    };
                    sources[keyRenderer] = source;
                }
                source.staticBatch = true;
                source.entry = entry;
                source.materialSet = entry.alphaData ? materialSet : -1;
                source.emissive = source.materialSet >= 0 ? emissive : default;
                scanKeep.Add(keyRenderer);
            }
        }

        // A mesh registered with only some of its submeshes (static batches, shadowless submeshes), keyed by the subset
        static MeshEntry GetSubsetEntry(Mesh mesh, List<int> subset, int hash, int vertexData)
        {
            int key = hash ^ unchecked((int)0x5bd1e995); // apart from plain mesh keys
            if (meshes.TryGetValue(key, out MeshEntry entry) && !(entry.signature.Matches(mesh) && (entry.vertexData & vertexData) == vertexData))
            {
                vertexData |= entry.vertexData;
                NativePlugin.ReleaseMesh(entry.id);
                meshes.Remove(key);
                entry = null;
            }
            if (entry == null)
            {
                entry = Register(mesh, key, vertexData, subset.ToArray());
                if (entry == null) return null;
                entry.subset = subset.ToArray();
                meshes[key] = entry;
                scanRegistered++;
            }
            return entry;
        }

        static MeshEntry Register(Mesh mesh, int key, int vertexData, int[] subset = null)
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

            // Every submesh, or a static batch's subset (in that order, as the material set)
            int subMeshCount = subset != null ? subset.Length : mesh.subMeshCount;
            var submeshes = new int[subMeshCount * 3];
            for (int i = 0; i < subMeshCount; i++)
            {
                int submesh = subset != null ? subset[i] : i;
                submeshes[i * 3] = (int)mesh.GetIndexStart(submesh);
                submeshes[i * 3 + 1] = (int)mesh.GetIndexCount(submesh);
                submeshes[i * 3 + 2] = (int)mesh.GetBaseVertex(submesh);
            }

            // Vertex data (alpha testing, RTGI): UV0, normals, colors and UV1 when asked, each from its stream's buffer,
            // stride and offset (in the plugin's attribute order)
            var attributeBuffers = new IntPtr[4];
            var attributeLayouts = new int[12];
            if (vertexData != 0)
            {
                FindAttribute(mesh, attributes, VertexAttribute.TexCoord0, 2, stream, vertexBuffer, attributeBuffers, attributeLayouts, 0);
                FindAttribute(mesh, attributes, VertexAttribute.Normal, 3, stream, vertexBuffer, attributeBuffers, attributeLayouts, 1);
                FindAttribute(mesh, attributes, VertexAttribute.Color, 3, stream, vertexBuffer, attributeBuffers, attributeLayouts, 2);
                if ((vertexData & VertexDataUv1) != 0)
                    FindAttribute(mesh, attributes, VertexAttribute.TexCoord1, 2, stream, vertexBuffer, attributeBuffers, attributeLayouts, 3);
            }

            int id = nextMeshId++;
            NativePlugin.RegisterMesh(id, vertexBuffer, indexBuffer, mesh.vertexCount, stride, positionOffset, positionFormat,
                                      mesh.indexFormat == IndexFormat.UInt32, submeshes, vertexData != 0, attributeBuffers, attributeLayouts, mesh.bounds);

            return new MeshEntry { mesh = mesh, id = id, signature = SceneSources.MeshSignature.From(mesh), vertexData = vertexData };
        }

        // A vertex attribute (float32, float16, or unorm8 for colors) with at least that many components: its stream's
        // buffer (the position stream's is already known) into buffers[slot], and stride, offset and format into
        // layouts[slot * 3]. Left empty without one.
        static void FindAttribute(Mesh mesh, VertexAttributeDescriptor[] attributes, VertexAttribute which, int minDimension, int positionStream,
                                  IntPtr positionBuffer, IntPtr[] buffers, int[] layouts, int slot)
        {
            int index = Array.FindIndex(attributes, a => a.attribute == which);
            if (index < 0 || attributes[index].dimension < minDimension) return;

            VertexAttributeFormat format = attributes[index].format;
            int code = format == VertexAttributeFormat.Float32 ? FormatFloat32 :
                       format == VertexAttributeFormat.Float16 ? FormatFloat16 :
                       format == VertexAttributeFormat.UNorm8 && which == VertexAttribute.Color ? FormatUNorm8 : FormatNone;
            if (code == FormatNone) return;

            int attributeStream = attributes[index].stream, stride = 0, offset = -1;
            foreach (var attribute in attributes)
            {
                if (attribute.stream != attributeStream) continue;
                if (attribute.attribute == which) offset = stride;
                stride += FormatSize(attribute.format) * attribute.dimension;
            }

            IntPtr buffer = attributeStream == positionStream ? positionBuffer : mesh.GetNativeVertexBufferPtr(attributeStream);
            if (buffer == IntPtr.Zero || offset < 0) return;

            buffers[slot] = buffer;
            layouts[slot * 3] = stride;
            layouts[slot * 3 + 1] = offset;
            layouts[slot * 3 + 2] = code;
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
