using System.Linq;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace KSPRaytracing
{
    // The ray tracing on a camera, and the ray traced effects' settings: the sun's shadows, and in native mode the RTGI,
    // the RT reflections, the glass and water reflections and the debug views. Works with forward rendering (stock KSP)
    // and deferred rendering (Deferred mod). Two backends:
    // - D3D12 (-force-d3d12): Unity 2019.4's experimental DXR API, scene in RaytracingScene.
    // - D3D11 (native mode): the native plugin's own D3D12 device (docs/D3D12Interop.md), scene in NativeScene.
    //
    // Per camera: ray origins are reconstructed from the depth buffer (RayInputs.shader), one shadow ray per pixel is
    // traced, and the resulting mask is written into the sun's screen-space shadow mask by ShadowMaskInjector; in native
    // mode the camera's view (NativePlugin.AllocateView) runs the other passes in the same render event.
    // Also hosts the ray tracing world debug view (primary rays from the camera into the ray tracing world).
    public class RaytracingCamera : MonoBehaviour
    {
        // The ray traced sun shadows (the shadow rays, Unity's cascades replaced); the rest runs without them
        public static bool Enabled = true;

        // Anything ray traced wanted: the cameras' pipeline runs (the scene, the shadow event the GI, the reflections and
        // the debug views ride on), the shadow rays only with Enabled
        public static bool AnyWanted => Enabled || (NativeMode && (ApplyGI || ApplyReflections || GIDebugView || ReflectionsDebugView ||
                                                                  WorldDebugView || GlassReflections || OceanReflections ||
                                                                  NrdValidation != NrdValidationMode.Off));
        public static bool Active => AnyWanted && !Suspended && !Bypassed;

        // Master switch off (debug window): nothing traced, nothing updated, the native device released
        public static bool Suspended = false;

        // Quick A/B (debug window): as Suspended for the render (no shadow rays, GI, reflections, GGX, Deferred's and
        // Scatterer's own passes back), but the device and the registered scene are kept, back on at once. The denoisers
        // restart their histories when the views run again (Plugin.cpp, CameraView::lastFrame).
        public static bool Bypassed = false;

        // Replaces the screen with primary rays traced from the camera into the ray tracing world
        public static bool WorldDebugView = false;

        // Replaces the screen with one bounce of diffuse light traced from the G-buffer (native mode): the radiance of one
        // cosine distributed ray per pixel, the environment (reflection probe) where it misses
        public static bool GIDebugView = false;

        // RTGI in the final render (native mode, deferred cameras): the GI replaces Deferred's diffuse ambient in its
        // reflections pass (Internal-DeferredReflections reads _RTGITexture where useRTGIOnCurrentCamera is set)
        public static bool ApplyGI = true;

        // Debug: the deferred reflections pass (where the GI and the reflections are applied) adds where it runs, red: the GI
        // applied, green: the GI's range weight, blue: the G-buffer's albedo (DeferredReflections.shader)
        public static bool ReflectionsPassDebug = false;

        // RT reflections in the final render (native mode, deferred cameras): the RTGI's rays sampled from the GGX lobe of
        // each pixel's view and smoothness, denoised by ReLAX specular, replace the reflection probe's specular in the
        // reflections pass (_RTReflectionTexture where useRTReflectionsOnCurrentCamera is set). Deferred's SSR is turned
        // off meanwhile (DeferredSSR).
        public static bool ApplyReflections = true;

        // RT glass reflections (native mode): the glass (helmets' visors, windows: transparent, so neither in the G-buffer
        // nor traced, NativeScene.GlassRenderers) drawn into its own small G-buffer, one exact mirror ray per pixel
        // (IndirectRays.hlsl MIRROR, not denoised), added over the transparent pass with Schlick's Fresnel from
        // GlassReflectance (the reflectance at normal incidence)
        public static bool GlassReflections = true;
        public static float GlassReflectance = 0.1f;
        // RT water reflections (flight camera): Scatterer's ocean (drawn after the opaque pass, not in the G-buffer nor
        // traced) into the glass G-buffer from Scatterer's own ocean G-buffer (its depth and its waves' normals, made for
        // Deferred's SSR), mirrored as the glass, with WaterReflectance at normal incidence
        public static bool OceanReflections = true;
        public static float WaterReflectance = 0.02f;
        public static bool OceanInView { get; private set; } // the flight camera's last frame
        // The ray traced sun shadows on Scatterer's ocean, with the ray traced shadows (Enabled): its public versions
        // (ScattererOceanSurface); it keeps its own from the shadow map otherwise
        public static bool OceanShadows = true;
        const int OceanShadowSamples = 4; // rays per pixel, averaged over the pixels around; 1 with Ray Reconstruction
        // Scatterer's ocean in the ray traced world (it isn't in the TLAS: a planet sized projected grid): a sea level
        // sphere hit by the GI, reflection, glass and world debug rays (Ocean.hlsli), while Scatterer draws its ocean
        public static bool OceanInWorld = true;
        static bool oceanInWorldFrame; // the flight camera's: Scatterer's ocean drawn (the IVA camera's rays use it too)
        // Hull windows as mirrors (deferred flight camera, SmoothnessRemap.cginc): the smoothness of the G-buffer's very
        // smooth and dark pixels (above WindowSmoothnessThreshold, albedo luminance below WindowAlbedoThreshold) set to 1
        public static bool WindowMirrors = true;
        public static float WindowSmoothnessThreshold = 0.8f;
        public static float WindowAlbedoThreshold = 0.15f;
        // The G-buffer's perceptual roughness raised to this power as our passes read it (SmoothnessRemap.cginc): above 1 smoother
        public static float RoughnessCurve = 1.8f;
        // The ground's (Deferred's terrain shaders, stencil 2: SmoothnessRemap.cginc's ground mask), the same curve of its
        // own: the Mun's regolith was too shiny with the parts' 2
        public static float GroundRoughnessCurve = 1f;
        // Debug: the ground mask over the image (green)
        public static bool ShowGroundMask = false;
        static readonly int RTGroundMaskProperty = Shader.PropertyToID("_RTGroundMask");
        static readonly int RTGroundMaskOnProperty = Shader.PropertyToID("_RTGroundMaskOn");
        static readonly int RTGroundRoughnessCurveProperty = Shader.PropertyToID("_RTGroundRoughnessCurve");

        // Replaces the screen with the glass reflections alone (the mirrored radiance, before the Fresnel)
        public static bool GlassDebugView = false;

        // Replaces the screen with the RT reflections alone (traced for it even when not applied), as the GI debug view
        public static bool ReflectionsDebugView = false;
        public static GIDebugMode ReflectionsMode = GIDebugMode.Result;

        // Their own denoiser (ReLAX specular; SH: spherical gaussian resolved per pixel with NRD_SG_ResolveSpecular, keeps
        // the normal maps' detail) and tuning, keep in sync with KSPRT_SetReflectionDenoiser
        public enum ReflectionsDenoiserMode { Off, ReLAX, ReLAXSH, ReBLUR, ReBLURSH } // KSPRT_SetReflectionDenoiser's modes
        public static ReflectionsDenoiserMode ReflectionsDenoiser = ReflectionsDenoiserMode.ReLAXSH;
        // How the SH denoisers' reflections meet each pixel's lobe (GIResolve.hlsl): NRD's NRD_SG_ResolveSpecular, or the
        // denoised light as a spherical gaussian against the GGX lobe warped as an SG or an anisotropic SG (stretched at
        // grazing angles as GGX's highlights are; MJP's SG series, part 4)
        public enum SpecularResolveMode { NRD, SphericalGaussian, AnisotropicSG }
        public static SpecularResolveMode SpecularResolve = SpecularResolveMode.NRD;
        // The SG resolves' effect: 0 the denoised radiance as is, 1 whole (floored at NRD's c0 / pi either way)
        public static float SpecularResolveStrength = 1f;
        public static int ReflectionsAccumulatedFrames = 30;
        public static bool ReflectionsAntilag = false;
        public static float ReflectionsPrepassBlur = 30f;
        public static float GIExposure = 1f;

        // Keep in sync with IndirectRays.hlsl Mode*
        // ScreenTrace: what each ray hit with the split passes (screen hit, ray traced after the screen trace, ray traced alone, missed)
        public enum GIDebugMode { Result, Hits, HitAlbedo, HitSun, HitEmission, Environment, Normal, Smoothness, HitAmbient, Roughness, ScreenTrace }
        public static GIDebugMode GIMode = GIDebugMode.Result;

        // What the rays that miss see: the sky captured from scaled space (SkyCapture, Unity's ambient where there is no
        // scaled space: editors), Unity's ambient (KSP's flat color), or the reflection probe around the camera (KSP's
        // probes don't see the sky without Scatterer)
        public enum GISkySource { Sky, Ambient, ReflectionProbe }
        public static GISkySource GISky = GISkySource.Sky;
        // The editors have no scaled space to capture (the sky would be Unity's flat grey ambient): Sky uses the reflection
        // probe there (Deferred's VAB/SPH probe, HDR, cleared to the skybox)
        public static GISkySource EffectiveGISky =>
            GISky == GISkySource.Sky && HighLogic.LoadedSceneIsEditor ? GISkySource.ReflectionProbe : GISky;
        // A grey (gamma space) added to what the RTGI's and reflections' misses bring back, so space or a dark night
        // isn't pitch black (0: off)
        public static float GIMissAmbient = 0.02f;
        // The ray traced effects (shadows, GI, reflections, glass and water) fade out towards the RT world's range (the
        // shadow rays' maxDistance, as far as it has terrain), from this fraction of it on; beyond, nothing is traced and
        // Unity's lighting stays (the planet seen from space). 0: off.
        public static float RangeFadeStart = 0.75f;
        static readonly int RTRangeProperty = Shader.PropertyToID("_RTRange");
        static readonly int RTSceneryLightmapKeptProperty = Shader.PropertyToID("_RTSceneryLightmapKept"); // SceneryLightmapper.shader
        // Plus KSP's "Ambient Light Boost" (GameSettings.AMBIENTLIGHT_BOOSTFACTOR, 0 to 1) times this: the game's slider
        // brightens the misses too
        public static float GIMissAmbientBoostScale = 0.2f;
        public static float MissAmbient => GIMissAmbient + Mathf.Clamp01(GameSettings.AMBIENTLIGHT_BOOSTFACTOR) * GIMissAmbientBoostScale;

        // The IVA's baked lightmap (Deferred's KSP/InternalSpace emission) while RTGI lights the IVA: it outshines the
        // traced bounce light. 1 = as baked.
        public static float GIIVALightmap = 0.25f;
        // The VAB's and SPH's baked lightmap kept where the GI lights them (SceneryLightmapper.shader)
        public static float GISceneryLightmap = 0.25f;
        // Where the baked lightmap is brighter than this (decoded) all of it is kept, fading in over the next half: the
        // windows and the lamps baked into it (light sources the RT world doesn't have, the rest scaled by the above)
        public static float GISceneryLightmapSources = 1.5f;
        static readonly int RTSceneryLightmapSourcesProperty = Shader.PropertyToID("_RTSceneryLightmapSources"); // SceneryLightmapper.shader

        // GI denoiser (NRD ReLAX or ReBLUR; SH: spherical gaussian resolved per pixel, keeps normal map detail), keep in sync with
        // Denoiser::GIMode
        public enum GIDenoiserMode { Off, ReLAX, ReLAXSH, ReBLUR, ReBLURSH } // KSPRT_SetGIDenoiser's modes
        // RTGI resolution: the value is render pixels per traced pixel, per axis (KSPRT_SetGIScale, any integer up to 8)
        public enum GIResolutionMode { Full = 1, Quarter = 2, Sixteenth = 4 }
        public static GIResolutionMode GIResolution = GIResolutionMode.Quarter;
        public static GIResolutionMode ReflectionsResolution = GIResolutionMode.Quarter; // the RT reflections' own
        // Checkerboard rays (denoised only): half the traced pixels each frame, alternating, the denoiser (NRD's
        // checkerboard mode) reconstructs the others. On top of the resolution above.
        public static bool GICheckerboard = true;
        public static bool ReflectionsCheckerboard = true;
        // The glass and water mirror rays' own (RecordGlass: traced at this scale from the full resolution glass G-buffer,
        // GlassComposite.shader upsamples)
        // IVA: the flight cameras' pixels the cockpit covers (the IVA camera's coverage, the previous frame's, with a margin:
        // RayInputs.shader pass 2) read as sky: no shadow, GI or reflection rays there, skipped by the denoisers
        public static bool MaskBehindIVA = true;
        public static bool ShowIVAMask = false; // its debug view, over the IVA camera's image
        const float IVAMaskErode = 6f; // pixels
        static RenderTexture ivaCoverage;
        static int ivaCoverageFrame = -100;
        static Matrix4x4 ivaCoverageViewProj; // the IVA camera's projection * internal space to its space, when it made the mask
        static readonly int RTIVAMaskReprojectProperty = Shader.PropertyToID("_RTIVAMaskReproject");
        static readonly int RTIVAMaskProperty = Shader.PropertyToID("_RTIVAMask");
        static readonly int RTIVAMaskOnProperty = Shader.PropertyToID("_RTIVAMaskOn");
        static readonly int RTIVAMaskErodeProperty = Shader.PropertyToID("_RTIVAMaskErode");
        public static bool IVAMaskActive { get; private set; }

        public static GIResolutionMode GlassResolution = GIResolutionMode.Quarter;
        public static GIDenoiserMode GIDenoiser = GIDenoiserMode.ReBLURSH;
        public static int GIAccumulatedFrames = 30;
        public static float GIPrepassBlur = 30f;
        // ReLAX's antilag (history reset where the input jumps away from it): NRD recommends starting with it off
        public static bool GIAntilag = false;

        // NRD's validation overlay (a 4x4 grid of debug views) on the RTGI's or the reflections' ReLAX, shown by their
        // debug view (forced on meanwhile)
        public enum NrdValidationMode { Off, RTGI, Reflections }
        public static NrdValidationMode NrdValidation = NrdValidationMode.Off;
        public static bool GISpecular = true; // specular highlights at the GI hits
        // How the RTGI's or the reflections' rays are traced, each their own (GIRays, ReflectionsRays)
        public class IndirectRays
        {
            // Two dispatches, the trace then the lighting of its hits (for the screen space trace), or the single pass
            // (to compare). The GI debug views always use the single pass.
            public bool Split = true;
            // Screen space trace before the ray tracing (with Split, deferred cameras): a ray's hit found in the depth
            // buffer takes the G-buffer's surface (the emission from a short ray at it, ScreenTraceEmission) and skips
            // the ray tracing; anything uncertain (behind something, off screen, sky) is ray traced from the last point
            // known to be in front of the depth buffer
            public bool ScreenTrace = false; // measured slower: the rays it settles are the cheap ones
            public int ScreenTraceSteps = 24;
            public float ScreenTraceMaxDistance = 100f; // meters along the ray
            public float ScreenTraceThickness = 0.02f;  // a hit: at most this fraction of the depth behind it
            public bool ScreenTraceEmission = true;
            public bool ScreenTraced => Split && ScreenTrace;
            // The rays' length (meters): beyond it they miss and take the environment (the reflection probe or sky capture,
            // which has the volumetric clouds the ray tracing world hasn't). Short enough that above the clouds (EVE's
            // start about 2 km up) the rays can't reach the ground and ocean under them.
            public float MaxDistance = 500f;
        }
        public static readonly IndirectRays GIRays = new IndirectRays();
        public static readonly IndirectRays ReflectionsRays = new IndirectRays();

        // Blur of the GI environment: the cubemap level with about this many pixels per face (smaller: blurrier, less
        // noise from a high contrast sky with one ray per pixel)
        public static int GIEnvironmentFaceSize = 32;
        const int GIEnvironmentWidth = 256;  // lat-long environment for the GI misses
        // Lat-long environment for the reflections' misses: sharp (the sky's full resolution, SkyCapture.Size per face),
        // the rays' GGX lobe and ReLAX blur it on rough surfaces
        const int ReflectionEnvironmentWidth = 2048;

        // Shows this camera's ray traced shadow mask as is (before it goes into the sun's screen-space shadow mask)
        public static bool ShowRawMask = false;

        // Keep in sync with WorldDebug.shader and WorldDebugRays.hlsl
        // The surface modes (Lit to Smoothness) need native mode with rtgi (the surfaces' vertex data and materials),
        // SunShadow is shown instead without
        public enum WorldDebugMode { Lit, Albedo, SmoothNormals, Emissive, Specular, Smoothness, Distance, SunShadow, Categories, InstanceIds }

        static WorldDebugMode worldDebugMode = WorldDebugMode.Lit;

        public static bool SurfaceModesAvailable => NativeMode && NativeScene.VertexDataForAll;

        // A camera's view in the native plugin when it can be DLSS Ray Reconstruction's (Upscaling): ray traced with its
        // guides, in deferred rendering (the G-buffer's albedo and specular), else -1
        public static int RayReconstructionView(Camera camera)
        {
            if (camera == null || !NativeMode) return -1;
            var raytracing = camera.GetComponent<RaytracingCamera>();
            return raytracing != null && raytracing.isActiveAndEnabled && camera.actualRenderingPath == RenderingPath.DeferredShading &&
                   raytracing.inputsMaterial != null && raytracing.inputsMaterial.passCount > 1 ? raytracing.nativeView : -1;
        }

        // The mode traced and displayed
        static WorldDebugMode EffectiveDebugMode =>
            worldDebugMode <= WorldDebugMode.Smoothness && !SurfaceModesAvailable ? WorldDebugMode.SunShadow : worldDebugMode;

        public static WorldDebugMode DebugMode
        {
            get => worldDebugMode;
            set
            {
                worldDebugMode = value;

                // Instance ids need the scene rebuilt with hashed masks instead of categories
                RaytracingScene.MaskMode = value == WorldDebugMode.InstanceIds
                    ? RaytracingScene.InstanceMaskMode.InstanceIds
                    : RaytracingScene.InstanceMaskMode.Categories;
            }
        }

        // Pick tool (native mode, world debug view): identifies the object at the screen center
        // Soft shadows (native mode): rays spread over the sun's disc, its apparent size times SunSizeScale (0 = hard)
        public static float SunSizeScale = 1f;
        public static int ShadowSamples = 4;

        // The sun's apparent angular radius seen from the camera (radians), 0 when unknown
        public static float SunAngularRadius { get; private set; }

        public static bool PickRequested;
        public static bool PickShadowRequested; // the object casting the sun shadow at the center instead
        public static string LastPick = "";
        static bool pickingShadow;
        static int ivaViewFrame = -100; // the IVA camera traced its shadows (its shadow caster pick then its own)
        const int PickShadowCasterFlag = 256; // WorldDebugRays.hlsl
        const int PickPrimitiveFlag = 512; // WorldDebugRays.hlsl: the center pixel's z is the triangle hit
        const int GlassSeeThroughFlag = 1024; // WorldDebugRays.hlsl: the camera rays through the glass panes
        const int EonFlag = 2048; // WorldDebugRays.hlsl: EON diffuse (DeferredLighting.EonDiffuse)
        const int SpecularFlag = 4096; // WorldDebugRays.hlsl: specular at the hits (GISpecular)
        // The RT world view's camera rays see the glass panes as the shadow rays do (through), or as the GI and reflection
        // rays do (solid, glowing)
        public static bool DebugGlassSeeThrough = false;

        // Latest debug view recorded this frame, so cameras rendering afterwards (IVA InternalCamera) can display it again
        public static Material LatestDebugMaterial { get; private set; }
        public static int LatestDebugFrame { get; private set; } = -1;

        // D3D11 with the native plugin's D3D12 device
        public static bool NativeMode => SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11 && NativePlugin.Initialized;

        public static bool IsSupported()
        {
            return NativeMode || (SystemInfo.supportsRayTracing && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12);
        }

        const string ShadowRayGenName = "ShadowRayGen";
        const string DebugRayGenName = "DebugRayGen";
        const CameraEvent DebugCameraEvent = CameraEvent.AfterImageEffects;
        const CameraEvent ForwardFadeCameraEvent = CameraEvent.BeforeForwardOpaque;
        // The RT world view's rays (meters): set to the RTGI's or reflections' (IndirectRays.MaxDistance) to see what they reach
        public static float DebugMaxDistance = 100000f;

        static readonly int RTShadowMaskProperty = Shader.PropertyToID("_RTShadowMask");
        static readonly int RTShadowInputProperty = Shader.PropertyToID("_RTShadowInput");
        static readonly int RTShadowLightDirProperty = Shader.PropertyToID("_RTShadowLightDir");
        static readonly int RTShadowMaxDistanceProperty = Shader.PropertyToID("_RTShadowMaxDistance");
        static readonly int RTShadowAccelerationStructureProperty = Shader.PropertyToID("_RTShadowAccelerationStructure");
        static readonly int RTShadowDynamicAccelerationStructureProperty = Shader.PropertyToID("_RTShadowDynamicAccelerationStructure");
        static readonly int RTShadowHasDynamicProperty = Shader.PropertyToID("_RTShadowHasDynamic");
        static readonly int RTShadowProjectionProperty = Shader.PropertyToID("_RTShadowProjection");
        static readonly int RTShadowCameraToWorldProperty = Shader.PropertyToID("_RTShadowCameraToWorld");
        static readonly int RTShadowBiasProperty = Shader.PropertyToID("_RTShadowBias");
        static readonly int RTShadowUseGBufferNormalsProperty = Shader.PropertyToID("_RTShadowUseGBufferNormals");
        static readonly int RTShadowNormalToWorldProperty = Shader.PropertyToID("_RTShadowNormalToWorld");
        static readonly int RTGIOverlayProperty = Shader.PropertyToID("_RTGIOverlay");

        static readonly int RTDebugOutputProperty = Shader.PropertyToID("_RTDebugOutput");
        static readonly int RTDebugTextureProperty = Shader.PropertyToID("_RTDebugTexture");
        static readonly int RTDebugTextureSizeProperty = Shader.PropertyToID("_RTDebugTexture_Size");
        static readonly int RTDebugProjectionProperty = Shader.PropertyToID("_RTDebugProjection");
        static readonly int RTDebugCameraToWorldProperty = Shader.PropertyToID("_RTDebugCameraToWorld");
        static readonly int RTDebugCameraPosProperty = Shader.PropertyToID("_RTDebugCameraPos");
        static readonly int RTDebugMaxDistanceProperty = Shader.PropertyToID("_RTDebugMaxDistance");
        static readonly int RTDebugModeProperty = Shader.PropertyToID("_RTDebugMode");

        static readonly int RTGITextureProperty = Shader.PropertyToID("_RTGITexture");
        static readonly int RTGIExposureProperty = Shader.PropertyToID("_RTGIExposure");
        static readonly int RTGIEnvironmentProperty = Shader.PropertyToID("_RTGIEnvironment");
        static readonly int RTDebugHasEnvironmentProperty = Shader.PropertyToID("_RTDebugHasEnvironment");
        // The RT world view's sky: the environment's cube itself at full resolution (the GI's map is blurred on purpose)
        static readonly int RTDebugEnvironmentCubeProperty = Shader.PropertyToID("_RTDebugEnvironmentCube");
        static readonly int RTDebugEnvironmentCubeScaleProperty = Shader.PropertyToID("_RTDebugEnvironmentCubeScale");
        static Texture environmentCube; // UpdateEnvironment's: the probe or the captured sky, null for Unity's ambient
        static float environmentCubeScale = 1f;
        static readonly int UseRTGIProperty = Shader.PropertyToID("useRTGIOnCurrentCamera");
        static readonly int RTReflectionTextureProperty = Shader.PropertyToID("_RTReflectionTexture");
        static readonly int UseRTReflectionsProperty = Shader.PropertyToID("useRTReflectionsOnCurrentCamera");
        static readonly int CameraGBufferTexture2Property = Shader.PropertyToID("_CameraGBufferTexture2");
        static readonly int CameraGBufferTexture1Property = Shader.PropertyToID("_CameraGBufferTexture1");
        const CameraEvent GIResetCameraEvent = CameraEvent.AfterReflections;
        static readonly int RTGIEnvironmentCubeProperty = Shader.PropertyToID("_RTGIEnvironmentCube");
        static readonly int RTGIEnvironmentMipProperty = Shader.PropertyToID("_RTGIEnvironmentMip");
        static readonly int RTGIEnvironmentScaleProperty = Shader.PropertyToID("_RTGIEnvironmentScale");
        static readonly int RTGIEnvironmentTileMipOffsetProperty = Shader.PropertyToID("_RTGIEnvironmentTileMipOffset");
        static readonly int RTGIEnvironmentMaxMipProperty = Shader.PropertyToID("_RTGIEnvironmentMaxMip");
        // The environments' layout (GIDebug.shader pass 1): the rays' lat-long map (width x width / 2) over 8 tiles of the
        // prefiltered levels for the hits (each width / 8 x width / 16)
        static int EnvironmentHeight(int width) => width * 9 / 16;
        const int EnvironmentTileFace = 128; // the probe face size whose mips the tiles' levels follow (Unity's 6 steps)
        static readonly int[] RTGISHProperties =
        {
            Shader.PropertyToID("_RTGISHAr"), Shader.PropertyToID("_RTGISHAg"), Shader.PropertyToID("_RTGISHAb"),
            Shader.PropertyToID("_RTGISHBr"), Shader.PropertyToID("_RTGISHBg"), Shader.PropertyToID("_RTGISHBb"),
            Shader.PropertyToID("_RTGISHC"),
        };

        static readonly int ShadowFadeCenterAndTypeProperty = Shader.PropertyToID("unity_ShadowFadeCenterAndType");

        // GlassInputs.shader and GlassComposite.shader
        static readonly int RTGlassGpuViewProjProperty = Shader.PropertyToID("_RTGlassGpuViewProj");
        static readonly int RTGlassGpuInvViewProjProperty = Shader.PropertyToID("_RTGlassGpuInvViewProj");
        static readonly int RTGlassSizeProperty = Shader.PropertyToID("_RTGlassSize");
        static readonly int RTOceanCameraWorldProperty = Shader.PropertyToID("_RTOceanCameraWorld");
        static readonly int RTOceanCameraForwardProperty = Shader.PropertyToID("_RTOceanCameraForward");
        static readonly int RTOceanPlanetCenterProperty = Shader.PropertyToID("_RTOceanPlanetCenter");
        static readonly int RTWaterReflectanceProperty = Shader.PropertyToID("_RTWaterReflectance");
        static readonly int RTGlassViewProjProperty = Shader.PropertyToID("_RTGlassViewProj");
        static readonly int RTGlassSpaceToWorldProperty = Shader.PropertyToID("_RTGlassSpaceToWorld");
        static readonly int RTGlassCameraPosProperty = Shader.PropertyToID("_RTGlassCameraPos");
        static readonly int RTGlassOutputProperty = Shader.PropertyToID("_RTGlassOutput");
        static readonly int RTGlassPositionsProperty = Shader.PropertyToID("_RTGlassPositions");
        static readonly int RTGlassNormalsProperty = Shader.PropertyToID("_RTGlassNormals");
        static readonly int RTGlassReflectanceProperty = Shader.PropertyToID("_RTGlassReflectance");
        static readonly int RTWindowSmoothnessProperty = Shader.PropertyToID("_RTWindowSmoothness");
        static readonly int RTWindowAlbedoProperty = Shader.PropertyToID("_RTWindowAlbedo");
        static readonly int RTWindowEnabledProperty = Shader.PropertyToID("_RTWindowEnabled");
        static readonly int RTRoughnessCurveProperty = Shader.PropertyToID("_RTRoughnessCurve");
        static readonly int CameraGBufferTexture0Property = Shader.PropertyToID("_CameraGBufferTexture0");
        static readonly int RTGlassAppliedProperty = Shader.PropertyToID("_RTGlassApplied"); // GlassGGX.shader: no probe specular
        // After the transparent objects (the glass drawn), before the image effects
        const CameraEvent GlassCameraEvent = CameraEvent.AfterForwardAlpha;
        const CameraEvent WaterCameraEvent = CameraEvent.AfterImageEffectsOpaque; // Scatterer's ocean's, after it

        static int activeComponents = 0;

        // Time.frameCount at which the flight (0) and IVA (1) cameras last applied RT reflections, -1: not
        public static readonly int[] ReflectionsAppliedFrame = { -1, -1 };

        Camera targetCamera;
        RayTracingShader rayTracingShader;
        Material inputsMaterial, debugMaterial, giMaterial;
        RenderTexture giTexture, giEnvironment, nativeGI;
        RenderTexture reflectionTexture, nativeReflection; // RT reflections, the GI's size and format
        RenderTexture reflectionEnvironment;
        RenderTexture inputTexture, shadowMask, debugTexture;
        RenderTexture guideTexture; // denoiser guides (native mode): world normals
        RenderTexture albedoTexture, specularTexture; // the G-buffer's GBuffer0 and GBuffer1 for the screen trace (native mode)
        RenderTexture nativeAlbedo; // given to the native plugin (null: none)
        bool nativeAlbedoSet;

        // RT glass reflections: the glass G-buffer (RT world positions, w = 1; normals facing the camera, w = 1; its own
        // depth), the mirrored radiance, the textures the native view was given, the visible glass of the frame
        RenderTexture glassPositions, glassNormals, glassDepth, glassOutput;
        RenderTexture nativeGlassOutput, nativeGlassEnvironment;
        Material glassInputsMaterial, glassCompositeMaterial;
        CommandBuffer glassCommandBuffer, waterCommandBuffer;
        readonly System.Collections.Generic.List<Renderer> visibleGlass = new System.Collections.Generic.List<Renderer>();
        readonly RenderTargetIdentifier[] glassTargets = new RenderTargetIdentifier[2];

        // Shadow rays: before lighting in deferred, after the depth texture in forward (both before the sun's
        // screen-space shadow mask is computed). The event follows the camera's rendering path.
        CommandBuffer rayCommandBuffer, debugCommandBuffer, forwardFadeCommandBuffer;
        CommandBuffer giResetCommandBuffer; // the RTGI and RT reflection flags off again after this camera's reflections pass
        CameraEvent rayCameraEvent;
        bool rayBufferAttached, forwardFadeAttached;

        // Native mode: this camera's shadow view in the native plugin, and the textures it was given
        int nativeView = -1;
        int nativeGeneration = -1; // NativePlugin.DeviceGeneration the textures were registered with
        RenderTexture nativeInput, nativeMask, nativeDebug, nativeDebugEnvironment;

        Light mainLight, sunLight;
        int lastLightSearchFrame = -1000;

        // IVA: the InternalCamera renders KSP's internal space (the cockpit, far from the vessel), traced in the world
        // where NativeScene places the interior (InternalSpace.InternalToWorld)
        bool internalSpace;

        // The mapping of the interior the camera is in (its part's), as NativeScene places that interior
        static Matrix4x4 InternalToWorld()
        {
            CameraManager cameras = CameraManager.Instance;
            Kerbal kerbal = cameras != null ? cameras.IVACameraActiveKerbal : null;
            InternalModel model = kerbal != null && kerbal.InPart != null ? kerbal.InPart.internalModel : null;
            return NativeScene.InternalToWorld(model);
        }

        Matrix4x4 SpaceToWorld => internalSpace ? InternalToWorld() : Matrix4x4.identity;

        // SIGMA stabilization while the vessel turns relative to the sun: its shadows (and the cockpit's, in IVA) slide over
        // its surfaces, which the motion vectors follow, so the stabilized history lags behind them. Fewer stabilized frames
        // the faster the sun turns in the vessel's frame (degrees per frame), easing back afterwards.
        const float SlideStart = 0.03f, SlideFull = 0.3f;
        Vector3 previousVesselLight;
        Vessel previousVessel;
        float slide; // 0: at rest, 1: no stabilization

        int StabilizedFrames(Vector3 lightDir)
        {
            Vessel vessel = HighLogic.LoadedSceneIsFlight ? FlightGlobals.ActiveVessel : null;
            if (vessel == null)
            {
                previousVessel = null;
                slide = 0f;
                return -1;
            }

            Vector3 local = vessel.transform.InverseTransformDirection(lightDir);
            float angle = vessel == previousVessel ? Vector3.Angle(previousVesselLight, local) : 0f;
            previousVessel = vessel;
            previousVesselLight = local;

            slide = Mathf.Max(Mathf.InverseLerp(SlideStart, SlideFull, angle), slide * 0.85f);
            if (slide < 0.01f) return -1;
            return Mathf.RoundToInt(Mathf.Lerp(NativePlugin.SigmaMaxStabilizedFrames, 0f, slide));
        }
        bool loggedCameraInfo = false;

        int layerMask = Settings.DefaultLayerMask;
        float maxDistance = 10000f;
        Vector4 bias = new Vector4(0.01f, 0.001f, 0.0005f, 0f);
        // Shadow terminator of coarse curved meshes: the ray origins lifted off their flat triangles near it, about a
        // facet's half width in meters (RayInputs.shader TerminatorLift, 0: off)
        public static float TerminatorLift = 0.05f;

        // The editors (VAB, SPH) keep their props, vehicles and walking kerbals on layer 16, KSP's IVA kerbal layer in flight
        // (handled as IVA there)
        const int EditorPropsLayer = 16;
        int SceneLayerMask => (HighLogic.LoadedSceneIsEditor ? layerMask | (1 << EditorPropsLayer) : layerMask) |
                              (NativeMode && NativeScene.IncludeWater ? 1 << SceneSources.WaterLayer : 0);

        public void Init(int layerMask, float maxDistance)
        {
            this.layerMask = layerMask;
            this.maxDistance = maxDistance;
        }

        RayTracingAccelerationStructure accelerationStructure => RaytracingScene.AccelerationStructure;

        void Start()
        {
            targetCamera = GetComponent<Camera>();
            internalSpace = targetCamera.name == "InternalCamera";

            if (!IsSupported())
            {
                Debug.Log("[KSPRaytracing] Ray traced shadows not supported (needs DXR and -force-d3d12, or the native plugin on D3D11)");
                Destroy(this);
                return;
            }

            bool hasRayTracingShader = ShaderLoader.RayTracingShaders.TryGetValue("RaytracedShadows", out rayTracingShader);
            if ((!NativeMode && !hasRayTracingShader) || ShaderLoader.Find("KSPRaytracing/RayInputs") == null)
            {
                Debug.LogError("[KSPRaytracing] Shaders not found in the bundle");
                Destroy(this);
                return;
            }

            if (NativeMode)
            {
                nativeView = NativePlugin.AllocateView();
                if (nativeView < 0)
                {
                    Debug.LogError($"[KSPRaytracing] No native shadow view left for camera {targetCamera.name}");
                    Destroy(this);
                    return;
                }
            }

            inputsMaterial = new Material(ShaderLoader.Find("KSPRaytracing/RayInputs"));
            if (NativeMode) SurfaceLayers.FindFade();

            rayCommandBuffer = new CommandBuffer { name = "KSPRaytracing rays" };
            debugCommandBuffer = new CommandBuffer { name = "KSPRaytracing world debug view" };
            targetCamera.AddCommandBuffer(DebugCameraEvent, debugCommandBuffer);
            giResetCommandBuffer = new CommandBuffer { name = "KSPRaytracing RTGI off" };
            giResetCommandBuffer.SetGlobalInt(UseRTGIProperty, 0);
            giResetCommandBuffer.SetGlobalInt(UseRTReflectionsProperty, 0);
            targetCamera.AddCommandBuffer(GIResetCameraEvent, giResetCommandBuffer);
            glassCommandBuffer = new CommandBuffer { name = "KSPRaytracing glass reflections" };
            targetCamera.AddCommandBuffer(GlassCameraEvent, glassCommandBuffer);
            waterCommandBuffer = new CommandBuffer { name = "KSPRaytracing water reflections" }; // added when there's water

            // Forward shaders fade the sun's shadows out at the shadow distance, ray traced shadows go beyond it
            forwardFadeCommandBuffer = new CommandBuffer { name = "KSPRaytracing remove shadow fade" };
            forwardFadeCommandBuffer.SetGlobalVector(ShadowFadeCenterAndTypeProperty,
                new Vector4(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, -1f));

            if (NativeMode)
                NativeScene.AddUser();
            else
                RaytracingScene.AddUser();
            activeComponents++;

            Debug.Log($"[KSPRaytracing] Ray tracing enabled on camera {targetCamera.name}" + (NativeMode ? $" (native, view {nativeView})" : ""));
        }

        int cameraBufferCount = -1; // the camera's command buffers when last checked (UpdateCameraEvents)

        void UpdateCameraEvents()
        {
            bool deferred = targetCamera.actualRenderingPath == RenderingPath.DeferredShading;
            // Deferred: before the reflections pass (after the G-buffer and the depth texture), where Deferred adds the
            // ambient that RTGI replaces; still before the lighting that reads the shadow mask
            CameraEvent wanted = deferred ? CameraEvent.BeforeReflections : CameraEvent.AfterDepthTexture;

            if (!rayBufferAttached || wanted != rayCameraEvent)
            {
                if (rayBufferAttached) targetCamera.RemoveCommandBuffer(rayCameraEvent, rayCommandBuffer);
                targetCamera.AddCommandBuffer(wanted, rayCommandBuffer);
                rayCameraEvent = wanted;
                rayBufferAttached = true;
            }

            // Last at its event: what other mods add there runs before (they write into the G-buffer: EVE's wet surfaces,
            // "EVE Wet Effects CommandBuffer" at BeforeReflections, its puddles' smoothness and normals). Checked when the
            // camera's buffers change; ours moved to the end by adding it again.
            if (targetCamera.commandBufferCount != cameraBufferCount)
            {
                CommandBuffer[] buffers = targetCamera.GetCommandBuffers(rayCameraEvent);
                // By name: GetCommandBuffers returns new wrappers, never our own CommandBuffer object
                int ours = System.Array.FindLastIndex(buffers, b => b.name == rayCommandBuffer.name);
                Debug.Log($"[KSPRaytracing] {targetCamera.name} {rayCameraEvent} buffers: {string.Join(", ", buffers.Select(b => b.name))}");
                if (ours >= 0 && ours < buffers.Length - 1)
                {
                    targetCamera.RemoveCommandBuffer(rayCameraEvent, rayCommandBuffer);
                    targetCamera.AddCommandBuffer(rayCameraEvent, rayCommandBuffer);
                    Debug.Log($"[KSPRaytracing] {targetCamera.name}: shadow pass moved after {string.Join(", ", buffers.Skip(ours + 1).Select(b => b.name))} ({rayCameraEvent})");
                }
                cameraBufferCount = targetCamera.commandBufferCount;
            }

            if (!deferred)
                targetCamera.depthTextureMode |= DepthTextureMode.Depth;

            if (!deferred && !forwardFadeAttached)
            {
                targetCamera.AddCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                forwardFadeAttached = true;
            }
            else if (deferred && forwardFadeAttached)
            {
                targetCamera.RemoveCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                forwardFadeAttached = false;
            }
        }

        void EnsureTextures()
        {
            Utils.GetCameraRenderDimensions(targetCamera, out int width, out int height);

            if (shadowMask == null || shadowMask.width != width || shadowMask.height != height)
            {
                Utils.ReleaseRenderTexture(ref inputTexture);
                Utils.ReleaseRenderTexture(ref shadowMask);
                Utils.ReleaseRenderTexture(ref guideTexture);
                Utils.ReleaseRenderTexture(ref albedoTexture);
                Utils.ReleaseRenderTexture(ref specularTexture);

                inputTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBFloat, false);
                shadowMask = Utils.CreateRenderTexture(width, height, RenderTextureFormat.R8, true);
                if (NativeMode)
                {
                    guideTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, false);
                    albedoTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGB32, false);
                    specularTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGB32, false);
                }
            }
        }

        // asin(radius / distance) of the star, in world space (CelestialBody.position is relative to the floating origin)
        static float ComputeSunAngularRadius(Vector3 cameraPosition)
        {
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (sun == null) return 0f;

            double distance = (sun.position - (Vector3d)cameraPosition).magnitude;
            if (distance <= sun.Radius) return 0f;
            return (float)System.Math.Asin(sun.Radius / distance);
        }

        // The light whose screen-space shadow mask gets the ray traced shadows: the sun, or for the IVA camera the
        // directional light lighting its layers. sunLight: the world sun, for the direction of the rays.
        Light FindMainLight()
        {
            if (mainLight != null && mainLight.isActiveAndEnabled && sunLight != null && sunLight.isActiveAndEnabled &&
                Time.frameCount - lastLightSearchFrame < 60)
                return mainLight;

            lastLightSearchFrame = Time.frameCount;

            int cameraMask = internalSpace ? targetCamera.cullingMask : targetCamera.cullingMask & 1;
            Light[] directional = FindObjectsOfType<Light>().Where(l => l.type == LightType.Directional && l.isActiveAndEnabled).ToArray();

            Light previous = mainLight;
            mainLight = internalSpace ? Brightest(directional, cameraMask) : FindSun(directional);
            sunLight = internalSpace ? FindSun(directional) : mainLight;

            if (internalSpace && mainLight != previous)
                Debug.Log($"[KSPRaytracing] {targetCamera.name}: shadow mask on light {(mainLight != null ? mainLight.name : "none")} " +
                          $"(culling mask 0x{(mainLight != null ? mainLight.cullingMask : 0):X}), sun {(sunLight != null ? sunLight.name : "none")}");
            return mainLight;
        }

        static Light Brightest(Light[] directional, int cullingMask) =>
            directional.Where(l => (l.cullingMask & cullingMask) != 0).OrderByDescending(l => l.intensity).FirstOrDefault();

        // The sun lighting the world: KSP's own light for it where there's one (flight, space center, tracking station), and
        // not only the brightest directional light, which could be an effect's (AerodynamicsFX.fxLight). The editors have
        // their own: the brightest.
        static Light FindSun(Light[] directional)
        {
            Light brightest = Brightest(directional, 1);
            Light sun = !HighLogic.LoadedSceneIsEditor && Sun.Instance != null ? Sun.Instance.sunLight : null;
            if (sun == null || !directional.Contains(sun) || (sun.cullingMask & 1) == 0)
                sun = brightest;
            if (sun != brightest && brightest != loggedBrighter)
            {
                loggedBrighter = brightest;
                Debug.Log($"[KSPRaytracing] Sun: {DescribeLight(sun)}, brighter but not the sun: {DescribeLight(brightest)}");
            }
            return sun;
        }

        static Light loggedBrighter;

        static string DescribeLight(Light light) =>
            light == null ? "none" : $"{light.name} (parent {(light.transform.parent != null ? light.transform.parent.name : "none")}, intensity {light.intensity:F2}, " +
                                     $"color {light.color}, shadows {light.shadows}, culling mask 0x{light.cullingMask:X}, towards it {(-light.transform.forward).ToString("F3")})";

        // Picks up new shader instances after ShaderLoader.Load() (debug window "Reload shaders")
        void RefreshShaders()
        {
            if (ShaderLoader.RayTracingShaders.TryGetValue("RaytracedShadows", out RayTracingShader rts) && rts != null)
                rayTracingShader = rts;

            Shader inputsShader = ShaderLoader.Find("KSPRaytracing/RayInputs");
            if (inputsShader != null && inputsMaterial.shader != inputsShader)
                inputsMaterial.shader = inputsShader;

            Shader giShader = ShaderLoader.Find("KSPRaytracing/GIDebug");
            if (giShader != null)
            {
                if (giMaterial == null) giMaterial = new Material(giShader);
                else if (giMaterial.shader != giShader) giMaterial.shader = giShader;
            }

            RefreshMaterial(ref glassInputsMaterial, "KSPRaytracing/GlassInputs");
            RefreshMaterial(ref glassCompositeMaterial, "KSPRaytracing/GlassComposite");

            Shader debugShader = ShaderLoader.Find("KSPRaytracing/WorldDebug");
            if (debugShader != null)
            {
                if (debugMaterial == null) debugMaterial = new Material(debugShader);
                else if (debugMaterial.shader != debugShader) debugMaterial.shader = debugShader;
            }
        }

        static void RefreshMaterial(ref Material material, string shaderName)
        {
            Shader shader = ShaderLoader.Find(shaderName);
            if (shader == null) return;
            if (material == null) material = new Material(shader);
            else if (material.shader != shader) material.shader = shader;
        }

        readonly SurfaceLayers surfaceLayers = new SurfaceLayers();

        void OnPreCull()
        {
            if (rayCommandBuffer == null) return;
            bool deferred = targetCamera.actualRenderingPath == RenderingPath.DeferredShading;
            surfaceLayers.Take(targetCamera, Active && NativeMode && !internalSpace && deferred);
            if (!internalSpace)
                ScattererOceanSurface.TakeShadows(targetCamera, OceanShadows && Enabled && Active && SurfaceModesAvailable && deferred && glassWanted && oceanWanted);
        }

        void OnDisable()
        {
            surfaceLayers.Restore();
        }

        void OnPreRender()
        {
            if (rayCommandBuffer == null) return;

            rayCommandBuffer.Clear();
            debugCommandBuffer.Clear();
            glassCommandBuffer.Clear();
            waterCommandBuffer.Clear();
            Shader.SetGlobalInt(RTGlassAppliedProperty, 0);
            if (!internalSpace) ScattererOcean.Prepare(targetCamera);
            Shader.SetGlobalFloat(RTSceneryLightmapKeptProperty, 1f); // the whole baked lightmap unless the GI lights it (RecordGI)
            // This camera's range of the ray traced effects (RTRange.cginc; the IVA's internal space: none)
            Shader.SetGlobalVector(RTRangeProperty, RangeFadeStart > 0f && !internalSpace
                ? new Vector4(maxDistance * Mathf.Clamp01(RangeFadeStart), maxDistance, 0f, 0f) : Vector4.zero);
            // The smoothness as our passes read it (SmoothnessRemap.cginc: the guides, the lighting and the reflections
            // passes), the G-buffer left as it is. Before this camera renders, its deferred passes read them.
            Shader.SetGlobalFloat(RTRoughnessCurveProperty, RoughnessCurve);
            Shader.SetGlobalFloat(RTGroundRoughnessCurveProperty, GroundRoughnessCurve);
            Shader.SetGlobalFloat(RTGroundMaskOnProperty, 0f); // until this camera's mask is drawn (the shadow command buffer)
            Shader.SetGlobalFloat(RTWindowEnabledProperty, WindowMirrors && !internalSpace ? 1f : 0f);
            Shader.SetGlobalFloat(RTWindowSmoothnessProperty, WindowSmoothnessThreshold);
            Shader.SetGlobalFloat(RTWindowAlbedoProperty, WindowAlbedoThreshold);

            RefreshShaders();
            UpdateCameraEvents();

            Light light = Active ? FindMainLight() : null;
            if (internalSpace && (!NativeMode || InternalSpace.Instance == null || FlightGlobals.ActiveVessel == null || sunLight == null))
                light = null;

            // A new native device (master switch off and on again): register the textures with it again
            if (NativeMode && nativeGeneration != NativePlugin.DeviceGeneration)
            {
                nativeGeneration = NativePlugin.DeviceGeneration;
                nativeInput = nativeMask = nativeDebug = nativeDebugEnvironment = nativeGI = nativeReflection = nativeGlassOutput = nativeGlassEnvironment = null;
                if (!internalSpace) ScattererOceanSurface.ForgetNativeView();
                nativeAlbedo = null;
                nativeAlbedoSet = false;
            }

            // Shared between cameras (near + far camera when KSP doesn't merge them): updated and built once per frame
            if (light == null || (!NativeMode && !RaytracingScene.Update(SceneLayerMask, maxDistance, targetCamera)))
            {
                ShadowMaskInjector.Deactivate();
                return;
            }

            // The flight camera updates the scene (the IVA camera's position is in internal space)
            if (NativeMode && !internalSpace)
                NativeScene.Update(SceneLayerMask, maxDistance, targetCamera);

            EnsureTextures();

            Vector3 lightDir = -(internalSpace ? sunLight : light).transform.forward;

            Matrix4x4 spaceToWorld = SpaceToWorld;
            Matrix4x4 cameraToWorld = spaceToWorld * targetCamera.cameraToWorldMatrix;
            bool deferred = targetCamera.actualRenderingPath == RenderingPath.DeferredShading;

            if (!NativeMode && RaytracingScene.ClaimBuildThisFrame())
            {
                rayCommandBuffer.BuildRayTracingAccelerationStructure(accelerationStructure);
                if (RaytracingScene.DynamicStructure != null)
                    rayCommandBuffer.BuildRayTracingAccelerationStructure(RaytracingScene.DynamicStructure);
            }

            // Ray origins: world positions from depth, pushed along the normal and towards the light. Set in the command
            // buffer, not on the material: the material is read when the render thread runs the buffer, by then possibly
            // holding the next frame's camera (one frame of wrong ray origins while moving: a shadow flicker).
            rayCommandBuffer.SetGlobalMatrix(RTShadowProjectionProperty, targetCamera.projectionMatrix);
            rayCommandBuffer.SetGlobalMatrix(RTShadowCameraToWorldProperty, cameraToWorld);
            rayCommandBuffer.SetGlobalVector(RTShadowLightDirProperty, lightDir);
            rayCommandBuffer.SetGlobalVector(RTShadowBiasProperty, new Vector4(bias.x, bias.y, bias.z, Mathf.Max(0f, TerminatorLift)));
            // The gbuffer's normals are in the camera's space (internal space for the IVA camera): rotated to the world
            rayCommandBuffer.SetGlobalFloat(RTShadowUseGBufferNormalsProperty, deferred ? 1f : 0f);
            rayCommandBuffer.SetGlobalMatrix(RTShadowNormalToWorldProperty, spaceToWorld);
            // The gbuffer isn't bound as globals yet at this event: normals (GBuffer2) and smoothness (GBuffer1 alpha, the
            // reflections' roughness) set explicitly
            if (deferred)
            {
                rayCommandBuffer.SetGlobalTexture(CameraGBufferTexture2Property, BuiltinRenderTextureType.GBuffer2);
                rayCommandBuffer.SetGlobalTexture(CameraGBufferTexture1Property, BuiltinRenderTextureType.GBuffer1);

                // The albedo, for the hull windows (SmoothnessRemap.cginc)
                rayCommandBuffer.SetGlobalTexture(CameraGBufferTexture0Property, BuiltinRenderTextureType.GBuffer0);
            }
            bool ivaMask = !internalSpace && MaskBehindIVA && NativeMode && ivaCoverage != null && Time.frameCount - ivaCoverageFrame == 1;
            if (!internalSpace) IVAMaskActive = ivaMask;
            if (ivaMask)
            {
                rayCommandBuffer.SetGlobalTexture(RTIVAMaskProperty, ivaCoverage);
                // This camera's directions into the mask's view: through the interior's space now (the cockpit moves with
                // the vessel), into the IVA camera as it was then
                rayCommandBuffer.SetGlobalMatrix(RTIVAMaskReprojectProperty,
                    ivaCoverageViewProj * InternalToWorld().inverse * targetCamera.cameraToWorldMatrix);
            }
            rayCommandBuffer.SetGlobalFloat(RTIVAMaskOnProperty, ivaMask ? 1f : 0f);
            // The ground mask from the stencil (RayInputs pass 4), before the passes reading the smoothness: the guides
            // below, then the reflections and lighting passes. A temporary texture of the camera's size, released with the
            // camera's rendering.
            bool groundMask = deferred && inputsMaterial.passCount > 5;
            if (groundMask)
            {
                rayCommandBuffer.GetTemporaryRT(RTGroundMaskProperty, -1, -1, 0, FilterMode.Point, RenderTextureFormat.R8);
                rayCommandBuffer.SetRenderTarget(RTGroundMaskProperty, BuiltinRenderTextureType.CameraTarget);
                rayCommandBuffer.ClearRenderTarget(false, true, Color.clear);
                rayCommandBuffer.DrawProcedural(Matrix4x4.identity, inputsMaterial, 4, MeshTopology.Triangles, 3);
                if (ShowGroundMask)
                    debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, inputsMaterial, 5);
            }
            rayCommandBuffer.SetGlobalFloat(RTGroundMaskOnProperty, groundMask ? 1f : 0f);
            rayCommandBuffer.Blit(null, inputTexture, inputsMaterial, 0);
            if (NativeMode && guideTexture != null && inputsMaterial.passCount > 1)
                rayCommandBuffer.Blit(null, guideTexture, inputsMaterial, 1);
            // The screen trace's hits, DLSS Ray Reconstruction's guides: the G-buffer's albedo and specular as they are
            bool screenMaterial = NativeMode && deferred && (GIRays.ScreenTraced || ReflectionsRays.ScreenTraced || Upscaling.RayReconstructs(targetCamera)) &&
                                  albedoTexture != null && specularTexture != null;
            if (screenMaterial)
            {
                rayCommandBuffer.Blit(BuiltinRenderTextureType.GBuffer0, albedoTexture);
                rayCommandBuffer.Blit(BuiltinRenderTextureType.GBuffer1, specularTexture);
            }
            rayCommandBuffer.SetGlobalFloat(RTIVAMaskOnProperty, 0f);
            if (internalSpace && MaskBehindIVA && NativeMode && inputsMaterial.passCount > 2)
            {
                if (ivaCoverage == null || ivaCoverage.width != inputTexture.width || ivaCoverage.height != inputTexture.height)
                {
                    Utils.ReleaseRenderTexture(ref ivaCoverage);
                    ivaCoverage = Utils.CreateRenderTexture(inputTexture.width, inputTexture.height, RenderTextureFormat.R8, false);
                }
                rayCommandBuffer.SetGlobalFloat(RTIVAMaskErodeProperty, IVAMaskErode);
                rayCommandBuffer.Blit(null, ivaCoverage, inputsMaterial, 2);
                ivaCoverageFrame = Time.frameCount;
                ivaCoverageViewProj = targetCamera.projectionMatrix * targetCamera.worldToCameraMatrix;
                if (ShowIVAMask && inputsMaterial.passCount > 3)
                {
                    debugCommandBuffer.SetGlobalTexture(RTIVAMaskProperty, ivaCoverage);
                    debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, inputsMaterial, 3);
                }
            }

            if (NativeMode)
            {
                // The native plugin copies the ray origins to its D3D12 device and the mask back, on the render thread
                if (nativeInput != inputTexture || nativeMask != shadowMask)
                {
                    NativePlugin.SetView(nativeView, inputTexture, shadowMask, inputsMaterial.passCount > 1 ? guideTexture : null);
                    nativeInput = inputTexture;
                    nativeMask = shadowMask;
                }
                RenderTexture wantedAlbedo = screenMaterial ? albedoTexture : null;
                if (!nativeAlbedoSet || nativeAlbedo != wantedAlbedo)
                {
                    NativePlugin.SetScreenMaterial(nativeView, wantedAlbedo, screenMaterial ? specularTexture : null);
                    nativeAlbedo = wantedAlbedo;
                    nativeAlbedoSet = true;
                }

                Vector3 cameraPosition = spaceToWorld.MultiplyPoint3x4(targetCamera.transform.position);
                float angularRadius = ComputeSunAngularRadius(cameraPosition);
                if (!internalSpace) SunAngularRadius = angularRadius;
                NativePlugin.SetShadowParams(nativeView, lightDir, maxDistance, angularRadius * SunSizeScale, Enabled ? ShadowSamples : 0);
                NativePlugin.SetViewCamera(nativeView, targetCamera, spaceToWorld);
                SetOcean();
                SetRayMask();
                NativePlugin.SetShadowStabilization(nativeView, StabilizedFrames(lightDir));
                if (WorldDebugView && !internalSpace) GILights.Update(cameraPosition, light); // its Lit mode shows them too
                bool glassVisible = GlassReflections && FindVisibleGlass();
                if (!GlassReflections) visibleGlass.Clear();
                bool oceanVisible = OceanVisible(deferred);
                // Ray Reconstruction is given its surface too (its waves' normals), whatever is traced from it
                oceanWanted = oceanVisible && (OceanReflections || OceanShadows && Enabled || Upscaling.RayReconstructs(targetCamera));
                if (!internalSpace) OceanInView = oceanVisible;
                glassWanted = SurfaceModesAvailable && giMaterial != null && glassInputsMaterial != null &&
                              glassCompositeMaterial != null && (glassVisible || oceanWanted);
                bool giApplied = RecordGI(internalSpace ? sunLight : light, deferred, out bool reflectionsApplied);
                RecordGlass(internalSpace ? sunLight : light, spaceToWorld, cameraPosition);
                // The RT world view lights its hits with it: rendered before the event even without GI and reflections
                if (WorldDebugView && !internalSpace && giMaterial != null) UpdateEnvironment(reflectionEnvironment != null);
                rayCommandBuffer.IssuePluginEventAndData(NativePlugin.RenderEventAndDataFunc, NativePlugin.RenderEventView, NativePlugin.CommitViewFrame(nativeView));
                if (giApplied)
                {
                    rayCommandBuffer.SetGlobalTexture(RTGITextureProperty, giTexture);
                    rayCommandBuffer.SetGlobalInt(UseRTGIProperty, 1);
                }
                if (reflectionsApplied)
                {
                    rayCommandBuffer.SetGlobalTexture(RTReflectionTextureProperty, reflectionTexture);
                    rayCommandBuffer.SetGlobalInt(UseRTReflectionsProperty, 1);
                }
                ReflectionsAppliedFrame[internalSpace ? 1 : 0] = reflectionsApplied ? Time.frameCount : -1;
            }
            else if (Enabled)
            {
                rayCommandBuffer.SetRayTracingShaderPass(rayTracingShader, "KSPRaytracing");
                BindStructures(rayCommandBuffer);
                rayCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTShadowInputProperty, inputTexture);
                rayCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTShadowMaskProperty, shadowMask);
                rayCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTShadowLightDirProperty, lightDir);
                rayCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTShadowMaxDistanceProperty, maxDistance);
                rayCommandBuffer.DispatchRays(rayTracingShader, ShadowRayGenName, (uint)shadowMask.width, (uint)shadowMask.height, 1, targetCamera);
            }

            if (Enabled) ShadowMaskInjector.Activate(light, shadowMask);

            if (!loggedCameraInfo)
            {
                loggedCameraInfo = true;
                Debug.Log($"[KSPRaytracing] {targetCamera.name}: {targetCamera.actualRenderingPath}, mask {shadowMask.width}x{shadowMask.height}, " +
                          $"camera {targetCamera.pixelWidth}x{targetCamera.pixelHeight}, target {(targetCamera.targetTexture != null ? targetCamera.targetTexture.width + "x" + targetCamera.targetTexture.height : "screen")}, " +
                          $"MSAA {(targetCamera.allowMSAA ? QualitySettings.antiAliasing : 0)}, HDR {targetCamera.allowHDR}, depth texture {targetCamera.depthTextureMode}");
            }

            if (ShowRawMask)
                debugCommandBuffer.Blit(shadowMask, BuiltinRenderTextureType.CameraTarget);

            // The IVA camera shows the flight camera's view (RTWorldDebugOverlay), traced from the same place. Its shadow
            // caster pick is its own: from its shadow rays' origins (the flight camera's are the outside behind the cockpit)
            bool ivaShadowPick = internalSpace && PickShadowRequested && NativeMode && debugMaterial != null;
            if (internalSpace && NativeMode) ivaViewFrame = Time.frameCount;
            if ((WorldDebugView && debugMaterial != null && !internalSpace) || ivaShadowPick)
                RecordWorldDebugView(lightDir, light.color * light.intensity, ivaShadowPick);
            else if (NativeMode)
                NativePlugin.SetDebugParams(nativeView, false, 0, Vector4.zero, Vector4.zero, Matrix4x4.identity, Vector3.zero, Color.black, 0f, 0f);
        }

        // RTGI (native mode), for the GI debug view and the final render: the environment for the misses rendered before
        // the shadow event (issued right after), the debug view displayed after the image effects (on the IVA camera only
        // over the cockpit, the flight camera's view around it). Returns whether the final render gets it this frame, and
        // the RT reflections (the same rays from the GGX lobe, their own view in the plugin).
        bool RecordGI(Light light, bool deferred, out bool reflections)
        {
            bool apply = ApplyGI && deferred;
            bool available = giMaterial != null && guideTexture != null && SurfaceModesAvailable && inputsMaterial.passCount > 1;
            // The debug view shown: the reflections' or the GI's, NRD's validation forces its own
            bool debugReflections = NrdValidation == NrdValidationMode.Reflections ||
                                    (ReflectionsDebugView && NrdValidation != NrdValidationMode.RTGI);
            bool showGI = !debugReflections && (GIDebugView || NrdValidation == NrdValidationMode.RTGI);
            reflections = ApplyReflections && deferred && available;
            bool traceReflections = (reflections || debugReflections) && available;
            bool enabled = (showGI || apply) && available;
            if (!traceReflections) NativePlugin.SetReflectionParams(nativeView, false, 0, Color.black, 0f, 0f);
            if (!enabled) NativePlugin.SetGIParams(nativeView, false, 0, Color.black, 0f, 0f);
            if (!enabled && !traceReflections) return false;
            bool debug = showGI || debugReflections;

            if (giTexture == null || giTexture.width != inputTexture.width || giTexture.height != inputTexture.height)
            {
                Utils.ReleaseRenderTexture(ref giTexture);
                giTexture = Utils.CreateRenderTexture(inputTexture.width, inputTexture.height, RenderTextureFormat.ARGBHalf, true);
            }
            UpdateEnvironment(traceReflections || glassWanted);
            int scale = Mathf.Max((int)GIResolution, 1);
            int reflectionScale = Mathf.Max((int)ReflectionsResolution, 1);
            bool fullResolution = Upscaling.RayReconstructs(targetCamera); // whatever the settings (native, RenderView)
            int tracedScale = fullResolution ? 1 : scale, tracedReflectionScale = fullResolution ? 1 : reflectionScale;
            if (enabled) GIStats.Pixels += (long)((giTexture.width + tracedScale - 1) / tracedScale) * ((giTexture.height + tracedScale - 1) / tracedScale);
            if (traceReflections)
                GIStats.ReflectionPixels += (long)((giTexture.width + tracedReflectionScale - 1) / tracedReflectionScale) * ((giTexture.height + tracedReflectionScale - 1) / tracedReflectionScale);
            GIStats.Views++;
            if (nativeGI != giTexture)
            {
                NativePlugin.SetGIView(nativeView, giTexture, giEnvironment);
                nativeGI = giTexture;
            }

            if (traceReflections)
            {
                if (reflectionTexture == null || reflectionTexture.width != giTexture.width || reflectionTexture.height != giTexture.height)
                {
                    Utils.ReleaseRenderTexture(ref reflectionTexture);
                    reflectionTexture = Utils.CreateRenderTexture(giTexture.width, giTexture.height, RenderTextureFormat.ARGBHalf, true);
                }
                if (nativeReflection != reflectionTexture)
                {
                    NativePlugin.SetReflectionView(nativeView, reflectionTexture, reflectionEnvironment);
                    nativeReflection = reflectionTexture;
                }
                NativePlugin.SetReflectionParams(nativeView, true, debugReflections ? (int)ReflectionsMode : 0, light.color * light.intensity, ReflectionsRays.MaxDistance, maxDistance);
            }

            if (enabled)
                NativePlugin.SetGIParams(nativeView, true, GIDebugView ? (int)GIMode : 0, light.color * light.intensity, GIRays.MaxDistance, maxDistance);
            NativePlugin.SetGIDenoiser((int)GIDenoiser, GIAccumulatedFrames, GIPrepassBlur);
            NativePlugin.SetRelaxAntilag(GIAntilag, ReflectionsAntilag);
            NativePlugin.SetNrdValidation((int)NrdValidation);
            NativePlugin.SetReflectionDenoiser((int)ReflectionsDenoiser, ReflectionsAccumulatedFrames, ReflectionsPrepassBlur);
            NativePlugin.SetGISpecular(GISpecular);
            NativePlugin.SetEonDiffuse(DeferredLighting.EonDiffuse);
            NativePlugin.SetMissAmbient(MissAmbient);
            NativePlugin.SetSpecularResolve((int)SpecularResolve, SpecularResolveStrength);
            NativePlugin.SetSplitIndirect(GIRays.Split, ReflectionsRays.Split);
            NativePlugin.SetGICheckerboard(GICheckerboard, ReflectionsCheckerboard);
            NativePlugin.SetScreenTrace(false, GIRays);
            NativePlugin.SetScreenTrace(true, ReflectionsRays);
            NativePlugin.SetGIScale(scale, reflectionScale);
            long lightsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            GILights.Update(SpaceToWorld.MultiplyPoint3x4(targetCamera.transform.position), light);
            GIStats.LightsMs += GIStats.Elapsed(lightsStart);

            if (apply && internalSpace) IVALightmap.Apply(GIIVALightmap); // before the IVA's G-buffer pass
            Shader.SetGlobalFloat(RTSceneryLightmapKeptProperty, apply && !internalSpace ? GISceneryLightmap : 1f); // before the G-buffer pass
            Shader.SetGlobalFloat(RTSceneryLightmapSourcesProperty, GISceneryLightmapSources);
            if (!debug) return apply;

            giMaterial.SetTexture(RTGITextureProperty, debugReflections ? reflectionTexture : giTexture);
            giMaterial.SetFloat(RTGIExposureProperty, GIExposure);
            giMaterial.SetFloat(RTGIOverlayProperty, internalSpace ? 1f : 0f);
            debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, giMaterial, 0);
            return apply;
        }

        // The ray traced world's ocean for this view's frame (NativePlugin.SetViewOcean): Scatterer's, while it draws
        // it for the flight camera, at the body's radius, in its upwelling color
        // The instances this view's rays see: the flight cameras leave the interiors out (traced at their place inside
        // their parts, they poke through the hulls: shadows on the outside), unless the parts around the interior are
        // hidden (IVA view: the interior stands in for them); the IVA camera sees everything
        void SetRayMask()
        {
            uint mask = internalSpace || SceneSources.HideIvaShells ? 0xFFu : 0xFFu & ~RaytracingScene.MaskIVA;
            NativePlugin.SetViewRayMask(nativeView, mask);
        }

        void SetOcean()
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (!internalSpace)
                oceanInWorldFrame = OceanInWorld && body != null && body.ocean && ScattererOcean.DrawnBy(targetCamera);
            if (oceanInWorldFrame && body != null)
                NativePlugin.SetViewOcean(nativeView, (Vector3)body.position, (float)body.Radius, ScattererOcean.WaterAlbedo);
            else
                NativePlugin.SetViewOcean(nativeView, Vector3.zero, 0f, Color.black);
        }

        bool glassWanted; // this frame: on, with glass or water in view
        bool oceanWanted; // this frame: Scatterer's ocean drawn by this camera, its water reflections or shadows on

        // Scatterer's ocean drawn by this camera this frame (its OnWillRenderObject, in the culling before this
        // OnPreRender), the flight camera only
        bool OceanVisible(bool deferred)
        {
            if (internalSpace || !deferred || FlightGlobals.currentMainBody == null || glassInputsMaterial == null || glassInputsMaterial.passCount < 2)
                return false;
            return ScattererOcean.DrawnBy(targetCamera);
        }

        void SetGlassMatrices(CommandBuffer cb, Matrix4x4 gpuViewProj, Matrix4x4 view, Matrix4x4 spaceToWorld, Vector3 cameraPosition)
        {
            cb.SetGlobalMatrix(RTGlassGpuViewProjProperty, gpuViewProj);
            cb.SetGlobalMatrix(RTGlassViewProjProperty, targetCamera.projectionMatrix * view);
            cb.SetGlobalMatrix(RTGlassSpaceToWorldProperty, spaceToWorld);
            cb.SetGlobalVector(RTGlassCameraPosProperty, cameraPosition);
        }

        // The mirrors of what the glass G-buffer holds
        void TraceGlass(CommandBuffer cb, int eventFlags = 0)
        {
            cb.IssuePluginEventAndData(NativePlugin.RenderEventAndDataFunc, NativePlugin.RenderEventGlass, (System.IntPtr)(nativeView | eventFlags));
        }

        // Then over the image. alone: also into this texture, black elsewhere
        void CompositeGlass(CommandBuffer cb, RenderTexture alone = null)
        {
            cb.SetGlobalTexture(RTGlassOutputProperty, glassOutput);
            cb.SetGlobalTexture(RTGlassPositionsProperty, glassPositions);
            cb.SetGlobalTexture(RTGlassNormalsProperty, glassNormals);
            cb.SetGlobalFloat(RTGlassReflectanceProperty, GlassReflectance);
            cb.SetGlobalFloat(RTWaterReflectanceProperty, WaterReflectance);
            if (alone != null)
            {
                cb.SetRenderTarget(alone);
                cb.ClearRenderTarget(false, true, Color.clear);
                cb.Blit(null, alone, glassCompositeMaterial, 0);
            }
            cb.Blit(null, BuiltinRenderTextureType.CameraTarget, glassCompositeMaterial, 0);
        }

        // The glass in the camera's view (its culling mask, Unity's culling of the previous frame)
        bool FindVisibleGlass()
        {
            visibleGlass.Clear();
            int mask = targetCamera.cullingMask;
            foreach (Renderer renderer in NativeScene.GlassRenderers)
                if (renderer != null && renderer.enabled && renderer.isVisible && renderer.gameObject.activeInHierarchy &&
                    (mask & (1 << renderer.gameObject.layer)) != 0)
                    visibleGlass.Add(renderer);
            return visibleGlass.Count > 0;
        }

        // RT water and glass reflections, each: its G-buffer, the glass event (after the shadow event, its TLAS: copies the
        // G-buffer to the native plugin and traces the mirrors, for the water the sun's shadows), the reflections over the
        // image.
        // - the water right after Scatterer's ocean is drawn: under its atmosphere, the clouds, the particles, and in the
        //   image without transparent objects Ray Reconstruction is given (TransparentLayers);
        // - the glass after the transparent pass that draws it, in front of the water (the ocean's depth kept).
        void RecordGlass(Light light, Matrix4x4 spaceToWorld, Vector3 cameraPosition)
        {
            if (!internalSpace && !(OceanShadows && Enabled)) ScattererOceanSurface.ReleaseShadows();
            if (!glassWanted)
            {
                NativePlugin.SetGlassParams(nativeView, false, Color.black, 0f, 0f);
                if (!internalSpace) ScattererOceanSurface.RestoreShadows();
                if (!GlassReflections && !OceanReflections && !(OceanShadows && Enabled) && nativeGlassOutput != null)
                {
                    NativePlugin.SetGlassView(nativeView, null, null, null, null);
                    nativeGlassOutput = nativeGlassEnvironment = null;
                    Utils.ReleaseRenderTexture(ref glassPositions);
                    Utils.ReleaseRenderTexture(ref glassNormals);
                    Utils.ReleaseRenderTexture(ref glassDepth);
                    Utils.ReleaseRenderTexture(ref glassOutput);
                }
                return;
            }

            UpdateEnvironment(true); // done already when RecordGI traced something this frame
            int width = inputTexture.width, height = inputTexture.height;
            // Ray Reconstruction: a ray per pixel, as the others (RecordGI)
            int glassScale = Upscaling.RayReconstructs(targetCamera) ? 1 : Mathf.Max((int)GlassResolution, 1);
            int traceWidth = (width + glassScale - 1) / glassScale, traceHeight = (height + glassScale - 1) / glassScale;
            if (glassOutput == null || glassPositions.width != width || glassPositions.height != height ||
                glassOutput.width != traceWidth || glassOutput.height != traceHeight)
            {
                Utils.ReleaseRenderTexture(ref glassPositions);
                Utils.ReleaseRenderTexture(ref glassNormals);
                Utils.ReleaseRenderTexture(ref glassDepth);
                Utils.ReleaseRenderTexture(ref glassOutput);
                glassPositions = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBFloat, false);
                glassNormals = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBHalf, false);
                glassOutput = Utils.CreateRenderTexture(traceWidth, traceHeight, RenderTextureFormat.ARGBHalf, true);
                glassOutput.filterMode = FilterMode.Bilinear; // the composite's upsampling (coverage weighted)
                glassDepth = new RenderTexture(width, height, 24, RenderTextureFormat.Depth) { antiAliasing = 1 };
                glassDepth.Create();
            }
            if (nativeGlassOutput != glassOutput || nativeGlassEnvironment != reflectionEnvironment)
            {
                NativePlugin.SetGlassView(nativeView, glassOutput, reflectionEnvironment, glassPositions, glassNormals);
                nativeGlassOutput = glassOutput;
                nativeGlassEnvironment = reflectionEnvironment;
            }

            // The G-buffer: drawn with the camera's matrices (Unity's render texture convention, as the blits), the glass
            // behind the opaque scene clipped against its depth
            Matrix4x4 view = targetCamera.worldToCameraMatrix;
            Matrix4x4 gpuViewProj = GL.GetGPUProjectionMatrix(targetCamera.projectionMatrix, true) * view;
            glassTargets[0] = glassPositions;
            glassTargets[1] = glassNormals;
            NativePlugin.SetGlassParams(nativeView, true, light.color * light.intensity, ReflectionsRays.MaxDistance, maxDistance); // mirrors: the reflections' length
            if (oceanWanted)
            {
                CommandBuffer cb = waterCommandBuffer;
                SetGlassMatrices(cb, gpuViewProj, view, spaceToWorld, cameraPosition);
                cb.SetRenderTarget(glassTargets, glassDepth);
                cb.ClearRenderTarget(true, true, Color.clear);
                // GlassInputs pass 1: a full screen triangle, the ocean's own depth (the glass in front of it drawn after)
                cb.SetGlobalMatrix(RTGlassGpuInvViewProjProperty, gpuViewProj.inverse);
                cb.SetGlobalVector(RTGlassSizeProperty, new Vector4(width, height, 0f, 0f));
                cb.SetGlobalVector(RTOceanCameraWorldProperty, targetCamera.transform.position);
                cb.SetGlobalVector(RTOceanCameraForwardProperty, targetCamera.transform.forward);
                cb.SetGlobalVector(RTOceanPlanetCenterProperty, (Vector3)FlightGlobals.currentMainBody.position);
                ScattererOceanSurface.Begin(cb, targetCamera);
                cb.DrawProcedural(Matrix4x4.identity, glassInputsMaterial, 1, MeshTopology.Triangles, 3);
                ScattererOceanSurface.End(cb, targetCamera);

                // The shadows fade out with the RT world, or before Unity's: Scatterer's shader has none beyond
                float shadowsEnd = Mathf.Min(maxDistance, QualitySettings.shadowDistance * 0.75f);
                Vector2 shadowsFade = RangeFadeStart > 0f ? new Vector2(shadowsEnd * Mathf.Clamp01(RangeFadeStart), shadowsEnd)
                    : shadowsEnd < maxDistance ? new Vector2(shadowsEnd * 0.75f, shadowsEnd) : Vector2.zero;
                bool shadows = OceanShadows && Enabled && light.shadows != LightShadows.None &&
                    ScattererOceanSurface.PrepareShadows(targetCamera, nativeView, glassPositions,
                        Upscaling.RayReconstructs(targetCamera) ? 1 : OceanShadowSamples, shadowsFade);
                if (!shadows) ScattererOceanSurface.RestoreShadows();

                TraceGlass(cb, NativePlugin.GlassEventWater | (shadows ? NativePlugin.GlassEventWaterShadows : 0) |
                               (OceanReflections ? 0 : NativePlugin.GlassEventNoMirrors));
                if (shadows) ScattererOceanSurface.ShadeShadows(cb);
                if (OceanReflections) CompositeGlass(cb, Upscaling.RayReconstructs(targetCamera) ? Upscaling.WaterReflections : null);
                if (shadows || OceanReflections) ScattererOceanSurface.CopyScreen(cb, targetCamera);
                // After Scatterer's, added there each frame (its culling)
                targetCamera.RemoveCommandBuffer(WaterCameraEvent, cb);
                targetCamera.AddCommandBuffer(WaterCameraEvent, cb);
            }
            if (visibleGlass.Count > 0)
            {
                CommandBuffer cb = glassCommandBuffer;
                SetGlassMatrices(cb, gpuViewProj, view, spaceToWorld, cameraPosition);
                cb.SetRenderTarget(glassTargets, glassDepth);
                // The water already in the image: only its depth kept (all of it for the debug view, of both)
                if (!oceanWanted || !GlassDebugView) cb.ClearRenderTarget(!oceanWanted, true, Color.clear);
                foreach (Renderer renderer in visibleGlass)
                {
                    MeshFilter filter = renderer is SkinnedMeshRenderer ? null : renderer.GetComponent<MeshFilter>();
                    Mesh mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : filter != null ? filter.sharedMesh : null;
                    if (mesh == null) continue;
                    Material[] materials = renderer.sharedMaterials;
                    for (int i = 0; i < materials.Length; i++)
                        if (NativeScene.IsGlassMaterial(materials[i], renderer))
                            cb.DrawRenderer(renderer, glassInputsMaterial, Mathf.Min(i, mesh.subMeshCount - 1), 0);
                }
                TraceGlass(cb);
                CompositeGlass(cb);
                rayCommandBuffer.SetGlobalInt(RTGlassAppliedProperty, 1);
                cb.SetGlobalInt(RTGlassAppliedProperty, 0);
            }

            if (GlassDebugView)
            {
                giMaterial.SetTexture(RTGITextureProperty, glassOutput);
                giMaterial.SetFloat(RTGIExposureProperty, GIExposure);
                giMaterial.SetFloat(RTGIOverlayProperty, internalSpace ? 1f : 0f);
                debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, giMaterial, 0);
            }
        }

        static Texture CaptureSky()
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            Texture cube = SkyCapture.Update();
            GIStats.SkyMs += GIStats.Elapsed(start);
            return cube;
        }

        // The GI environment (lat-long, for the rays that miss, also shown by the world debug view on its misses), once
        // per frame in the shadow command buffer
        int environmentFrame = -1;
        void UpdateEnvironment(bool reflections)
        {
            if (environmentFrame == Time.frameCount && giEnvironment != null && (!reflections || reflectionEnvironment != null)) return;
            environmentFrame = Time.frameCount;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { UpdateEnvironmentTimed(reflections); }
            finally { GIStats.EnvironmentMs += GIStats.Elapsed(start); }
        }

        void UpdateEnvironmentTimed(bool reflections)
        {
            if (reflections && reflectionEnvironment == null)
            {
                reflectionEnvironment = Utils.CreateRenderTexture(ReflectionEnvironmentWidth, EnvironmentHeight(ReflectionEnvironmentWidth), RenderTextureFormat.ARGBHalf, false);
                reflectionEnvironment.wrapMode = TextureWrapMode.Repeat;
                reflectionEnvironment.filterMode = FilterMode.Bilinear;
            }
            if (!reflections) nativeReflection = nativeGlassEnvironment = null; // its environment may be released below: given again when back
            if (!reflections && reflectionEnvironment != null)
            {
                NativePlugin.SetReflectionView(nativeView, null, null);
                Utils.ReleaseRenderTexture(ref reflectionEnvironment);
            }

            if (giEnvironment == null)
            {
                giEnvironment = Utils.CreateRenderTexture(GIEnvironmentWidth, EnvironmentHeight(GIEnvironmentWidth), RenderTextureFormat.ARGBHalf, false);
                giEnvironment.wrapMode = TextureWrapMode.Repeat;
                giEnvironment.filterMode = FilterMode.Bilinear;
            }

            // The environment: Unity's ambient, or the most important reflection probe around the camera, else Unity's
            // default (skybox)
            float scale = 1f;
            GISkySource sky = EffectiveGISky;
            Texture cube = sky == GISkySource.ReflectionProbe ? FindEnvironmentProbe(out scale)
                         : sky == GISkySource.Sky ? CaptureSky() : null;
            environmentCube = cube;
            environmentCubeScale = scale;
            if (cube == null && sky != GISkySource.ReflectionProbe)
            {
                SetAmbientSH(rayCommandBuffer, AmbientSH());
                if (Time.unscaledTime - lastAmbientLog > 10f)
                {
                    lastAmbientLog = Time.unscaledTime;
                    Debug.Log("[KSPRaytracing] GI sky: Unity ambient " + $"{RenderSettings.ambientMode}, light {RenderSettings.ambientLight}, sky {RenderSettings.ambientSkyColor}, intensity {RenderSettings.ambientIntensity}, SH L0 ({RenderSettings.ambientProbe[0, 0]:F3}, {RenderSettings.ambientProbe[1, 0]:F3}, {RenderSettings.ambientProbe[2, 0]:F3})");
                }
                rayCommandBuffer.Blit(null, giEnvironment, giMaterial, 2);
                if (reflections) rayCommandBuffer.Blit(null, reflectionEnvironment, giMaterial, 2);
            }
            else if (cube != null)
            {
                // A blurred level, about GIEnvironmentFaceSize px per face: one ray per pixel of a diffuse bounce, less noise
                float mip = Mathf.Max(0f, Mathf.Log(Mathf.Max(cube.width, 1) / (float)Mathf.Max(GIEnvironmentFaceSize, 1), 2f));
                rayCommandBuffer.SetGlobalTexture(RTGIEnvironmentCubeProperty, cube);
                rayCommandBuffer.SetGlobalFloat(RTGIEnvironmentScaleProperty, scale);
                // The tiles: mip k of a 128 px face probe (Unity's roughness steps), offset for larger cubes
                float tileOffset = Mathf.Max(0f, Mathf.Round(Mathf.Log(Mathf.Max(cube.width, 1) / (float)EnvironmentTileFace, 2f)));
                rayCommandBuffer.SetGlobalFloat(RTGIEnvironmentTileMipOffsetProperty, tileOffset);
                rayCommandBuffer.SetGlobalFloat(RTGIEnvironmentMaxMipProperty, Mathf.Max(cube.mipmapCount - 1, 0));
                if (reflections)
                {
                    // The reflections: the sharpest level
                    rayCommandBuffer.SetGlobalFloat(RTGIEnvironmentMipProperty, 0f);
                    rayCommandBuffer.Blit(null, reflectionEnvironment, giMaterial, 1);
                }
                rayCommandBuffer.SetGlobalFloat(RTGIEnvironmentMipProperty, Mathf.Min(mip, cube.mipmapCount - 1));
                rayCommandBuffer.Blit(null, giEnvironment, giMaterial, 1);
            }
            else
            {
                rayCommandBuffer.SetRenderTarget(giEnvironment);
                rayCommandBuffer.ClearRenderTarget(false, true, Color.black);
                if (reflections)
                {
                    rayCommandBuffer.SetRenderTarget(reflectionEnvironment);
                    rayCommandBuffer.ClearRenderTarget(false, true, Color.black);
                }
            }

        }

        // Unity's ambient as spherical harmonics (linear). KSP sets the flat ambient color at runtime, which doesn't
        // update RenderSettings.ambientProbe (left at 0): built from the colors in the flat and trilight modes.
        static SphericalHarmonicsL2 AmbientSH()
        {
            var sh = new SphericalHarmonicsL2();
            switch (RenderSettings.ambientMode)
            {
                case AmbientMode.Flat:
                    sh.AddAmbientLight(RenderSettings.ambientLight.linear);
                    return sh;
                case AmbientMode.Trilight:
                    // Rough: the average of the three colors, plus the sky / ground difference along y
                    Color sky = RenderSettings.ambientSkyColor.linear, equator = RenderSettings.ambientEquatorColor.linear,
                          ground = RenderSettings.ambientGroundColor.linear;
                    sh.AddAmbientLight((sky + equator + ground) / 3f);
                    return sh;
                default:
                    return RenderSettings.ambientProbe;
            }
        }

        // Unity's SphericalHarmonicsL2 to the unity_SHAr..unity_SHC layout ShadeSH9 evaluates
        static readonly Vector4[] shConstants = new Vector4[7];
        static void SetAmbientSH(CommandBuffer cmd, SphericalHarmonicsL2 sh)
        {
            for (int c = 0; c < 3; c++)
            {
                shConstants[c] = new Vector4(sh[c, 3], sh[c, 1], sh[c, 2], sh[c, 0] - sh[c, 6]);
                shConstants[3 + c] = new Vector4(sh[c, 4], sh[c, 5], sh[c, 6] * 3f, sh[c, 7]);
            }
            shConstants[6] = new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f);
            for (int i = 0; i < 7; i++)
                cmd.SetGlobalVector(RTGISHProperties[i], shConstants[i]);
        }

        ReflectionProbe environmentProbe;
        static Texture loggedEnvironment;
        static float lastAmbientLog = -100f;
        int environmentProbeFrame = -1000;

        // The cubemap of the reflection probe that would light an object at the camera (highest importance, then the
        // smallest containing it), searched again every second; scale: its intensity
        Texture FindEnvironmentProbe(out float scale)
        {
            if (Time.frameCount - environmentProbeFrame > 60 || environmentProbe == null || !environmentProbe.isActiveAndEnabled)
            {
                environmentProbeFrame = Time.frameCount;
                Vector3 position = targetCamera.transform.position;
                // HDR probes first: in the editors TexturesUnlimited's (TUEditorReflectionProbe, 8 bit, rendered once,
                // mostly green ground: every ray missing the RT world came back green) wins on importance over
                // Deferred's HDR VAB/SPH probe
                environmentProbe = FindObjectsOfType<ReflectionProbe>()
                    .Where(p => p.isActiveAndEnabled && p.texture != null && p.bounds.Contains(position))
                    .OrderByDescending(p => p.hdr)
                    .ThenByDescending(p => p.importance)
                    .ThenBy(p => p.bounds.size.sqrMagnitude)
                    .FirstOrDefault();

                Texture found = environmentProbe != null ? environmentProbe.texture : ReflectionProbe.defaultTexture;
                if (found != loggedEnvironment)
                {
                    loggedEnvironment = found;
                    Debug.Log($"[KSPRaytracing] GI environment: " + (environmentProbe != null
                        ? $"probe {environmentProbe.name} ({environmentProbe.mode}, intensity {environmentProbe.intensity}, hdr {environmentProbe.hdr})"
                        : $"default reflection (intensity {RenderSettings.reflectionIntensity})") +
                        (found != null ? $", {found.name} {found.GetType().Name} {found.width}x{found.height} {found.graphicsFormat}, {found.mipmapCount} mips" : ", none"));
                }
            }

            if (environmentProbe != null && environmentProbe.texture != null)
            {
                scale = environmentProbe.intensity;
                return environmentProbe.texture;
            }
            scale = RenderSettings.reflectionIntensity;
            return ReflectionProbe.defaultTexture;
        }

        // The shadow pass's ray at the picked pixel, for the shadow caster pick
        public class ShadowPick
        {
            public Vector4 origin;        // the ray's (world space), w = view depth
            public Vector4 normal;        // the pixel's, as the denoisers get it
            public Vector3 towardsLight, cameraPosition;
            public string lights;         // the one used, then every other directional light
        }

        static readonly System.Collections.Generic.List<string> pickLights = new System.Collections.Generic.List<string>();

        ShadowPick BeginShadowPick(Vector3 lightDir, Vector3 cameraPosition)
        {
            Light used = internalSpace ? sunLight : mainLight;
            pickLights.Clear();
            foreach (Light light in FindObjectsOfType<Light>())
                if (light.type == LightType.Directional && light.isActiveAndEnabled && light != used)
                    pickLights.Add(DescribeLight(light));

            var pick = new ShadowPick
            {
                towardsLight = lightDir,
                cameraPosition = cameraPosition,
                lights = $"\nlight used: {DescribeLight(used)}\nother directional lights: {(pickLights.Count > 0 ? string.Join("; ", pickLights) : "none")}",
            };
            // The same pixel as WorldDebugRays.hlsl's pick. Requested before the pick's own readback: here when it completes
            if (inputTexture != null)
                debugCommandBuffer.RequestAsyncReadback(inputTexture, 0, inputTexture.width / 2, 1, inputTexture.height / 2, 1, 0, 1,
                                                        r => { if (!r.hasError) pick.origin = r.GetData<Vector4>()[0]; });
            if (guideTexture != null)
                debugCommandBuffer.RequestAsyncReadback(guideTexture, 0, guideTexture.width / 2, 1, guideTexture.height / 2, 1, 0, 1, TextureFormat.RGBAFloat,
                                                        r => { if (!r.hasError) pick.normal = r.GetData<Vector4>()[0]; });
            return pick;
        }

        // ray: the center pixel's camera ray (the hit point of a pick is along it at x meters), shadowPick: null for a pick
        static void OnPickReadback(AsyncGPUReadbackRequest request, ShadowPick shadowPick, Ray ray)
        {
            bool shadow = shadowPick != null;
            string prefix = shadow ? "Shadow caster: " : "Pick: ";
            if (request.hasError)
            {
                LastPick = prefix + "readback failed";
                return;
            }

            Vector4 data = request.GetData<Vector4>()[0];
            float hit = data.w;
            if (hit < 0.5f)
            {
                LastPick = prefix + (shadow ? (data.z <= 0f ? "no shadow ray at the center (sky)" : "none, lit at the center") + shadowPick.lights : "nothing at the center");
                Debug.Log("[KSPRaytracing] " + LastPick.Replace("\n", " | "));
                return;
            }

            // Shadow caster: traced from the shadow pass's own ray origin at the center, x = distance (negative: back face)
            if (shadow)
                prefix += $"hit at {Mathf.Abs(data.x):F3} m, {(data.x < 0f ? "back" : "front")} face, ";

            // w = instance + 1 + geometry * 2^18 (WorldDebugRays.hlsl PickCode)
            int code = Mathf.RoundToInt(hit);
            int geometry = code / 262144, instance = code % 262144 - 1;
            int input = NativePlugin.GetTlasInput(instance, out long generation);
            LastPick = prefix + (input < 0 ? "instance no longer known, pick again" : NativeScene.DescribeInstance(generation, input, geometry, Mathf.RoundToInt(data.z),
                                                                                                                     shadow ? (Vector3?)null : ray.GetPoint(data.x), shadowPick));
            if (shadow) LastPick += shadowPick.lights;
            Debug.Log("[KSPRaytracing] " + LastPick.Replace("\n", " | "));
        }

        void OnPostRender()
        {
            // Other cameras (scaled space, IVA, reflection probes) keep their regular shadows
            ShadowMaskInjector.Deactivate();
            surfaceLayers.Restore();
            if (!internalSpace) ScattererOceanSurface.RestoreShadows();
        }

        // The skinned-only structure is bound to its own slot, or the static one again when there is none
        // (the slot must stay bound)
        void BindStructures(CommandBuffer cmd)
        {
            var dynamic = RaytracingScene.DynamicStructure;
            cmd.SetRayTracingAccelerationStructure(rayTracingShader, RTShadowAccelerationStructureProperty, accelerationStructure);
            cmd.SetRayTracingAccelerationStructure(rayTracingShader, RTShadowDynamicAccelerationStructureProperty, dynamic ?? accelerationStructure);
            cmd.SetRayTracingFloatParam(rayTracingShader, RTShadowHasDynamicProperty, dynamic != null ? 1f : 0f);
        }

        // pickOnly: the IVA camera's shadow caster pick (not shown)
        void RecordWorldDebugView(Vector3 lightDir, Color sun, bool pickOnly = false)
        {
            Utils.GetCameraRenderDimensions(targetCamera, out int width, out int height);
            bool environment = NativeMode && giMaterial != null;
            if (environment) UpdateEnvironment(reflectionEnvironment != null); // keeps the reflections' as they are

            if (debugTexture == null || debugTexture.width != width || debugTexture.height != height)
            {
                Utils.ReleaseRenderTexture(ref debugTexture);
                debugTexture = Utils.CreateRenderTexture(width, height, RenderTextureFormat.ARGBFloat, true);
            }

            Matrix4x4 proj = targetCamera.projectionMatrix;
            var projParams = new Vector4(proj[0, 0], proj[1, 1], proj[0, 2], proj[1, 2]);
            Matrix4x4 spaceToWorld = SpaceToWorld;
            Vector3 camPos = spaceToWorld.MultiplyPoint3x4(targetCamera.transform.position);
            var camPosParam = new Vector4(camPos.x, camPos.y, camPos.z, targetCamera.nearClipPlane);
            Matrix4x4 cameraToWorld = spaceToWorld * targetCamera.cameraToWorldMatrix;

            if (NativeMode)
            {
                // Traced by the plugin at this camera's shadow event (issued above), right after the shadow rays
                RenderTexture lit = !environment ? null : reflectionEnvironment != null ? reflectionEnvironment : giEnvironment;
                if (nativeDebug != debugTexture || nativeDebugEnvironment != lit)
                {
                    NativePlugin.SetDebugView(nativeView, debugTexture, lit);
                    nativeDebug = debugTexture;
                    nativeDebugEnvironment = lit;
                }

                pickingShadow = PickShadowRequested && NativeMode && (internalSpace || Time.frameCount - ivaViewFrame > 1);
                NativePlugin.SetDebugParams(nativeView, true, (int)EffectiveDebugMode | (pickingShadow ? PickShadowCasterFlag : 0) | (PickRequested || pickingShadow ? PickPrimitiveFlag : 0) | (DebugGlassSeeThrough ? GlassSeeThroughFlag : 0) | (DeferredLighting.EonDiffuse ? EonFlag : 0) | (GISpecular ? SpecularFlag : 0), projParams, camPosParam, cameraToWorld, lightDir, sun, DebugMaxDistance, maxDistance);
            }
            else
            {
                BindStructures(rayCommandBuffer);
                rayCommandBuffer.SetRayTracingTextureParam(rayTracingShader, RTDebugOutputProperty, debugTexture);
                rayCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTDebugProjectionProperty, projParams);
                rayCommandBuffer.SetRayTracingMatrixParam(rayTracingShader, RTDebugCameraToWorldProperty, cameraToWorld);
                rayCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTDebugCameraPosProperty, camPosParam);
                rayCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTDebugMaxDistanceProperty, DebugMaxDistance);
                rayCommandBuffer.SetRayTracingVectorParam(rayTracingShader, RTShadowLightDirProperty, lightDir);
                rayCommandBuffer.SetRayTracingFloatParam(rayTracingShader, RTShadowMaxDistanceProperty, maxDistance);
                rayCommandBuffer.DispatchRays(rayTracingShader, DebugRayGenName, (uint)width, (uint)height, 1, targetCamera);
            }

            debugMaterial.SetTexture(RTDebugTextureProperty, debugTexture);
            debugMaterial.SetVector(RTDebugTextureSizeProperty, new Vector4(width, height, 0, 0));
            debugMaterial.SetVector(RTDebugProjectionProperty, projParams);
            debugMaterial.SetMatrix(RTDebugCameraToWorldProperty, cameraToWorld);
            debugMaterial.SetVector(RTDebugCameraPosProperty, camPosParam);
            debugMaterial.SetInt(RTDebugModeProperty, (int)EffectiveDebugMode);
            debugMaterial.SetTexture(RTGIEnvironmentProperty, environment ? (Texture)giEnvironment : Texture2D.blackTexture);
            bool cube = environment && environmentCube != null;
            debugMaterial.SetFloat(RTDebugHasEnvironmentProperty, environment ? (cube ? 2f : 1f) : 0f);
            if (cube) debugMaterial.SetTexture(RTDebugEnvironmentCubeProperty, environmentCube);
            debugMaterial.SetFloat(RTDebugEnvironmentCubeScaleProperty, environmentCubeScale);
            debugMaterial.SetVector(RTShadowLightDirProperty, lightDir);

            if (!pickOnly)
                debugCommandBuffer.Blit(null, BuiltinRenderTextureType.CameraTarget, debugMaterial, 0);

            // The debug texture's w is the TLAS instance index + 1 of the hit (native backend)
            if ((PickRequested || pickingShadow) && NativeMode)
            {
                ShadowPick shadowPick = pickingShadow ? BeginShadowPick(lightDir, camPos) : null;
                PickRequested = PickShadowRequested = pickingShadow = false;
                // From the camera, as the traced ray (ViewportPointToRay starts on the near plane)
                Ray ray = targetCamera.ViewportPointToRay(new Vector3((width / 2 + 0.5f) / width, (height / 2 + 0.5f) / height, 0f));
                ray.origin = targetCamera.transform.position;
                debugCommandBuffer.RequestAsyncReadback(debugTexture, 0, width / 2, 1, height / 2, 1, 0, 1,
                                                        r => OnPickReadback(r, shadowPick, ray));
            }

            if (pickOnly) return;
            LatestDebugMaterial = debugMaterial;
            LatestDebugFrame = Time.frameCount;
        }

        void OnDestroy()
        {
            surfaceLayers.Release();
            if (rayCommandBuffer == null) return; // destroyed in Start (unsupported)

            ShadowMaskInjector.Deactivate();

            if (targetCamera != null)
            {
                if (rayBufferAttached) targetCamera.RemoveCommandBuffer(rayCameraEvent, rayCommandBuffer);
                if (forwardFadeAttached) targetCamera.RemoveCommandBuffer(ForwardFadeCameraEvent, forwardFadeCommandBuffer);
                targetCamera.RemoveCommandBuffer(DebugCameraEvent, debugCommandBuffer);
                targetCamera.RemoveCommandBuffer(GIResetCameraEvent, giResetCommandBuffer);
                targetCamera.RemoveCommandBuffer(GlassCameraEvent, glassCommandBuffer);
                targetCamera.RemoveCommandBuffer(WaterCameraEvent, waterCommandBuffer);
            }

            rayCommandBuffer.Release();
            debugCommandBuffer.Release();
            forwardFadeCommandBuffer.Release();
            giResetCommandBuffer.Release();
            glassCommandBuffer.Release();
            waterCommandBuffer.Release();
            rayCommandBuffer = null;

            if (nativeView >= 0)
            {
                NativePlugin.FreeView(nativeView);
                nativeView = -1;
                NativeScene.RemoveUser();
            }
            else
            {
                RaytracingScene.RemoveUser();
            }

            if (--activeComponents == 0)
            {
                ShadowMaskInjector.Release();
                Utils.ReleaseRenderTexture(ref ivaCoverage);
            }

            Utils.ReleaseRenderTexture(ref inputTexture);
            Utils.ReleaseRenderTexture(ref shadowMask);
            Utils.ReleaseRenderTexture(ref guideTexture);
            Utils.ReleaseRenderTexture(ref albedoTexture);
            Utils.ReleaseRenderTexture(ref specularTexture);
            Utils.ReleaseRenderTexture(ref debugTexture);
            Utils.ReleaseRenderTexture(ref giTexture);
            Utils.ReleaseRenderTexture(ref reflectionTexture);
            Utils.ReleaseRenderTexture(ref reflectionEnvironment);
            Utils.ReleaseRenderTexture(ref giEnvironment);
            Utils.ReleaseRenderTexture(ref glassPositions);
            Utils.ReleaseRenderTexture(ref glassNormals);
            Utils.ReleaseRenderTexture(ref glassDepth);
            Utils.ReleaseRenderTexture(ref glassOutput);
            if (glassInputsMaterial != null) Destroy(glassInputsMaterial);
            if (glassCompositeMaterial != null) Destroy(glassCompositeMaterial);

            if (debugMaterial != null) Destroy(debugMaterial);
            if (giMaterial != null) Destroy(giMaterial);
            Shader.SetGlobalInt(UseRTGIProperty, 0);
            Shader.SetGlobalInt(UseRTReflectionsProperty, 0);
            if (inputsMaterial != null) Destroy(inputsMaterial);
        }
    }
}
