// KSPRaytracingNative: ray traced shadows with NVRHI on the D3D12 device of the bridge (Bridge/Bridge.h), which owns
// the device next to Unity's D3D11 device and the interop between both (shared textures, shared fence). This file only
// uses the bridge's C interface, so the bridge can move into its own DLL / mod. See docs/D3D12Interop.md.
//
// Render-thread work goes through CommandBuffer.IssuePluginEvent, which only needs a function pointer from this DLL
// (KSPRT_GetRenderEventFunc).

// Same D3D12 headers as NVRHI (Microsoft DirectX-Headers), before the Windows SDK's D3D11/DXGI headers
#include <directx/d3d12.h>
#include <directx/d3dx12.h>
#include <directx/d3d12sdklayers.h>
#include <d3d11_4.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <psapi.h>

#include "Bridge/Bridge.h"
#include "Upscale/Upscaling.h"
#include "Denoiser/Denoiser.h"
#include "BlueNoise.h"
#include "OceanSurface.h"

#include <nvrhi/nvrhi.h>
#include <nvrhi/d3d12.h>

#include <algorithm>
#include <tuple>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <fstream>
#include <array>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// Compiled by dxc at build time
#include "ShadowRays.h"  // g_ShadowRaysCS
#include "WorldDebugRays.h" // g_WorldDebugRaysCS
#include "IndirectRaysDiffuse.h"        // g_IndirectRaysDiffuseCS (IndirectRays.hlsl, DIFFUSE)
#include "IndirectRaysDiffuseDebug.h"   // g_IndirectRaysDiffuseDebugCS (DIFFUSE, DEBUG)
#include "IndirectRaysSpecular.h"       // g_IndirectRaysSpecularCS (SPECULAR)
#include "IndirectRaysSpecularDebug.h"  // g_IndirectRaysSpecularDebugCS (SPECULAR, DEBUG)
#include "IndirectRaysMirror.h"         // g_IndirectRaysMirrorCS (MIRROR: the glass)
#include "IndirectTraceDiffuse.h"       // g_IndirectTraceDiffuseCS (DIFFUSE, PASS_TRACE: the split pipeline)
#include "IndirectShadeDiffuse.h"       // g_IndirectShadeDiffuseCS (DIFFUSE, PASS_SHADE)
#include "IndirectTraceSpecular.h"      // g_IndirectTraceSpecularCS (SPECULAR, PASS_TRACE)
#include "IndirectShadeSpecular.h"      // g_IndirectShadeSpecularCS (SPECULAR, PASS_SHADE)
#include "IndirectScreenDiffuse.h"      // g_IndirectScreenDiffuseCS (DIFFUSE, PASS_SCREEN: the screen space trace)
#include "IndirectScreenSpecular.h"     // g_IndirectScreenSpecularCS (SPECULAR, PASS_SCREEN)
#include "IndirectArgs.h"               // g_IndirectArgsCS (PASS_ARGS: the trace pass's indirect dispatch)
#include "Skinning.h"   // g_SkinningCS
#include "Guides.h"     // g_GuidesCS
#include "SigmaResolve.h" // g_SigmaResolveCS
#include "GIResolveDiffuse.h"   // g_GIResolveDiffuseCS (GIResolve.hlsl, DIFFUSE)
#include "GIResolveSpecular.h"  // g_GIResolveSpecularCS (SPECULAR)
#include "GIDownsample.h" // g_GIDownsampleCS
#include "GIUpsample.h"   // g_GIUpsampleCS
#include "NrdValidation.h" // g_NrdValidationCS

using Microsoft::WRL::ComPtr;

#define KSPRT_EXPORT extern "C" __declspec(dllexport)

namespace
{
    // ----------------------------------------------------------------------------------------------------------------
    // Log, drained by C# (KSPRT_PopLog) into KSP.log

    std::mutex g_logMutex;
    std::deque<std::string> g_log;

    void Log(const std::string& text)
    {
        std::lock_guard<std::mutex> lock(g_logMutex);
        if (g_log.size() < 1000) g_log.push_back(text);
    }

    struct MessageCallback : public nvrhi::IMessageCallback
    {
        void message(nvrhi::MessageSeverity severity, const char* messageText) override
        {
            static const char* names[] = { "info", "warning", "error", "fatal" };
            Log(std::string("NVRHI ") + names[static_cast<int>(severity) & 3] + ": " + messageText);
        }
    } g_messageCallback;

    // ----------------------------------------------------------------------------------------------------------------
    // Devices: the bridge's (not owned, valid while g_bridgeAcquired), NVRHI on top

    ID3D11Device5* g_d3d11Device = nullptr;
    ID3D11DeviceContext4* g_d3d11Context = nullptr; // Unity's immediate context, only used on the render thread
    ID3D12Device5* g_d3d12Device = nullptr;
    bool g_bridgeAcquired = false;
    nvrhi::DeviceHandle g_device;
    nvrhi::CommandListHandle g_commandList;

    std::string g_status = "not initialized";

    bool g_deviceLostLogged = false;
    std::atomic<bool> g_skinnedRefit { true }; // false: skinned BLASes are fully rebuilt every frame (diagnostics)

    // ----------------------------------------------------------------------------------------------------------------
    // A texture shared with D3D11 by the bridge, mirroring one of Unity's textures, with its NVRHI handle. Released
    // back to the bridge, which destroys it once the GPU is done with it.
    struct SharedTextureRelease
    {
        void operator()(KSPD3D12_SharedTexture* texture) const { KSPD3D12_ReleaseSharedTexture(texture); }
    };

    struct SharedTexture
    {
        std::unique_ptr<KSPD3D12_SharedTexture, SharedTextureRelease> shared;
        nvrhi::TextureHandle texture;
        UINT width = 0, height = 0;

        explicit operator bool() const { return texture != nullptr; }
    };

    std::atomic<float> g_time { 0.0f };
    std::atomic<uint64_t> g_frameCount { 0 }; // main thread frames (KSPRT_SetTime)


    // ----------------------------------------------------------------------------------------------------------------
    // Camera views (one per Unity camera): Unity's ray origins (ARGBFloat) in, shadow mask (R8) out, the other passes
    // (RTGI, reflections, glass, debug views) in the same render event

    // Keep in sync with ShadowRays.hlsl
    struct ShadowConstants
    {
        float lightDir[3];
        float maxDistance;
        uint32_t width;
        uint32_t height;
        float cosSunRadius; // 1 = hard shadows
        uint32_t samples;
        uint32_t frame;
        uint32_t flags; // ShadowRays.hlsl Flag*
        uint32_t rayMask; // the view's instance mask (KSPRT_SetViewRayMask)
        uint32_t padding;
    };

    struct CameraView
    {
        SharedTexture input, mask;
        SharedTexture guide; // denoiser guides (normals), optional
        nvrhi::TextureHandle penumbra; // SIGMA input written by the shadow rays (R16F), always there for the bindings
        nvrhi::BindingSetHandle bindings;

        // NRD inputs made by Guides.hlsl (with the guide texture): view depth, packed normals, motion
        nvrhi::TextureHandle viewZ, normalRoughness, motion;
        nvrhi::BindingSetHandle guideBindings;
        uint32_t guideBoundVersion = 0;

        // SIGMA: its output (R8, also its history), the camera of the previous denoised frame
        nvrhi::TextureHandle sigmaOutput;
        nvrhi::BindingSetHandle resolveBindings;
        uint32_t sigmaFrame = 0;
        bool sigmaHistory = false, sigmaFailed = false;
        int historyResetLogs = 0;
        uint64_t lastFrame = 0; // g_frameCount when it last ran: a gap (the debug window's bypass) restarts the histories
        uint64_t rayReconstructionFrame = 0; // when it last ran for a ray reconstruction (undenoised, its guides ready)
        bool rayReconstructionRays = false;  // with reflection rays
        float sigmaPrevViewToClip[16] = {}, sigmaPrevWorldToView[16] = {};
        float prevViewProj[16] = {};
        bool hasPrev = false;
        uint32_t boundVersion = 0; // g_bindingsVersion of the bindings (TLAS, geometry infos, pools)
    };

    // Textures and parameters set from C# (main thread), picked up on the render thread
    struct CameraViewRequest
    {
        ID3D11Texture2D* input = nullptr; // referenced until adopted
        ID3D11Texture2D* mask = nullptr;
        ID3D11Texture2D* guide = nullptr;
        bool pending = false;
        float lightDir[3] = { 0, 1, 0 };
        float maxDistance = 10000.0f;
        float sunRadius = 0.0f; // apparent angular radius, radians
        int samples = 1;
        int stabilizedFrames = -1; // SIGMA's stabilized frames for this view (lower while shadows slide), -1: the setting
        uint64_t instancesGeneration = 0; // the frame's instance list (KSPRT_CommitViewFrame), 0: the latest

        // Camera of the frame (main thread, every frame), for the denoiser guides
        bool hasCamera = false;
        float projection[4] = {};   // P[0][0], P[1][1], P[0][2], P[1][2]
        float cameraPos[4] = {};    // xyz + near plane
        float cameraToWorld[12] = {}; // 3x3 rotation, rows padded to float4
        float viewProj[16] = {};    // projection * world to camera (GL convention), row major

        // Scatterer's ocean of the frame (Ocean.hlsli, KSPRT_SetViewOcean): center xyz, radius w (0: none); color rgb
        float ocean[4] = {};
        float oceanColor[4] = {};

        // The instances its rays see (KSPRT_SetViewRayMask)
        uint32_t rayMask = 0x7F; // SceneRayMask
    };

    // Keep in sync with Guides.hlsl
    struct GuideConstants
    {
        float projection[4];
        float cameraPos[4];
        float cameraToWorld[12];
        float prevViewProj[16];
        float lightDir[3];
        uint32_t debugMode;
        uint32_t width, height, hasPrev, rayMask;
    };

    // World debug view, per shadow view: primary rays from the camera into the scene, written to Unity's ARGBFloat
    // texture in the format KSPRaytracing/WorldDebug.shader displays
    struct DebugConstants
    {
        // Keep in sync with WorldDebugRays.hlsl (its rows of 16 bytes)
        float projection[4];
        float cameraPos[4];
        float cameraToWorld[12]; // 3 rows, xyz used
        float lightDir[3];
        float maxDistance;
        float shadowMaxDistance;
        uint32_t mode;
        uint32_t width;
        uint32_t height;
        uint32_t lightCount; // GI lights (KSPRT_SetGILights), set at the event
        uint32_t rayMask;    // the view's instance mask for its shadow and light rays (its camera rays see everything)
        uint32_t padding[2]; // HLSL's packing: a float4 starts a 16 byte row
        float ocean[4];      // Ocean.hlsli, set at the event
        float oceanColor[4];
        float sunColor[4];   // w: 1 with an environment, set at the event
    };

    struct DebugView
    {
        SharedTexture output;
        SharedTexture environment; // the GI's or the reflections' (Lit mode), may be missing
        nvrhi::BindingSetHandle bindings;
        uint32_t boundVersion = 0;
    };

    struct DebugViewRequest
    {
        ID3D11Texture2D* output = nullptr; // referenced until adopted
        ID3D11Texture2D* environment = nullptr;
        bool pending = false;
        bool enabled = false;              // traced at the view's shadow events while true
        DebugConstants constants = {};
    };

    // GI debug view, per shadow view: one diffuse bounce from the G-buffer (IndirectRays.hlsl) into Unity's ARGBHalf
    // texture, displayed by KSPRaytracing/GIDebug. Misses sample the environment, Unity's lat-long ARGBHalf texture.
    // Keep in sync with IndirectRays.hlsl
    struct GIConstants
    {
        float lightDir[3];
        float maxDistance;
        float sunColor[3];
        float shadowMaxDistance;
        uint32_t width;
        uint32_t height;
        uint32_t frame;
        uint32_t mode; // RaytracingCamera.GIDebugMode
        uint32_t flags; // IndirectRays.hlsl Flag*
        uint32_t lightCount; // point and spot lights in the light buffer (KSPRT_SetGILights)
        uint32_t scale;      // render pixels per traced pixel, per axis (KSPRT_SetGIScale)
        uint32_t rayMask;    // the view's instance mask, set at the event
        float cameraPos[3];  // world space, set at the event (reflections' view direction)
        float missAmbient;   // added to the misses (KSPRT_SetMissAmbient; the RTGI and reflections, not the glass)
        float ocean[4];      // Ocean.hlsli: the body's center (world), the sea level radius (0: no ocean), set at the event
        float oceanColor[4];
        float viewProj[16];  // the camera's, row major (the screen trace)
        float ssMaxDistance; // the screen trace (KSPRT_SetScreenTrace), PASS_TRACE only
        uint32_t ssSteps;
        float ssThickness;
        uint32_t ssFlags;    // IndirectRays.hlsl Ss*, 0: off
        uint32_t checkerboard; // IndirectRays.hlsl's checkerboard: 0 off, 1 | (the first column's parity on even rows) << 1
        uint32_t padding3[3];
    };

    // GIResolve.hlsl
    struct GIResolveConstants
    {
        uint32_t width, height;       // render resolution (the GI output)
        uint32_t lowWidth, lowHeight; // trace resolution
        uint32_t sh;                  // 0 radiance, 1 SH (diffuse or specular, as the permutation)
        uint32_t scale;
        uint32_t reblur;              // 1: ReBLUR's outputs, 0: ReLAX's
        uint32_t specularResolve;     // the reflections' SH: 0 NRD_SG_ResolveSpecular, 1 ResolveSpecularSG's SG warp, 2 its ASG warp (KSPRT_SetSpecularResolve)
        float cameraPos[3];           // world space (specular SH's view direction)
        float specularStrength;       // ResolveSpecularSG's: 0 none, 1 whole (KSPRT_SetSpecularResolve)
    };

    // GIDownsample.hlsl and GIUpsample.hlsl
    struct GIScaleConstants
    {
        uint32_t width, height;       // render resolution
        uint32_t lowWidth, lowHeight; // trace resolution
        uint32_t scale;
        uint32_t padding[3];
    };

    struct GIView
    {
        bool reflection = false; // the reflections' view (GIViewSlot), else the diffuse GI's
        SharedTexture output, environment;
        nvrhi::BindingSetHandle bindings;
        uint32_t boundVersion = 0;
        bool loggedNoGuide = false;

        // Trace resolution (EnsureGITargets): the render resolution divided by scale, rounded up. Below the render
        // resolution the rays and ReLAX write low (the GI at the trace resolution), GIUpsample.hlsl the output, and
        // ReLAX gets its guides at the trace resolution (GIDownsample.hlsl).
        uint32_t scale = 0; // of the targets below, 0: not made yet
        uint32_t traceWidth = 0, traceHeight = 0;
        nvrhi::TextureHandle low, lowViewZ, lowNormalRoughness, lowMotion;
        nvrhi::BindingSetHandle downsampleBindings, upsampleBindings;

        // ReLAX (RGBA16F, the trace resolution): inputs written by IndirectRays.hlsl, outputs (also its history) read by
        // GIResolve.hlsl. Always there for the bindings.
        nvrhi::TextureHandle relaxIn0, relaxIn1, relaxOut0, relaxOut1;
        nvrhi::BindingSetHandle resolveBindings;
        nvrhi::TextureHandle validation; // NRD's overlay (RGBA8, the trace resolution), made when first shown
        // The split pipeline's hit record (IndirectRays.hlsl HitA to HitC, the trace resolution), made while it's on
        nvrhi::TextureHandle hitA, hitB, hitC;
        // The screen trace's queue of rays to ray trace (uint2 per traced pixel), its count, the trace pass's indirect
        // dispatch arguments: made with the hit record
        nvrhi::BufferHandle queue, counter, args;
        nvrhi::BindingSetHandle splitBindings; // bindings plus the hit record (g_giSplitLayout), made with bindings
        uint32_t boundMaterialVersion = 0;      // the screen material's (ScreenMaterialView::version) in splitBindings
        nvrhi::BindingSetHandle validationBindings;
        uint32_t relaxFrame = 0;
        int relaxMode = 0;         // of the history, 0: none
        uint64_t lastViewEvent = 0; // the view's shadow event it last ran in: a gap (turned off meanwhile) restarts the history
        bool relaxFailed = false;
        bool checkerboard = false;      // this frame's rays (KSPRT_SetGICheckerboard), NRD's checkerboardMode
        bool relaxCheckerboard = false; // of the history
        float relaxPrevViewToClip[16] = {}, relaxPrevWorldToView[16] = {};
    };

    struct GIViewRequest
    {
        ID3D11Texture2D* output = nullptr;      // referenced until adopted
        ID3D11Texture2D* environment = nullptr; // referenced until adopted
        bool pending = false;
        bool enabled = false;
        GIConstants constants = {};
    };

    constexpr int MaxViews = 8;
    CameraView g_cameraViews[MaxViews];
    // Camera of the frame per shadow view (render thread copy of CameraViewRequest's)
    struct FrameCamera
    {
        bool valid = false;
        float projection[4], cameraPos[4], cameraToWorld[12], viewProj[16];
        float ocean[4] = {}, oceanColor[4] = {};
        uint32_t rayMask = 0x7F; // SceneRayMask
        int stabilizedFrames = -1;
    };
    FrameCamera g_frameCameras[MaxViews];
    DebugView g_debugViews[MaxViews];
    DebugViewRequest g_debugRequests[MaxViews];
    // RTGI and RT reflections, the same rays (IndirectRays.hlsl) from the same pixels: the diffuse GI of shadow view i
    // at i, its reflections at MaxViews + i (GIViewSlot)
    constexpr int GIViewSlots = 2 * MaxViews;
    GIView g_giViews[GIViewSlots];
    GIViewRequest g_giRequests[GIViewSlots];
    int GIViewSlot(int view, bool reflection) { return view + (reflection ? MaxViews : 0); }
    std::string GIViewName(int slot)
    {
        return (slot >= MaxViews ? "Reflection view " : "GI view ") + std::to_string(slot % MaxViews);
    }
    CameraViewRequest g_viewRequests[MaxViews];
    std::mutex g_viewMutex;

    // Glass mirror reflections of a shadow view (IndirectRays.hlsl, MIRROR): the glass isn't in the G-buffer (transparent),
    // Unity draws its own small G-buffer of it (positions: world, w = 1 on glass; normals facing the camera, w > 0), one
    // exact mirror ray per pixel at the render resolution, no denoiser. Output: Unity's ARGBHalf, the positions' size.
    struct GlassView
    {
        SharedTexture output, environment, positions, normals;
        nvrhi::BindingSetHandle bindings;
        uint32_t boundVersion = 0;
        uint32_t scale = 1; // G-buffer pixels per traced pixel, per axis (RaytracingCamera.GlassResolution)
    };

    struct GlassViewRequest
    {
        ID3D11Texture2D* output = nullptr; // each referenced until adopted
        ID3D11Texture2D* environment = nullptr;
        ID3D11Texture2D* positions = nullptr;
        ID3D11Texture2D* normals = nullptr;
        bool pending = false;
        bool enabled = false;
        GIConstants constants = {};

        void Release()
        {
            for (ID3D11Texture2D** texture : { &output, &environment, &positions, &normals })
            {
                if (*texture) (*texture)->Release();
                *texture = nullptr;
            }
        }
    };

    GlassView g_glassViews[MaxViews];
    GlassViewRequest g_glassRequests[MaxViews];
    float g_glassLightDir[MaxViews][3] = {}; // render thread: the view's last shadow event's, for its glass event
    float g_glassCosSunRadius[MaxViews] = {};

    // The water of a glass view (Scatterer's ocean, drawn and traced on its own before the glass: GlassWater):
    // - the sun's shadows on it (ShadowRays.hlsl from its surface) into Unity's R8 mask, for OceanShade.hlsl;
    // - its normals kept for DLSS Ray Reconstruction's guides, the glass drawn over them after
    struct WaterView
    {
        SharedTexture mask;
        nvrhi::TextureHandle penumbra; // not used: for the bindings
        nvrhi::BindingSetHandle bindings;
        uint32_t boundVersion = 0;
        nvrhi::ITexture* boundPositions = nullptr;
        nvrhi::TextureHandle normals;
        bool normalsReady = false; // since the view's last shadow event
        bool reflected = false;    // with them: the water's mirrors were traced
    };

    struct WaterViewRequest
    {
        ID3D11Texture2D* mask = nullptr; // referenced until adopted
        bool pending = false;
        uint32_t samples = 1;
    };

    WaterView g_waterViews[MaxViews];
    WaterViewRequest g_waterRequests[MaxViews];
    // A glass event's data: the view's index, and these
    constexpr intptr_t GlassWater = 0x100, GlassWaterShadows = 0x200, GlassNoMirrors = 0x400;

    // Parameters and camera of each frame, snapshot by KSPRT_CommitViewFrame on the main thread: the render event
    // names its slot, so the render thread uses the frame it's drawing even when the main thread is already a frame
    // ahead (Unity's multithreaded rendering; the IVA camera, drawn last, got the next frame's camera: flickering motion)
    constexpr int ViewFrameSlots = 8;
    uint64_t g_frameInstancesWanted = 0; // render thread: the instance generation of the shadow event being run

    CameraViewRequest g_viewFrames[MaxViews][ViewFrameSlots];
    int g_viewFrameNext[MaxViews] = {};

    nvrhi::ShaderHandle g_shadowShader;
    nvrhi::BindingLayoutHandle g_shadowLayout;
    nvrhi::ComputePipelineHandle g_shadowPipeline;

    nvrhi::ShaderHandle g_debugShader;
    nvrhi::BindingLayoutHandle g_debugLayout;
    nvrhi::ComputePipelineHandle g_debugPipeline;
    // IndirectRays.hlsl's permutations (GIVariant): DIFFUSE (the RTGI) or SPECULAR (the reflections), with or without
    // DEBUG (the GI debug views), MIRROR (the glass), and the split pipeline's trace and shade passes; one layout for all
    enum GIVariant { GIDiffuse = 0, GIDiffuseDebug = 1, GISpecular = 2, GISpecularDebug = 3, GIMirror = 4,
                     GITraceDiffuse = 5, GIShadeDiffuse = 6, GITraceSpecular = 7, GIShadeSpecular = 8,
                     GIScreenDiffuse = 9, GIScreenSpecular = 10, GIArgs = 11, GIVariants = 12 };
    GIVariant GIVariantOf(bool reflection, bool debug) { return static_cast<GIVariant>((reflection ? 2 : 0) + (debug ? 1 : 0)); }
    GIVariant GITraceVariant(bool reflection) { return reflection ? GITraceSpecular : GITraceDiffuse; }
    GIVariant GIShadeVariant(bool reflection) { return reflection ? GIShadeSpecular : GIShadeDiffuse; }
    GIVariant GIScreenVariant(bool reflection) { return reflection ? GIScreenSpecular : GIScreenDiffuse; }
    // The RTGI and reflections as two dispatches (trace, then shade the hits) instead of one (KSPRT_SetSplitIndirect):
    // bit 0 the RTGI, bit 1 the reflections. The GI debug views stay on the single pass.
    std::atomic<uint32_t> g_splitIndirect { 3 };
    // Checkerboard rays (KSPRT_SetGICheckerboard): bit 0 the RTGI, bit 1 the reflections. Half the pixels traced each
    // frame, alternating, NRD (checkerboardMode BLACK) fills in the others. Denoised only.
    std::atomic<uint32_t> g_giCheckerboard { 0 };
    // The split passes' layout: g_giLayout's plus the hit record (u3 to u5) and the screen material (t9, t10)
    nvrhi::BindingLayoutHandle g_giSplitLayout;

    // Screen space trace before the ray tracing in the split trace pass (KSPRT_SetScreenTrace), the RTGI's and the
    // reflections'
    struct ScreenTraceSettings
    {
        bool enabled = true;
        bool emission = true; // a short ray at the hits for their emission
        uint32_t steps = 24;
        float maxDistance = 100.0f;
        float thickness = 0.02f;
    };
    ScreenTraceSettings g_screenTrace[2];
    std::mutex g_screenTraceMutex;

    // The G-buffer's albedo (GBuffer0) and specular (GBuffer1) of a shadow view, for the screen trace's hits
    // (KSPRT_SetScreenMaterial): none (a forward camera) turns the screen trace off for the view
    struct ScreenMaterialView
    {
        SharedTexture albedo, specular;
        uint32_t version = 1; // changes with the textures (rebinds)
    };
    struct ScreenMaterialRequest
    {
        ID3D11Texture2D* albedo = nullptr; // referenced until adopted
        ID3D11Texture2D* specular = nullptr;
        bool pending = false;
    };
    ScreenMaterialView g_screenMaterials[MaxViews];
    ScreenMaterialRequest g_screenMaterialRequests[MaxViews];
    bool IsSplitVariant(int variant) { return variant >= GITraceDiffuse; }
    constexpr uint32_t GIModeScreenTrace = 10; // IndirectRays.hlsl ModeScreenTrace: the split passes' diagnostic
    nvrhi::ShaderHandle g_giShader[GIVariants];
    nvrhi::BindingLayoutHandle g_giLayout;
    nvrhi::ComputePipelineHandle g_giPipeline[GIVariants];
    // GIResolve.hlsl's permutations: [0] DIFFUSE, [1] SPECULAR
    nvrhi::ShaderHandle g_giResolveShader[2];
    nvrhi::BindingLayoutHandle g_giResolveLayout;
    nvrhi::ComputePipelineHandle g_giResolvePipeline[2];

    // RTGI and RT reflections below the render resolution: render pixels per traced pixel, per axis (1 full, 2 a quarter
    // of the rays, ...), each its own
    std::atomic<int> g_giScale { 2 };
    std::atomic<int> g_reflectionScale { 1 };
    constexpr int MaxGIScale = 8;
    nvrhi::ShaderHandle g_giDownsampleShader, g_giUpsampleShader;
    nvrhi::BindingLayoutHandle g_giDownsampleLayout, g_giUpsampleLayout;
    nvrhi::ComputePipelineHandle g_giDownsamplePipeline, g_giUpsamplePipeline;

    // GI denoiser (debug window): 0 off, Denoiser::GIRelax, Denoiser::GIRelaxSh, and its tuning
    struct GIDenoiserSettings
    {
        int mode = Denoiser::GIRelax;
        uint32_t maxAccumulatedFrameNum = 30;
        float prepassBlurRadius = 30.0f;
        bool antilag = false; // KSPRT_SetRelaxAntilag
    };
    GIDenoiserSettings g_giDenoiser;
    GIDenoiserSettings g_reflectionDenoiser; // RT reflections: mode 0 off, else ReLAX specular (KSPRT_SetReflectionDenoiser)
    std::atomic<bool> g_giSpecular { true }; // specular highlights at the GI hits (KSPRT_SetGISpecular)
    std::atomic<bool> g_eonDiffuse { true }; // EON diffuse at the rays' hits, else Lambert (KSPRT_SetEonDiffuse)
    std::atomic<float> g_missAmbient { 0.0f }; // grey added to the RTGI's and reflections' misses (KSPRT_SetMissAmbient)
    std::atomic<uint32_t> g_specularResolve { 0 }; // GIResolve.hlsl's reflections SH resolve (KSPRT_SetSpecularResolve)
    std::atomic<float> g_specularStrength { 1.0f }; // its SG resolve's strength

    // NRD's validation overlay (KSPRT_SetNrdValidation): 0 off, 1 the RTGI's ReLAX, 2 the reflections'
    std::atomic<int> g_nrdValidation { 0 };
    nvrhi::ShaderHandle g_validationShader;
    nvrhi::BindingLayoutHandle g_validationLayout;
    nvrhi::ComputePipelineHandle g_validationPipeline;
    std::mutex g_giDenoiserMutex;

    // Point and spot lights lighting the GI hits (IndirectRays.hlsl GILight, 3 float4 each), the latest set from C#
    constexpr uint32_t MaxGILights = 128; // Lights.hlsli MaxLights, GILights.Max
    constexpr uint32_t GILightFloats = 12;
    nvrhi::BufferHandle g_giLightBuffer;
    std::vector<float> g_giLightData; // main thread -> render thread, under the mutex
    bool g_giLightsChanged = false;
    uint32_t g_giLightCount = 0;      // render thread: in the buffer
    std::mutex g_giLightMutex;

    // ----------------------------------------------------------------------------------------------------------------
    // M3 scene: one BLAS per Unity mesh, read from Unity's own GPU buffers (works for non-readable meshes too), and a
    // TLAS rebuilt from the instance list C# sends every frame

    enum PositionFormat { PositionFloat32 = 0, PositionFloat16 = 1 };

    // Vertex attributes read back for the vertex data (KSPRT_RegisterMesh), their component counts and formats
    enum VertexAttribute { AttributeUv = 0, AttributeNormal = 1, AttributeColor = 2, AttributeUv1 = 3, AttributeCount = 4 };
    constexpr int AttributeComponents[AttributeCount] = { 2, 3, 4, 2 };
    const char* const AttributeNames[AttributeCount] = { "UV", "normal", "color", "UV1" };
    enum AttributeFormat { FormatNone = 0, FormatFloat32 = 1, FormatFloat16 = 2, FormatUNorm8 = 3 };

    struct MeshRequest
    {
        int id = 0;
        ComPtr<ID3D11Buffer> vertexBuffer, indexBuffer; // Unity's (position stream / index buffer)
        int vertexCount = 0, stride = 0, positionOffset = 0, positionFormat = PositionFloat32;
        bool index32 = false;
        std::vector<int> submeshes; // index start, index count, base vertex per submesh

        // Vertex data (meshes used with alpha cut materials, every mesh with RTGI): UVs, normals and colors per triangle
        // corner in the vertex data pool, from their streams (each may be missing: zero UVs, face normals, white)
        bool vertexData = false;
        struct Attribute
        {
            ComPtr<ID3D11Buffer> buffer; // the stream's, may be the position stream or another attribute's
            int stride = 0, offset = 0, format = FormatNone;
        };
        Attribute attributes[AttributeCount];

        // Mesh.bounds (center, extents) when registered: the positions read back must match them. Unity uploads a
        // modified mesh lazily, so a copy issued before the upload reads the buffer's previous content (PQS reuses
        // terrain quad meshes from a pool: the previous tile's shape). Read back again until it matches.
        bool hasBounds = false;
        float bounds[6] = {};
        int attempts = 0;
    };

    constexpr int MaxReadbackAttempts = 8;
    int g_staleReadbacks = 0, g_staleWarnings = 0;

    // Unity's buffers copied to staging buffers, read back once the GPU got there (Map with DO_NOT_WAIT, no stall)
    struct MeshReadback
    {
        MeshRequest request; // Unity's buffers kept until the content is accepted (see MeshRequest::bounds)
        ComPtr<ID3D11Buffer> vertexStaging, indexStaging;
        std::vector<ComPtr<ID3D11Buffer>> streamStaging; // attribute streams other than the positions', one per buffer
        int attributeStream[AttributeCount] = { -1, -1, -1, -1 }; // -1: none, 0: the position stream, n: streamStaging[n - 1]
    };

    // Positions (float3) and 32 bit indices of a mesh read back, waiting for its BLAS build, and its vertex data when
    // requested: UVs (half2) and normals (oct16), each empty when the mesh has none
    struct MeshGeometry
    {
        int id = 0;
        std::vector<float> positions;
        std::vector<uint32_t> indices;
        bool vertexData = false;
        std::vector<uint32_t> uvs;     // R16G16_FLOAT per vertex
        std::vector<uint32_t> uvs1;    // R16G16_FLOAT per vertex, only when requested (materials with a mask on UV1)
        std::vector<uint16_t> normals; // octahedral, 2 x snorm8 per vertex (EncodeOct16)
        std::vector<uint16_t> colors;  // RGB565 per vertex
        struct Range { uint32_t indexStart, indexCount, baseVertex, submesh; };
        std::vector<Range> ranges;
        uint32_t vertexCount = 0;
    };

    // Keep in sync with NativeScene.Instance (C#)
    struct InstanceData
    {
        float transform[12]; // 3x4 row major, object to world
        int meshId;
        uint32_t mask;
        int32_t materialSet; // alpha cut materials of the renderer, -1 = opaque
        int32_t key;         // stable across frames (renderer, scatter group): previous transforms for motion vectors
        float emissive[4];   // RTGI: the emitted color of its MaterialInstanceEmissive submeshes (rgb)
    };

    // ----------------------------------------------------------------------------------------------------------------
    // Alpha testing and materials (see AlphaTest.hlsli, Materials.hlsli): textures read back from Unity, material sets per renderer, and the indices
    // and UVs of alpha cut meshes in two shared pools

    // Keep in sync with NativeScene.MaterialEntry (C#)
    struct MaterialEntry
    {
        int32_t textureId;        // alpha test texture, < 0: opaque submesh
        float cutoff;
        float st[4];              // _MainTex_ST (both textures)
        int32_t albedoTextureId;  // _MainTex, < 0: none (color only)
        float color[4];           // _Color
        uint32_t flags;           // MaterialFlags
        int32_t albedo2TextureId; // MaterialBlend: the second texture, < 0: none (color2 only)
        int32_t maskTextureId;    // MaterialBlend: lerp(first, second, mask.r), < 0: none (the first only)
        float st2[4], color2[4], maskSt[4];
        int32_t specularTextureId, emissiveTextureId; // < 0: none (the colors alone)
        float specularSt[4], emissiveSt[4];
        float specular[4];        // rgb: specular color (MaterialMetallic: r = metallic), a: smoothness
        float emissive[4];        // rgb: emitted color, times the emissive texture
    };

    // Keep in sync with Materials.hlsli and NativeScene.MaterialFlags
    enum MaterialFlags : uint32_t
    {
        MaterialVertexColor = 1, MaterialBlend = 2, MaterialFirstObjectXZ = 4,
        MaterialSpecularInAlbedoAlpha = 8, MaterialMetallic = 16, MaterialSmoothnessInSpecularAlpha = 32,
        MaterialInstanceEmissive = 64, // emission times the instance's color (InstanceData.emissive)
        MaterialParallaxTerrain = 128, // Parallax's terrain (Surface.hlsli): its textures, the planet in InstanceData.emissive
        MaterialParallaxInfluence = 256, // Parallax's KSC ground: MaterialBlend's first texture mixed by its influence map
        MaterialTerrainTint = 512,       // albedo times the instance's color (Parallax's scatters' terrain color)
    };

    struct TextureRequest
    {
        int id;
        ComPtr<ID3D11Texture2D> texture;
    };

    struct TextureReadback
    {
        int id;
        ComPtr<ID3D11Texture2D> staging; // the chain from the first mip read back (512 px at most) to 1x1
        nvrhi::Format format;
        UINT width, height, mips;
        bool compressed;
    };

    // A texture read back, mip by mip (format UNKNOWN: not usable, a placeholder without slot)
    struct TextureData
    {
        int id;
        nvrhi::Format format;
        UINT width, height;
        std::vector<UINT> rowPitches;
        std::vector<std::vector<uint8_t>> mips;
    };

    struct NativeTexture
    {
        nvrhi::TextureHandle texture;
        uint32_t slot = ~0u;
        uint64_t bytes = 0;
    };

    // Keep in sync with GeometryInfo in GeometryData.hlsli
    struct GeometryInfo
    {
        uint32_t dataStart;  // vertex data of the geometry's first triangle (dataLayout's stride each), ~0 = none
        uint32_t alphaSlot;  // alpha test texture, ~0 = opaque
        float cutoff;
        uint32_t albedoSlot; // ~0 = none (color only)
        float st[4];
        float color[4];
        uint32_t flags;      // MaterialFlags
        uint32_t albedo2Slot, maskSlot;
        uint32_t dataLayout; // the mesh's vertex data layout (see StoreVertexData)
        float st2[4], color2[4], maskSt[4];
        float uvDensity[2];  // UV0 and UV1 units per object space meter (texture levels from the rays' footprint)
        uint32_t specularSlot, emissiveSlot; // ~0 = none
        float specularSt[4], emissiveSt[4];
        float specular[4], emissive[4];
    };
    static_assert(sizeof(GeometryInfo) % 16 == 0, "GeometryInfo: 16 byte multiple");
    static_assert(offsetof(DebugConstants, ocean) % 16 == 0, "DebugConstants: HLSL starts a float4 on a 16 byte row");
    static_assert(offsetof(GIConstants, ocean) % 16 == 0, "GIConstants: HLSL starts a float4 on a 16 byte row");

    // Vertex data layout of a mesh (see StoreVertexData): stride per triangle in uints (low 8 bits), and which
    // attributes it has (VertexHas* << 8). Keep in sync with GeometryData.hlsli.
    enum VertexDataLayout : uint32_t { VertexHasUv0 = 1, VertexHasUv1 = 2, VertexHasColors = 4, VertexHasMotion = 8 };

    // First fit allocator of element ranges, for the pools
    struct RangeAllocator
    {
        std::map<uint32_t, uint32_t> freeRanges; // offset -> count
        uint32_t capacity = 0;

        bool Allocate(uint32_t count, uint32_t& offset)
        {
            for (auto it = freeRanges.begin(); it != freeRanges.end(); ++it)
            {
                if (it->second < count) continue;
                offset = it->first;
                uint32_t remaining = it->second - count;
                freeRanges.erase(it);
                if (remaining > 0) freeRanges[offset + count] = remaining;
                return true;
            }
            return false;
        }

        void Free(uint32_t offset, uint32_t count)
        {
            if (count == 0) return;
            auto next = freeRanges.lower_bound(offset);
            if (next != freeRanges.end() && offset + count == next->first)
            {
                count += next->second;
                next = freeRanges.erase(next);
            }
            if (next != freeRanges.begin())
            {
                auto previous = std::prev(next);
                if (previous->first + previous->second == offset)
                {
                    previous->second += count;
                    return;
                }
            }
            freeRanges[offset] = count;
        }

        void Grow(uint32_t newCapacity)
        {
            Free(capacity, newCapacity - capacity);
            capacity = newCapacity;
        }
    };

    struct GeometryPool
    {
        const char* name;
        uint32_t elementSize;
        nvrhi::Format format; // typed views
        nvrhi::BufferHandle buffer;
        RangeAllocator allocator;
    };

    // M4 skinned meshes: bind pose, bone weights and indices once per mesh (from C#, CPU data), one posed vertex
    // buffer and BLAS per renderer, skinned on the GPU and refit every frame from the bone matrices C# sends
    struct SkinnedMeshData
    {
        int id = 0;
        std::vector<float> positions;     // float3 per vertex
        std::vector<uint32_t> boneIndices; // 4 per vertex
        std::vector<float> boneWeights;    // 4 per vertex
        std::vector<uint32_t> indices;     // absolute (base vertex applied), all submeshes
        uint32_t vertexCount = 0;

        // Vertex data (see StoreVertexData), each may be empty: bind pose normals (float3, face normals computed
        // without), UVs (half2), colors (RGB565), and the submeshes' ranges of indices (one BLAS geometry each)
        std::vector<float> normals;
        std::vector<uint32_t> uvs, uvs1;
        std::vector<uint16_t> colors;
        std::vector<MeshGeometry::Range> ranges;
    };

    struct SkinnedMesh
    {
        nvrhi::BufferHandle bindPositions, boneIndices, boneWeights, indices, bindNormals;
        uint32_t vertexCount = 0, indexCount = 0;
        MeshGeometry geometry; // bind pose vertex data (CPU), each instance's slice of the pool starts from it
    };

    struct SkinnedInstanceRequest
    {
        int id, meshId, boneCount;
    };

    struct SkinnedInstance
    {
        int meshId = 0;
        uint32_t boneCount = 0;
        nvrhi::BufferHandle bones, posed;
        nvrhi::BufferHandle prevBones; // the previous pose's: per corner motion in its vertex data (Guides.hlsl)
        bool hasPose = false;
        nvrhi::BindingSetHandle bindings;
        nvrhi::IBuffer* bindingsPool = nullptr; // the vertex data pool the bindings were made with (it grows)
        nvrhi::rt::AccelStructHandle blas;
        uint32_t refits = 0;
        bool built = false;
    };

    // Keep in sync with Skinning.hlsl
    struct SkinningConstants
    {
        uint32_t vertexCount;
        uint32_t boneCount;
        uint32_t triangleCount; // 0: no vertex data
        uint32_t dataStart;     // the instance's slice of the vertex data pool
        uint32_t stride;        // uints per triangle
        uint32_t normalsOffset; // first uint of the normals in a triangle
        uint32_t motionOffset;  // first uint of the corners' motion in a triangle, 0: none
        uint32_t padding;
    };

    constexpr uint32_t SkinnedRebuildInterval = 60; // refits between full rebuilds, refits degrade the BVH quality

    // Set from C# (main thread)
    std::mutex g_sceneMutex;
    std::vector<SkinnedMeshData> g_skinnedMeshRequests;
    std::vector<SkinnedInstanceRequest> g_skinnedInstanceRequests;
    std::unordered_map<int, std::vector<float>> g_poses; // latest bone matrices (3x4 each) per skinned instance
    std::vector<MeshRequest> g_meshRequests;
    std::vector<MeshRequest> g_meshRetries; // render thread: readbacks of stale content, again next frame

    // Meshes registered again (changed in place: terrain edges, Parallax's subdivided quads...): new id -> the id it
    // replaces, whose BLAS instances use until the new one is built, then released. g_sceneMutex for the requests.
    std::vector<std::pair<int, int>> g_meshFallbackRequests;
    std::unordered_map<int, int> g_meshFallbacks; // render thread
    std::vector<int> g_meshReleases;
    std::vector<InstanceData> g_instances;
    uint64_t g_instancesGeneration = 0;
    // The last instance lists by generation: a shadow event builds the list of its own frame (KSPRT_CommitViewFrame),
    // not one the main thread already sent for the next frame (IVA camera, drawn last: a frame of motion off)
    constexpr size_t InstanceHistory = 6;
    std::deque<std::pair<uint64_t, std::vector<InstanceData>>> g_instanceHistory;

    // Render thread only
    std::vector<SkinnedMeshData> g_pendingSkinnedMeshes;
    std::vector<SkinnedInstanceRequest> g_pendingSkinnedInstances;
    std::unordered_map<int, SkinnedMesh> g_skinnedMeshes;
    std::unordered_map<int, SkinnedInstance> g_skinnedInstances;
    std::unordered_map<int, std::vector<float>> g_framePoses;
    nvrhi::ShaderHandle g_skinningShader;
    nvrhi::BindingLayoutHandle g_skinningLayout;
    nvrhi::ComputePipelineHandle g_skinningPipeline;
    std::vector<MeshReadback> g_readbacks;

    // ----------------------------------------------------------------------------------------------------------------
    // Parallax Continued scatter groups (see NativeScene.Parallax.cs): a per quad buffer of Parallax's PositionData,
    // read back once into instance matrices relative to the quad, expanded at every TLAS build with the quad's transform

    // Keep in sync with Parallax's PositionData (32 bytes)
    struct ParallaxPositionData
    {
        float localPos[3];
        float localScale[3];
        float rotation; // degrees, about the up axis
        uint32_t index; // first index of the quad triangle the instance stands on
    };

    struct ScatterGroupRequest
    {
        int id = 0, count = 0, stride = 0, meshId = 0, materialSet = -1;
        ComPtr<ID3D11Buffer> buffer;
        float scale = 1.0f;
        float normal[3] = { 0, 1, 0 };   // planet normal in the quad's rotated space, unless aligned to the terrain
        std::vector<float> vertices;    // Parallax's source mesh, for scatters aligned to the terrain (read back)
        std::vector<int> triangles;
        ComPtr<ID3D11Buffer> vertexBuffer, indexBuffer; // its GPU buffers until read back
        int vertexCount = 0, indexCount = 0;
        float cullDistance = 0.0f;      // ground clutter: instances farther from the camera are left out, 0 = none
        bool worldAligned = false;      // older Parallax: orientation built in world space (see ScatterLocalMatrix)
        float quadRotation[9] = {};     // then: the quad's rotation (row major) when registered
    };

    struct ScatterReadback
    {
        ScatterGroupRequest request;
        ComPtr<ID3D11Buffer> staging;
        ComPtr<ID3D11Buffer> vertexStaging, indexStaging; // source mesh of aligned scatters, null otherwise
    };

    // Staging copy of the first bytes of a buffer, null on failure
    ComPtr<ID3D11Buffer> CopyToStaging(ID3D11Buffer* source, UINT bytes)
    {
        D3D11_BUFFER_DESC desc = {};
        source->GetDesc(&desc);
        bytes = std::min(bytes, desc.ByteWidth);
        if (bytes == 0) return nullptr;

        D3D11_BUFFER_DESC stagingDesc = {};
        stagingDesc.ByteWidth = bytes;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        ComPtr<ID3D11Buffer> staging;
        if (FAILED(g_d3d11Device->CreateBuffer(&stagingDesc, nullptr, &staging)))
            return nullptr;

        D3D11_BOX box = { 0, 0, 0, bytes, 1, 1 };
        g_d3d11Context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, source, 0, &box);
        return staging;
    }

    struct ScatterGroup
    {
        int meshId = 0, materialSet = -1;
        std::vector<float> locals; // 3x4 row major per instance, quad relative
        std::vector<float> scales; // largest axis scale per instance, for the size filter
        float cullDistance = 0.0f; // ground clutter, see ScatterGroupRequest
    };

    // Ground clutter instances in the TLAS at most (trees come first in the instance list), and the camera position its
    // instances are culled around (g_sceneMutex)
    std::atomic<int> g_clutterLimit { 100000 };
    std::atomic<float> g_clutterDistance { 200.0f }; // live, groups registered with a cull distance are clutter

    // Terrain is one sided for shadow rays (they cull back faces, every other instance disables culling): Parallax
    // displaces the terrain it draws, rays from below our flat quads would otherwise hit their underside
    constexpr uint32_t TerrainMask = 1u << 0; // RaytracingScene.MaskTerrain
    // Above the instance mask (8 bits) and the category in InstanceID (24 bits): one sided for shadow rays like
    // terrain (closed building shells, NativeScene.OneSidedFlag)
    constexpr uint32_t OneSidedFlag = 1u << 24;
    // Water (RaytracingScene.MaskWater): never opaque, semi transparent in the rays (PassesWater in AlphaTest.hlsli)
    constexpr uint32_t WaterMask = 1u << 7;

    // Helpers (parts' depth masks, layers over parts: NativeScene.HelperMask): alone on the last bit of the instance masks,
    // the rays only see them when they look for them. The water, whose bit that is in the category, shares MaskOther's.
    // Keep in sync with Helpers.hlsli
    constexpr uint32_t HelperMask = (1u << 8) | (1u << 10);
    constexpr uint32_t OtherMask = 1u << 5; // RaytracingScene.MaskOther
    constexpr uint32_t SceneRayMask = 0x7F, HelperRayMask = 0x80;

    uint32_t InstanceMaskOf(uint32_t mask)
    {
        if (mask & HelperMask) return HelperRayMask;
        return (mask & SceneRayMask) | (mask & WaterMask ? OtherMask : 0);
    }

    nvrhi::rt::InstanceFlags InstanceFlagsFor(uint32_t mask, bool alphaTested)
    {
        nvrhi::rt::InstanceFlags flags = alphaTested || (mask & WaterMask) ? nvrhi::rt::InstanceFlags::None : nvrhi::rt::InstanceFlags::ForceOpaque;
        if (!(mask & (TerrainMask | OneSidedFlag)))
            flags = flags | nvrhi::rt::InstanceFlags::TriangleCullDisable;
        return flags;
    }
    float g_cameraPosition[3] = {};
    uint32_t g_tlasClutterInstances = 0;

    // Scatter instances smaller than this (mesh diameter times their scale, meters) are left out: Parallax's grass and
    // flowers are millions of instances (a TLAS of them needed 2.4 GB of build scratch memory)
    std::atomic<float> g_scatterMinSize { 1.0f };

    // Hard limit of the TLAS, whatever the scatters add: keeps its memory and build scratch bounded
    constexpr size_t MaxTlasInstances = 262144;
    uint32_t g_tlasDroppedInstances = 0;

    std::vector<ScatterGroupRequest> g_scatterRequests; // g_sceneMutex
    std::vector<ScatterReadback> g_scatterReadbacks;
    std::unordered_map<int, ScatterGroup> g_scatterGroups;
    uint32_t g_tlasScatterInstances = 0;

    // Alpha testing state (render thread unless noted)
    std::vector<TextureRequest> g_textureRequests;                                // g_sceneMutex
    std::vector<std::pair<int, std::vector<MaterialEntry>>> g_materialSetRequests; // g_sceneMutex

    std::vector<TextureReadback> g_textureReadbacks;
    std::unordered_map<int, NativeTexture> g_textures;
    std::unordered_map<int, std::vector<MaterialEntry>> g_materialSets;
    std::vector<nvrhi::ITexture*> g_newTextures; // need ShaderResource before this frame's rays

    constexpr uint32_t TextureTableCapacity = 16384;
    nvrhi::BindingLayoutHandle g_bindlessLayout;
    nvrhi::DescriptorTableHandle g_textureTable;
    nvrhi::SamplerHandle g_alphaSampler;
    uint32_t g_textureSlotNext = 0;
    std::vector<uint32_t> g_freeTextureSlots;

    GeometryPool g_vertexDataPool = { "vertex data pool", 4, nvrhi::Format::R32_UINT, nullptr, {} };

    // Geometry infos per (mesh, material set) used by instances, rebuilt from scratch when anything they reference goes.
    // The first one is the "no data" info, of the instances without (InstanceContributionToHitGroupIndex 0).
    struct GeometryBase { uint32_t base; bool alphaTested; };
    std::unordered_map<uint64_t, GeometryBase> g_geometryBases;
    std::vector<GeometryInfo> g_geometryInfos;
    bool g_geometryDirty = true;
    nvrhi::BufferHandle g_geometryBuffer;
    size_t g_geometryCapacity = 0;
    bool g_forceTlasRebuild = false; // alpha data changed with an unchanged instance list

    // Bumped when a buffer in the ray binding sets is replaced (TLAS, geometry infos, pools): binding sets recreated
    uint32_t g_bindingsVersion = 1;

    // Released scene resources (BLASes, skinned buffers, replaced TLASes), destroyed once the GPU is done with every
    // command list that may still use them. NVRHI keeps a TLAS's BLASes alive only until the TLAS is rebuilt on the
    // CPU, while the GPU may still be tracing the previous frame's TLAS: a BLAS released meanwhile was freed under it
    // (GPU page fault, device removed, seen with heavy GPU load).
    struct RetiredResources
    {
        uint64_t fenceValue; // the shared fence reaches it once the GPU finished the work submitted before the release
        std::vector<nvrhi::RefCountPtr<nvrhi::IResource>> resources;
        std::vector<uint32_t> textureSlots;                              // back to the free list
        std::vector<std::tuple<GeometryPool*, uint32_t, uint32_t>> ranges; // pool slices back to their allocator
    };
    std::deque<RetiredResources> g_retired;
    size_t g_retiredCount = 0;

    RetiredResources& RetireEntry()
    {
        // Every command list submitted so far signals the bridge fence at most at its current value; the one being recorded now
        // signals at most 2 above it (D3D11 then D3D12)
        uint64_t value = KSPD3D12_GetFenceValue() + 2;
        if (g_retired.empty() || g_retired.back().fenceValue != value)
            g_retired.push_back({ value, {}, {}, {} });
        return g_retired.back();
    }

    void Retire(nvrhi::IResource* resource)
    {
        if (!resource) return;
        RetireEntry().resources.emplace_back(resource);
        g_retiredCount++;
    }

    void RetireTextureSlot(uint32_t slot)
    {
        if (slot != ~0u) RetireEntry().textureSlots.push_back(slot);
    }

    void RetireRange(GeometryPool& pool, uint32_t offset, uint32_t count)
    {
        if (count > 0) RetireEntry().ranges.emplace_back(&pool, offset, count);
    }

    void CollectRetired()
    {
        if (g_retired.empty() || !g_bridgeAcquired) return;

        uint64_t completed = KSPD3D12_GetCompletedFenceValue();
        while (!g_retired.empty() && g_retired.front().fenceValue <= completed)
        {
            RetiredResources& retired = g_retired.front();
            g_retiredCount -= retired.resources.size();
            for (uint32_t slot : retired.textureSlots)
                g_freeTextureSlots.push_back(slot);
            for (auto& range : retired.ranges)
                std::get<0>(range)->allocator.Free(std::get<1>(range), std::get<2>(range));
            g_retired.pop_front();
        }
    }
    struct NativeMesh
    {
        nvrhi::rt::AccelStructHandle blas;
        uint64_t geometryBytes = 0, blasBytes = 0;
        float radius = 0.0f; // largest vertex distance from the mesh origin, for the scatter size filter

        // Its slice of the vertex data pool (count 0 without), each BLAS geometry's start in it, and their ranges
        uint32_t dataOffset = 0, dataCount = 0;
        std::vector<uint32_t> rangeData;
        std::vector<std::array<float, 2>> rangeUvDensity; // UV0 and UV1 per meter, per BLAS geometry
        std::vector<MeshGeometry::Range> ranges;
        uint32_t dataLayout = 0; // stride | VertexHas* << 8
        bool hasUvs = false;     // alpha testing needs them
    };
    std::unordered_map<int, NativeMesh> g_meshes;
    // Skinned instances' vertex data (by instance id): their own slice of the pool, normals skinned every pose
    std::unordered_map<int, NativeMesh> g_skinnedVertexData;
    std::vector<InstanceData> g_frameInstances;

    // Motion vectors: every TLAS instance's previous object to world transform (3x4 row major, the previous frame's
    // world), uploaded with each TLAS build; transforms by instance key of the last build
    std::vector<float> g_prevTransformData;
    std::unordered_map<int32_t, std::array<float, 12>> g_lastTransforms, g_lastTransformsBuilding;
    // The previous transforms of the instance list built (the list before it): a rebuild of the same list (new BLASes,
    // alpha data) for another view of the frame keeps them, not the list's own transforms (no motion at all: the
    // denoisers lost their history on everything moving, the IVA after each scan). g_prevStill: the rebuild is for a
    // view that already had this list, a later frame where nothing moved.
    std::unordered_map<int32_t, std::array<float, 12>> g_generationPrevTransforms;
    bool g_prevStill = false;
    nvrhi::BufferHandle g_prevTransformBuffer;
    size_t g_prevTransformCapacity = 0;
    bool g_prevTransformsStill = false; // uploaded as "no motion" since the last build

    // RTGI: every TLAS instance's emitted color (float4, InstanceData.emissive), uploaded with each TLAS build
    std::vector<float> g_instanceEmissiveData;
    nvrhi::BufferHandle g_instanceEmissiveBuffer;
    size_t g_instanceEmissiveCapacity = 0;

    nvrhi::ShaderHandle g_guidesShader;
    nvrhi::BindingLayoutHandle g_guidesLayout;
    nvrhi::ComputePipelineHandle g_guidesPipeline;
    nvrhi::BufferHandle g_guidesConstants;
    std::atomic<int> g_guideDebugMode { 0 };
    std::atomic<bool> g_sigma { false }; // shadow rays in SIGMA mode (one ray, closest hit, penumbra), see ShadowRays.hlsl

    // SIGMA tuning (debug window), see Denoiser::Frame
    struct SigmaTuning
    {
        float planeDistanceSensitivity = 0.02f;
        uint32_t maxStabilizedFrameNum = 7;
        float disocclusionThreshold = 0.01f;
        float splitScreen = 0.0f;
    };
    std::mutex g_sigmaTuningMutex;
    SigmaTuning g_sigmaTuning;

    // Blue noise tile sampling the sun's disc (ShadowRays.hlsl), uploaded at the first shadow event
    constexpr int BlueNoiseSize = 64;
    nvrhi::TextureHandle g_blueNoise;
    std::vector<float> g_blueNoiseData; // RG, until uploaded

    nvrhi::ShaderHandle g_resolveShader;
    nvrhi::BindingLayoutHandle g_resolveLayout;
    nvrhi::ComputePipelineHandle g_resolvePipeline;
    constexpr int GuideDebugPenumbra = 5;  // the guide debug view shown by the shadow rays themselves
    std::vector<nvrhi::rt::InstanceDesc> g_instanceDescs;
    nvrhi::rt::AccelStructHandle g_tlas;
    size_t g_tlasCapacity = 0;
    uint64_t g_tlasGeneration = ~0ull;
    uint32_t g_tlasViewsUsed = 0; // shadow views that used the current build: a view using it again had a frame without movement
    uint32_t g_tlasInstances = 0, g_tlasMissingBlas = 0, g_tlasBuilds = 0;

    // Pick tool: index in the instance list C# sent of every TLAS instance, for the last TLAS build
    std::vector<int32_t> g_tlasInputs, g_tlasInputsBuilding;
    uint64_t g_tlasInputsGeneration = 0;
    std::mutex g_tlasInputsMutex;
    uint64_t g_blasBytes = 0;

    // ----------------------------------------------------------------------------------------------------------------
    // Stats for the debug window: GPU time per stage from timer queries (read back a few frames later), per frame
    // counters, scene sizes and memory. Published once per frame (KSPRT_SetTime marks frames), read with KSPRT_GetStats.

    enum GpuSection { GpuTotal, GpuMeshBuilds, GpuSkinning, GpuTlas, GpuShadows, GpuDebug, GpuDenoise, GpuGI, GpuGIDenoise, GpuGIUpsample, GpuReflections, GpuReflectionsDenoise, GpuReflectionsUpsample, GpuGlass,
                      GpuGITrace, GpuGIShade, GpuReflectionsTrace, GpuReflectionsShade, // split passes (GpuGI, GpuReflections: the single pass)
                      GpuGIScreen, GpuReflectionsScreen, // the screen trace (with its indirect arguments) before the split trace
                      GpuSectionCount };

    // Keep in sync with NativePlugin.Stats (C#)
    struct NativeStats
    {
        float gpuMs[GpuSectionCount];
        int32_t staticMeshes, skinnedMeshes, skinnedInstances, tlasInstances, missingInstances, pendingReadbacks;
        int32_t blasBuilds, refits, rebuilds, posed; // last frame
        int64_t staticGeometryBytes, staticBlasBytes, skinnedBytes, tlasBytes, textureBytes;
        int64_t uploadBytes, scratchBytes; // NVRHI's chunk pools (upload: CPU visible, scratch: AS builds)
        int64_t processCommitBytes;        // the whole process (KSP), committed memory
    };

    int64_t ProcessCommitBytes()
    {
        PROCESS_MEMORY_COUNTERS_EX counters = {};
        counters.cb = sizeof(counters);
        if (!K32GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&counters), sizeof(counters)))
            return 0;
        return static_cast<int64_t>(counters.PrivateUsage);
    }

    // One set of timer queries per command list, a few in flight
    struct TimerSet
    {
        nvrhi::TimerQueryHandle queries[GpuSectionCount];
        bool used[GpuSectionCount] = {};
        bool pending = false;
        float frame = -1.0f;
    };

    constexpr int TimerSetCount = 8;
    TimerSet g_timerSets[TimerSetCount];
    int g_timerNext = 0;
    TimerSet* g_currentTimers = nullptr; // set being recorded, null when untimed

    float g_gpuAccum[GpuSectionCount] = {}; // completed sets of g_gpuAccumFrame
    float g_gpuAccumFrame = -1.0f;
    float g_gpuPublished[GpuSectionCount] = {};

    float g_statsFrame = -1.0f;
    int32_t g_frameBlasBuilds = 0, g_frameRefits = 0, g_frameRebuilds = 0, g_framePosed = 0;

    std::mutex g_statsMutex;
    NativeStats g_stats = {};

    // Defined with the stats code below, used by the scene builds
    void BeginSection(GpuSection section);
    void EndSection(GpuSection section);
    uint64_t AccelStructBytes(nvrhi::rt::IAccelStruct* as);

    enum RenderEvent
    {
        RenderEvent_View = 2, // IssuePluginEventAndData, data = view index
        RenderEvent_Shutdown = 3, // releases everything, D3D12 device included, after the work already queued
        RenderEvent_ReloadShaders = 4, // shaders read again from PluginData/Shaders/*.cso
        RenderEvent_Glass = 5, // IssuePluginEventAndData, data = view index: its glass mirrors (after its shadows)
        RenderEvent_Upscale = 6, // the upscale (Upscaling.h), after the 3D cameras
        RenderEvent_PrepareUpscaler = 7, // KSPRT_PrepareUpscaler's loaded in the background
        RenderEvent_OceanSurface = 8, // IssuePluginEventAndData, data = KSPRT_CommitOceanSurface's
    };

    // ----------------------------------------------------------------------------------------------------------------

    std::string Hex(HRESULT hr)
    {
        char buffer[16];
        snprintf(buffer, sizeof(buffer), "0x%08X", static_cast<unsigned>(hr));
        return buffer;
    }

    const char* RaytracingTierName(D3D12_RAYTRACING_TIER tier)
    {
        switch (tier)
        {
        case D3D12_RAYTRACING_TIER_NOT_SUPPORTED: return "not supported";
        case D3D12_RAYTRACING_TIER_1_0: return "1.0";
        case D3D12_RAYTRACING_TIER_1_1: return "1.1";
        default: return "1.2+";
        }
    }

    // Returns true when the D3D12 device is gone (the bridge logs the DRED report)
    bool CheckDeviceLost()
    {
        if (!KSPD3D12_IsDeviceLost()) return false;

        if (!g_deviceLostLogged)
        {
            g_deviceLostLogged = true;
            Log("ray tracing stopped (D3D12 device lost)");
        }
        return true;
    }

    void ReleaseScene()
    {
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            g_meshRequests.clear();
            g_meshRetries.clear();
            g_meshFallbackRequests.clear();
            g_meshFallbacks.clear();
            g_meshReleases.clear();
            g_instances.clear();
            g_instanceHistory.clear();
            g_skinnedMeshRequests.clear();
            g_skinnedInstanceRequests.clear();
            g_poses.clear();
            g_textureRequests.clear();
            g_materialSetRequests.clear();
            g_scatterRequests.clear();
        }

        g_scatterReadbacks.clear();
        g_scatterGroups.clear();

        g_textureReadbacks.clear();
        g_textures.clear();
        g_materialSets.clear();
        g_newTextures.clear();
        g_textureSlotNext = 0;
        g_freeTextureSlots.clear();
        g_vertexDataPool.buffer = nullptr;
        g_vertexDataPool.allocator = RangeAllocator();
        g_geometryBases.clear();
        g_geometryInfos.clear();
        g_geometryDirty = true;
        g_geometryBuffer = nullptr;
        g_geometryCapacity = 0;
        g_bindingsVersion++;

        g_pendingSkinnedMeshes.clear();
        g_pendingSkinnedInstances.clear();
        g_skinnedMeshes.clear();
        g_skinnedInstances.clear();
        g_skinnedVertexData.clear();
        g_framePoses.clear();
        g_readbacks.clear();
        g_meshes.clear();
        g_frameInstances.clear();
        g_instanceDescs.clear();
        g_prevTransformData.clear();
        g_lastTransforms.clear();
        g_generationPrevTransforms.clear();
        g_prevTransformBuffer = nullptr;
        g_prevTransformCapacity = 0;
        g_instanceEmissiveData.clear();
        g_instanceEmissiveBuffer = nullptr;
        g_instanceEmissiveCapacity = 0;
        g_tlas = nullptr;
        g_tlasCapacity = 0;
        g_tlasGeneration = ~0ull;
        g_blasBytes = 0;
        g_retired.clear();
        g_retiredCount = 0;
    }

    void ReleaseCameraViews()
    {
        std::lock_guard<std::mutex> lock(g_viewMutex);
        for (int i = 0; i < MaxViews; i++)
        {
            g_cameraViews[i] = CameraView();
            if (g_viewRequests[i].input) g_viewRequests[i].input->Release();
            if (g_viewRequests[i].mask) g_viewRequests[i].mask->Release();
            if (g_viewRequests[i].guide) g_viewRequests[i].guide->Release();
            g_viewRequests[i] = CameraViewRequest();

            g_debugViews[i] = DebugView();
            if (g_debugRequests[i].output) g_debugRequests[i].output->Release();
            if (g_debugRequests[i].environment) g_debugRequests[i].environment->Release();
            g_debugRequests[i] = DebugViewRequest();

            for (int slot : { GIViewSlot(i, false), GIViewSlot(i, true) })
            {
                g_giViews[slot] = GIView();
                if (g_giRequests[slot].output) g_giRequests[slot].output->Release();
                if (g_giRequests[slot].environment) g_giRequests[slot].environment->Release();
                g_giRequests[slot] = GIViewRequest();
            }

            g_glassViews[i] = GlassView();
            g_glassRequests[i].Release();
            g_glassRequests[i] = GlassViewRequest();
            g_waterViews[i] = WaterView();
            if (g_waterRequests[i].mask) g_waterRequests[i].mask->Release();
            g_waterRequests[i] = WaterViewRequest();

            g_screenMaterials[i] = ScreenMaterialView();
            if (g_screenMaterialRequests[i].albedo) g_screenMaterialRequests[i].albedo->Release();
            if (g_screenMaterialRequests[i].specular) g_screenMaterialRequests[i].specular->Release();
            g_screenMaterialRequests[i] = ScreenMaterialRequest();
        }
    }

    void ReleaseAll()
    {
        if (g_device)
            g_device->waitForIdle();

        Upscaling::Release();
        OceanSurface::Release();
        ReleaseCameraViews();
        ReleaseScene();
        g_shadowPipeline = nullptr;
        for (TimerSet& set : g_timerSets) set = TimerSet();
        g_currentTimers = nullptr;
        g_debugPipeline = nullptr;
        for (auto& pipeline : g_giPipeline) pipeline = nullptr;
        g_giLayout = nullptr;
        g_giSplitLayout = nullptr;
        for (auto& shader : g_giShader) shader = nullptr;
        for (auto& pipeline : g_giResolvePipeline) pipeline = nullptr;
        g_giDownsamplePipeline = nullptr;
        g_giDownsampleLayout = nullptr;
        g_giDownsampleShader = nullptr;
        g_giUpsamplePipeline = nullptr;
        g_giUpsampleLayout = nullptr;
        g_giUpsampleShader = nullptr;
        g_validationPipeline = nullptr; // NRD's validation overlay: kept, the next device's creation freed it with the old device gone
        g_validationLayout = nullptr;
        g_validationShader = nullptr;
        g_giResolveLayout = nullptr;
        for (auto& shader : g_giResolveShader) shader = nullptr;
        g_giLightBuffer = nullptr;
        g_giLightCount = 0;
        {
            std::lock_guard<std::mutex> lock(g_giLightMutex);
            g_giLightsChanged = !g_giLightData.empty(); // uploaded again to the next device
        }
        g_debugLayout = nullptr;
        g_debugShader = nullptr;
        g_skinningPipeline = nullptr;
        g_skinningLayout = nullptr;
        g_skinningShader = nullptr;
        g_blueNoise = nullptr;
        g_blueNoiseData.clear();
        g_resolvePipeline = nullptr;
        g_resolveLayout = nullptr;
        g_resolveShader = nullptr;
        g_guidesPipeline = nullptr;
        g_guidesLayout = nullptr;
        g_guidesShader = nullptr;
        g_guidesConstants = nullptr;
        g_textureTable = nullptr;
        g_bindlessLayout = nullptr;
        g_alphaSampler = nullptr;
        g_shadowLayout = nullptr;
        g_shadowShader = nullptr;
        Denoiser::Destroy(); // before the device and queue go
        g_commandList = nullptr;
        g_device = nullptr;
        g_d3d12Device = nullptr;
        g_d3d11Context = nullptr;
        g_d3d11Device = nullptr;
        g_deviceLostLogged = false;

        // Last: the bridge waits for its queue and destroys the shared textures released above
        if (g_bridgeAcquired)
        {
            g_bridgeAcquired = false;
            KSPD3D12_Shutdown();
        }
    }

    bool Fail(const std::string& message)
    {
        g_status = "failed: " + message;
        ReleaseAll();
        return false;
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Shaders: PluginData/Shaders/<name>.cso next to this DLL when present (the build copies them there, and they can be
    // rebuilt and reloaded while KSP runs), the copy embedded in the DLL otherwise

    std::string ShaderDirectory()
    {
        HMODULE module = nullptr;
        wchar_t path[MAX_PATH] = {};
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                reinterpret_cast<LPCWSTR>(&ShaderDirectory), &module) ||
            GetModuleFileNameW(module, path, MAX_PATH) == 0)
            return std::string();

        std::wstring directory(path);
        size_t slash = directory.find_last_of(L"\\/");
        directory = (slash == std::wstring::npos ? std::wstring() : directory.substr(0, slash + 1)) + L"Shaders\\";

        char narrow[MAX_PATH * 2] = {};
        WideCharToMultiByte(CP_UTF8, 0, directory.c_str(), -1, narrow, sizeof(narrow), nullptr, nullptr);
        return narrow;
    }

    // source: "file" or "embedded", for the log
    nvrhi::ShaderHandle LoadShader(const char* name, const void* embedded, size_t embeddedSize, std::string& source)
    {
        std::vector<char> bytes;
        std::ifstream file(ShaderDirectory() + name + ".cso", std::ios::binary);
        if (file)
            bytes.assign(std::istreambuf_iterator<char>(file), std::istreambuf_iterator<char>());

        nvrhi::ShaderDesc desc = nvrhi::ShaderDesc().setShaderType(nvrhi::ShaderType::Compute).setDebugName(name);
        if (!bytes.empty())
        {
            if (nvrhi::ShaderHandle shader = g_device->createShader(desc, bytes.data(), bytes.size()))
            {
                source = "file";
                return shader;
            }
            Log(std::string("shaders: ") + name + ".cso rejected, embedded copy used");
        }

        source = "embedded";
        return g_device->createShader(desc, embedded, embeddedSize);
    }

    nvrhi::ShaderHandle LoadShader(const char* name, const void* embedded, size_t embeddedSize)
    {
        std::string source;
        return LoadShader(name, embedded, embeddedSize, source);
    }

    bool CreateShadowPipeline()
    {
        g_shadowShader = LoadShader("ShadowRays", g_ShadowRaysCS, sizeof(g_ShadowRaysCS));

        // Alpha testing: textures in a bindless table (space1), sampled with one wrapping bilinear sampler
        g_bindlessLayout = g_device->createBindlessLayout(nvrhi::BindlessLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .setMaxCapacity(TextureTableCapacity)
            .addRegisterSpace(nvrhi::BindingLayoutItem::Texture_SRV(1)));
        if (!g_bindlessLayout) return false;

        g_textureTable = g_device->createDescriptorTable(g_bindlessLayout);
        if (!g_textureTable) return false;
        g_device->resizeDescriptorTable(g_textureTable, TextureTableCapacity, false); // never resized again

        g_alphaSampler = g_device->createSampler(nvrhi::SamplerDesc()
            .setAllFilters(true)
            .setAllAddressModes(nvrhi::SamplerAddressMode::Wrap));
        if (!g_alphaSampler) return false;

        g_shadowLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(4))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(5))
            .addItem(nvrhi::BindingLayoutItem::Sampler(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(ShadowConstants))));

        // Two independent channels
        {
            auto start = std::chrono::steady_clock::now();
            std::vector<float> x = BlueNoise::Generate(BlueNoiseSize, 0x1234567u), y = BlueNoise::Generate(BlueNoiseSize, 0x89ABCDEu);
            g_blueNoiseData.resize(static_cast<size_t>(BlueNoiseSize) * BlueNoiseSize * 2);
            for (size_t i = 0; i < x.size(); i++)
            {
                g_blueNoiseData[i * 2] = x[i];
                g_blueNoiseData[i * 2 + 1] = y[i];
            }
            g_blueNoise = g_device->createTexture(nvrhi::TextureDesc()
                .setWidth(BlueNoiseSize).setHeight(BlueNoiseSize).setFormat(nvrhi::Format::RG32_FLOAT)
                .setInitialState(nvrhi::ResourceStates::ShaderResource).setKeepInitialState(true)
                .setDebugName("blue noise"));
            if (!g_blueNoise) return false;
            Log("blue noise " + std::to_string(BlueNoiseSize) + "x" + std::to_string(BlueNoiseSize) + " generated in " +
                std::to_string(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - start).count()) + " ms");
        }

        g_shadowPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_shadowShader)
            .addBindingLayout(g_shadowLayout)
            .addBindingLayout(g_bindlessLayout));

        if (!g_shadowShader || !g_shadowLayout || !g_shadowPipeline)
            return false;

        g_debugShader = LoadShader("WorldDebugRays", g_WorldDebugRaysCS, sizeof(g_WorldDebugRaysCS));

        g_debugLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(6))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(7))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(8))
            .addItem(nvrhi::BindingLayoutItem::Sampler(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(DebugConstants))));

        g_debugPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_debugShader)
            .addBindingLayout(g_debugLayout)
            .addBindingLayout(g_bindlessLayout));

        if (!g_debugShader || !g_debugLayout || !g_debugPipeline)
            return false;

        // GI debug view (IndirectRays.hlsl): the surface bindings of the debug view, plus the guide, blue noise and
        // environment textures
        g_giShader[GIDiffuse] = LoadShader("IndirectRaysDiffuse", g_IndirectRaysDiffuseCS, sizeof(g_IndirectRaysDiffuseCS));
        g_giShader[GIDiffuseDebug] = LoadShader("IndirectRaysDiffuseDebug", g_IndirectRaysDiffuseDebugCS, sizeof(g_IndirectRaysDiffuseDebugCS));
        g_giShader[GISpecular] = LoadShader("IndirectRaysSpecular", g_IndirectRaysSpecularCS, sizeof(g_IndirectRaysSpecularCS));
        g_giShader[GISpecularDebug] = LoadShader("IndirectRaysSpecularDebug", g_IndirectRaysSpecularDebugCS, sizeof(g_IndirectRaysSpecularDebugCS));
        g_giShader[GIMirror] = LoadShader("IndirectRaysMirror", g_IndirectRaysMirrorCS, sizeof(g_IndirectRaysMirrorCS));
        g_giShader[GITraceDiffuse] = LoadShader("IndirectTraceDiffuse", g_IndirectTraceDiffuseCS, sizeof(g_IndirectTraceDiffuseCS));
        g_giShader[GIShadeDiffuse] = LoadShader("IndirectShadeDiffuse", g_IndirectShadeDiffuseCS, sizeof(g_IndirectShadeDiffuseCS));
        g_giShader[GITraceSpecular] = LoadShader("IndirectTraceSpecular", g_IndirectTraceSpecularCS, sizeof(g_IndirectTraceSpecularCS));
        g_giShader[GIShadeSpecular] = LoadShader("IndirectShadeSpecular", g_IndirectShadeSpecularCS, sizeof(g_IndirectShadeSpecularCS));
        g_giShader[GIScreenDiffuse] = LoadShader("IndirectScreenDiffuse", g_IndirectScreenDiffuseCS, sizeof(g_IndirectScreenDiffuseCS));
        g_giShader[GIScreenSpecular] = LoadShader("IndirectScreenSpecular", g_IndirectScreenSpecularCS, sizeof(g_IndirectScreenSpecularCS));
        g_giShader[GIArgs] = LoadShader("IndirectArgs", g_IndirectArgsCS, sizeof(g_IndirectArgsCS));
        g_giLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(4))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(5))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(6))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(7))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(8))
            .addItem(nvrhi::BindingLayoutItem::Sampler(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(2))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(GIConstants))));
        g_giSplitLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(4))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(5))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(6))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(7))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(8))
            .addItem(nvrhi::BindingLayoutItem::Sampler(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(2))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(4))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(5))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(9))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(10))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_UAV(6))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_UAV(7))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_UAV(8))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(GIConstants))));
        for (int variant = 0; variant < GIVariants; variant++)
        {
            if (!g_giShader[variant] || !g_giLayout || !g_giSplitLayout) return false;
            g_giPipeline[variant] = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
                .setComputeShader(g_giShader[variant])
                .addBindingLayout(IsSplitVariant(variant) ? g_giSplitLayout : g_giLayout)
                .addBindingLayout(g_bindlessLayout));
            if (!g_giPipeline[variant]) return false;
        }
        g_giLightBuffer = g_device->createBuffer(nvrhi::BufferDesc()
            .setByteSize(MaxGILights * GILightFloats * sizeof(float))
            .setStructStride(GILightFloats * sizeof(float))
            .setInitialState(nvrhi::ResourceStates::ShaderResource)
            .setKeepInitialState(true)
            .setDebugName("GI lights"));
        g_giLightCount = 0;
        if (!g_giLightBuffer)
            return false;

        // Denoiser guides (Guides.hlsl): the ray bindings of the debug view, plus the guide texture, previous
        // transforms, the NRD input textures and the mask (debug views of the guides)
        g_guidesShader = LoadShader("Guides", g_GuidesCS, sizeof(g_GuidesCS));
        g_guidesLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::RayTracingAccelStruct(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(4))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(5))
            .addItem(nvrhi::BindingLayoutItem::Sampler(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(2))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(3))
            .addItem(nvrhi::BindingLayoutItem::VolatileConstantBuffer(0)));
        g_guidesPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_guidesShader)
            .addBindingLayout(g_guidesLayout)
            .addBindingLayout(g_bindlessLayout));
        g_guidesConstants = g_device->createBuffer(nvrhi::BufferDesc()
            .setByteSize(sizeof(GuideConstants))
            .setIsConstantBuffer(true)
            .setIsVolatile(true)
            .setMaxVersions(16)
            .setDebugName("guide constants"));
        if (!g_guidesShader || !g_guidesLayout || !g_guidesPipeline || !g_guidesConstants)
            return false;

        g_resolveShader = LoadShader("SigmaResolve", g_SigmaResolveCS, sizeof(g_SigmaResolveCS));
        g_resolveLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, 8)));
        g_resolvePipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_resolveShader)
            .addBindingLayout(g_resolveLayout));
        if (!g_resolveShader || !g_resolveLayout || !g_resolvePipeline)
            return false;

        // ReLAX's denoised GI into the GI output (GIResolve.hlsl)
        g_giResolveShader[0] = LoadShader("GIResolveDiffuse", g_GIResolveDiffuseCS, sizeof(g_GIResolveDiffuseCS));
        g_giResolveShader[1] = LoadShader("GIResolveSpecular", g_GIResolveSpecularCS, sizeof(g_GIResolveSpecularCS));
        g_giResolveLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(2))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(3))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(GIResolveConstants))));
        for (int variant = 0; variant < 2; variant++)
        {
            if (!g_giResolveShader[variant] || !g_giResolveLayout) return false;
            g_giResolvePipeline[variant] = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
                .setComputeShader(g_giResolveShader[variant])
                .addBindingLayout(g_giResolveLayout));
            if (!g_giResolvePipeline[variant]) return false;
        }

        // RTGI below the render resolution: ReLAX's guides down (GIDownsample.hlsl), the GI up (GIUpsample.hlsl)
        g_giDownsampleShader = LoadShader("GIDownsample", g_GIDownsampleCS, sizeof(g_GIDownsampleCS));
        g_giDownsampleLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(2))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(3))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(4))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(5))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(GIScaleConstants))));
        g_giDownsamplePipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_giDownsampleShader)
            .addBindingLayout(g_giDownsampleLayout));
        g_giUpsampleShader = LoadShader("GIUpsample", g_GIUpsampleCS, sizeof(g_GIUpsampleCS));
        g_giUpsampleLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_SRV(1))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(GIScaleConstants))));
        g_giUpsamplePipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_giUpsampleShader)
            .addBindingLayout(g_giUpsampleLayout));
        if (!g_giDownsampleShader || !g_giDownsampleLayout || !g_giDownsamplePipeline ||
            !g_giUpsampleShader || !g_giUpsampleLayout || !g_giUpsamplePipeline)
            return false;

        // NRD's validation overlay over a GI output (NrdValidation.hlsl)
        g_validationShader = LoadShader("NrdValidation", g_NrdValidationCS, sizeof(g_NrdValidationCS));
        g_validationLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::Texture_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, 16)));
        g_validationPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_validationShader)
            .addBindingLayout(g_validationLayout));
        if (!g_validationShader || !g_validationLayout || !g_validationPipeline)
            return false;

        g_skinningShader = LoadShader("Skinning", g_SkinningCS, sizeof(g_SkinningCS));

        g_skinningLayout = g_device->createBindingLayout(nvrhi::BindingLayoutDesc()
            .setVisibility(nvrhi::ShaderType::Compute)
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(0))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(1))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(2))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(3))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(4))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(5))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_SRV(6))
            .addItem(nvrhi::BindingLayoutItem::StructuredBuffer_UAV(0))
            .addItem(nvrhi::BindingLayoutItem::TypedBuffer_UAV(1))
            .addItem(nvrhi::BindingLayoutItem::PushConstants(0, sizeof(SkinningConstants))));

        g_skinningPipeline = g_device->createComputePipeline(nvrhi::ComputePipelineDesc()
            .setComputeShader(g_skinningShader)
            .addBindingLayout(g_skinningLayout));

        return g_skinningShader && g_skinningLayout && g_skinningPipeline;
    }

    nvrhi::Format NvrhiFormat(uint32_t dxgiFormat)
    {
        switch (static_cast<DXGI_FORMAT>(dxgiFormat))
        {
        case DXGI_FORMAT_R8G8B8A8_UNORM: return nvrhi::Format::RGBA8_UNORM;
        case DXGI_FORMAT_R8_UNORM: return nvrhi::Format::R8_UNORM;
        case DXGI_FORMAT_R32G32B32A32_FLOAT: return nvrhi::Format::RGBA32_FLOAT;
        case DXGI_FORMAT_R16G16B16A16_FLOAT: return nvrhi::Format::RGBA16_FLOAT;
        default: return nvrhi::Format::UNKNOWN;
        }
    }

    // A texture shared by both devices mirroring Unity's texture (render thread), with its NVRHI handle. It's a D3D12
    // simultaneous access resource, always in the COMMON layout (see Bridge.h): NVRHI tracks it as COMMON and its
    // automatic barriers must be off while it's used, they would transition it to another layout, which is invalid
    // (the command list then fails to close and the device is removed).
    bool CreateSharedTexture(ID3D11Texture2D* unityTexture, bool uav, const std::string& name, SharedTexture& result)
    {
        result = SharedTexture();

        SharedTexture texture;
        texture.shared.reset(KSPD3D12_CreateSharedTexture(unityTexture, uav, name.c_str()));
        if (!texture.shared)
            return false; // logged by the bridge

        uint32_t width = 0, height = 0, format = 0;
        KSPD3D12_GetTextureInfo(texture.shared.get(), &width, &height, &format);

        texture.texture = g_device->createHandleForNativeTexture(nvrhi::ObjectTypes::D3D12_Resource,
            nvrhi::Object(KSPD3D12_GetResource(texture.shared.get())),
            nvrhi::TextureDesc()
                .setWidth(width)
                .setHeight(height)
                .setFormat(NvrhiFormat(format))
                .setIsUAV(uav)
                .setInitialState(nvrhi::ResourceStates::Common)
                .setKeepInitialState(true)
                .setDebugName(name));
        if (!texture.texture)
        {
            Log(name + ": NVRHI texture creation failed");
            return false;
        }

        texture.width = width;
        texture.height = height;
        result = std::move(texture);
        return true;
    }

    // Render thread: picks up new textures and the parameters for a shadow view, returns false when it has no textures
    bool UpdateCameraView(int index, int slot, ShadowConstants& constants)
    {
        ID3D11Texture2D* input = nullptr;
        ID3D11Texture2D* mask = nullptr;
        ID3D11Texture2D* guide = nullptr;
        bool pending;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            CameraViewRequest& request = g_viewRequests[index];
            pending = request.pending;
            if (pending)
            {
                input = request.input;
                mask = request.mask;
                guide = request.guide;
                request.input = request.mask = request.guide = nullptr;
                request.pending = false;
            }
            // This frame's snapshot, or the latest parameters (events without a slot)
            const CameraViewRequest& params = slot >= 0 && slot < ViewFrameSlots ? g_viewFrames[index][slot] : request;
            memcpy(constants.lightDir, params.lightDir, sizeof(constants.lightDir));
            constants.maxDistance = params.maxDistance;

            FrameCamera& camera = g_frameCameras[index];
            camera.valid = params.hasCamera;
            memcpy(camera.projection, params.projection, sizeof(camera.projection));
            memcpy(camera.cameraPos, params.cameraPos, sizeof(camera.cameraPos));
            memcpy(camera.cameraToWorld, params.cameraToWorld, sizeof(camera.cameraToWorld));
            memcpy(camera.viewProj, params.viewProj, sizeof(camera.viewProj));
            memcpy(camera.ocean, params.ocean, sizeof(camera.ocean));
            memcpy(camera.oceanColor, params.oceanColor, sizeof(camera.oceanColor));
            camera.rayMask = params.rayMask;
            constants.rayMask = params.rayMask;
            camera.stabilizedFrames = params.stabilizedFrames;
            g_frameInstancesWanted = slot >= 0 ? params.instancesGeneration : 0;
            constants.cosSunRadius = params.sunRadius > 0.0f ? std::cos(std::min(params.sunRadius, 0.5f)) : 1.0f;
            constants.samples = static_cast<uint32_t>(std::clamp(params.samples, 0, 64)); // 0: no shadow rays (shadows off)
            static uint32_t frame = 0;
            constants.frame = frame++;
        }

        CameraView& view = g_cameraViews[index];

        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared textures may still be in use
            view = CameraView();
            Denoiser::Destroy(index);

            std::string name = "shadow view " + std::to_string(index);
            if (input && mask &&
                CreateSharedTexture(input, false, name + " input", view.input) &&
                CreateSharedTexture(mask, true, name + " mask", view.mask))
            {
                if (view.input.width == view.mask.width && view.input.height == view.mask.height)
                {
                    view.penumbra = g_device->createTexture(nvrhi::TextureDesc()
                        .setWidth(view.mask.width).setHeight(view.mask.height).setFormat(nvrhi::Format::R16_FLOAT)
                        .setIsUAV(true).setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                        .setDebugName(name + " penumbra"));

                    // Denoiser guides: optional, left out when they don't match
                    if (guide && (!CreateSharedTexture(guide, false, name + " guide", view.guide) ||
                                  view.guide.width != view.mask.width || view.guide.height != view.mask.height))
                    {
                        Log(name + ": guide texture unusable, no denoising guides");
                        view.guide = SharedTexture();
                    }

                    if (view.guide)
                    {
                        auto target = [&](nvrhi::Format format, const char* label)
                        {
                            return g_device->createTexture(nvrhi::TextureDesc()
                                .setWidth(view.mask.width).setHeight(view.mask.height).setFormat(format)
                                .setIsUAV(true).setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                                .setDebugName(name + " " + label));
                        };
                        view.viewZ = target(nvrhi::Format::R32_FLOAT, "viewZ");
                        view.normalRoughness = target(nvrhi::Format::R10G10B10A2_UNORM, "normal roughness");
                        view.motion = target(nvrhi::Format::RGBA16_FLOAT, "motion");
                        view.sigmaOutput = target(nvrhi::Format::R8_UNORM, "SIGMA output");
                        if (!view.viewZ || !view.normalRoughness || !view.motion || !view.sigmaOutput)
                        {
                            Log(name + ": denoiser input textures failed, no denoising guides");
                            view.guide = SharedTexture();
                        }
                    }

                    Log(name + ": shared " + std::to_string(view.mask.width) + "x" + std::to_string(view.mask.height) + " input and mask created" +
                        (view.guide ? ", with guides" : ""));
                }
                else
                {
                    Log(name + ": input and mask sizes differ");
                    view = CameraView();
                }
            }
            else
            {
                view = CameraView();
            }

            if (input) input->Release(); // references taken in KSPRT_SetView
            if (mask) mask->Release();
            if (guide) guide->Release();
        }

        if (!view.input || !view.mask || !view.penumbra)
            return false;

        constants.width = view.mask.width;
        constants.height = view.mask.height;
        return true;
    }

    float HalfToFloat(uint16_t h)
    {
        uint32_t sign = (h & 0x8000u) << 16, exponent = (h >> 10) & 0x1F, mantissa = h & 0x3FF;
        uint32_t bits;
        if (exponent == 0)
        {
            if (mantissa == 0) bits = sign;
            else
            {
                // Subnormal: normalize
                exponent = 127 - 15 + 1;
                while ((mantissa & 0x400) == 0) { mantissa <<= 1; exponent--; }
                bits = sign | (exponent << 23) | ((mantissa & 0x3FF) << 13);
            }
        }
        else if (exponent == 31) bits = sign | 0x7F800000u | (mantissa << 13);
        else bits = sign | ((exponent + 127 - 15) << 23) | (mantissa << 13);

        float result;
        memcpy(&result, &bits, sizeof(result));
        return result;
    }

    ComPtr<ID3D11Buffer> CreateStagingCopy(ID3D11Buffer* source)
    {
        D3D11_BUFFER_DESC desc = {};
        source->GetDesc(&desc);

        D3D11_BUFFER_DESC stagingDesc = {};
        stagingDesc.ByteWidth = desc.ByteWidth;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        ComPtr<ID3D11Buffer> staging;
        if (FAILED(g_d3d11Device->CreateBuffer(&stagingDesc, nullptr, &staging)))
            return nullptr;

        g_d3d11Context->CopyResource(staging.Get(), source);
        return staging;
    }

    uint16_t FloatToHalf(float value)
    {
        uint32_t bits;
        memcpy(&bits, &value, sizeof(bits));
        uint32_t sign = (bits >> 16) & 0x8000u;
        int32_t exponent = static_cast<int32_t>((bits >> 23) & 0xFF) - 127 + 15;
        uint32_t mantissa = bits & 0x7FFFFFu;

        if (((bits >> 23) & 0xFF) == 0xFF) return static_cast<uint16_t>(sign | 0x7C00u | (mantissa ? 0x200u : 0)); // inf/nan
        if (exponent >= 31) return static_cast<uint16_t>(sign | 0x7BFFu);                                         // clamp to max
        if (exponent <= 0)
        {
            if (exponent < -10) return static_cast<uint16_t>(sign);
            mantissa |= 0x800000u;
            uint32_t shifted = mantissa >> (1 - exponent);
            return static_cast<uint16_t>(sign | ((shifted + 0x1000u) >> 13));
        }
        uint32_t half = sign | (static_cast<uint32_t>(exponent) << 10) | (mantissa >> 13);
        if (mantissa & 0x1000u) half++; // round
        return static_cast<uint16_t>(half);
    }

    // Octahedral encoding of a unit vector in 2 x snorm8 (x in the low byte), exact along the axes
    uint16_t EncodeOct16(float x, float y, float z)
    {
        float l = std::fabs(x) + std::fabs(y) + std::fabs(z);
        if (!(l > 1e-20f) || !std::isfinite(l)) return 0x7F00; // +y: (0, 1, 0) has x = 0, y = 1
        x /= l; y /= l;
        if (z < 0.0f)
        {
            float ox = (1.0f - std::fabs(y)) * (x >= 0.0f ? 1.0f : -1.0f);
            float oy = (1.0f - std::fabs(x)) * (y >= 0.0f ? 1.0f : -1.0f);
            x = ox; y = oy;
        }
        int qx = static_cast<int>(std::lround(std::clamp(x, -1.0f, 1.0f) * 127.0f));
        int qy = static_cast<int>(std::lround(std::clamp(y, -1.0f, 1.0f) * 127.0f));
        return static_cast<uint16_t>((qx & 0xFF) | ((qy & 0xFF) << 8));
    }

    uint16_t EncodeRgb565(float r, float g, float b)
    {
        auto q = [](float v, float max) { return static_cast<uint32_t>(std::lround(std::clamp(std::isfinite(v) ? v : 1.0f, 0.0f, 1.0f) * max)); };
        return static_cast<uint16_t>((q(r, 31.0f) << 11) | (q(g, 63.0f) << 5) | q(b, 31.0f));
    }

    // An attribute of every vertex into the geometry (UVs as half2, normals as oct16, colors as RGB565), from the
    // mapped buffer holding its stream
    void ExtractAttribute(const MeshRequest& request, int attribute, const void* mapped, UINT bytes, MeshGeometry& geometry)
    {
        const MeshRequest::Attribute& a = request.attributes[attribute];
        const int components = AttributeComponents[attribute];
        const int componentBytes = a.format == FormatFloat32 ? 4 : a.format == FormatFloat16 ? 2 : 1;
        const int size = components * componentBytes;
        if (a.stride < size || a.offset + size > a.stride || static_cast<uint64_t>(request.vertexCount) * a.stride > bytes)
        {
            Log("scene: mesh " + std::to_string(request.id) + " " + AttributeNames[attribute] + " layout doesn't match its buffer, not used");
            return;
        }

        const uint8_t* data = static_cast<const uint8_t*>(mapped);
        const size_t count = static_cast<size_t>(request.vertexCount);
        if (attribute == AttributeUv) geometry.uvs.resize(count);
        else if (attribute == AttributeUv1) geometry.uvs1.resize(count);
        else if (attribute == AttributeNormal) geometry.normals.resize(count);
        else geometry.colors.resize(count);

        for (size_t i = 0; i < count; i++)
        {
            const uint8_t* v = data + i * a.stride + a.offset;
            float c[4] = {};
            for (int k = 0; k < components; k++)
            {
                const uint8_t* component = v + k * componentBytes;
                if (a.format == FormatFloat32) memcpy(&c[k], component, 4);
                else if (a.format == FormatFloat16) { uint16_t h; memcpy(&h, component, 2); c[k] = HalfToFloat(h); }
                else c[k] = *component / 255.0f;
                if (!std::isfinite(c[k])) c[k] = 0.0f;
            }

            if (attribute == AttributeUv || attribute == AttributeUv1)
                (attribute == AttributeUv ? geometry.uvs : geometry.uvs1)[i] = FloatToHalf(c[0]) | (static_cast<uint32_t>(FloatToHalf(c[1])) << 16);
            else if (attribute == AttributeNormal)
                geometry.normals[i] = EncodeOct16(c[0], c[1], c[2]);
            else
                geometry.colors[i] = EncodeRgb565(c[0], c[1], c[2]);
        }
    }

    // Positions and indices from the mapped Unity buffers, validated    // Positions and indices from the mapped Unity buffers, validated (an index out of range would read outside the
    // vertex buffer on the GPU)
    bool ExtractGeometry(const MeshRequest& request, const uint8_t* vertices, UINT vertexBytes, const uint8_t* indices, UINT indexBytes, MeshGeometry& geometry)
    {
        const int positionBytes = request.positionFormat == PositionFloat16 ? 6 : 12;
        if (request.vertexCount <= 0 || request.stride < positionBytes || request.positionOffset + positionBytes > request.stride ||
            static_cast<uint64_t>(request.vertexCount) * request.stride > vertexBytes)
        {
            Log("scene: mesh " + std::to_string(request.id) + " vertex layout doesn't match its buffer (" + std::to_string(request.vertexCount) +
                " vertices, stride " + std::to_string(request.stride) + ", " + std::to_string(vertexBytes) + " bytes)");
            return false;
        }

        // Unity's vertex buffers are usually exactly vertexCount * stride: anything else hints at a layout computed wrong
        // in C# (scrambled geometry). Logged, not rejected: a buffer can also be larger than needed.
        static int strideWarnings = 0;
        if (vertexBytes % request.vertexCount == 0 && vertexBytes / request.vertexCount != static_cast<UINT>(request.stride) && strideWarnings < 20)
        {
            strideWarnings++;
            Log("scene: mesh " + std::to_string(request.id) + " stride " + std::to_string(request.stride) + " but its buffer has " +
                std::to_string(vertexBytes / request.vertexCount) + " bytes per vertex");
        }

        geometry.id = request.id;
        geometry.vertexCount = static_cast<uint32_t>(request.vertexCount);
        geometry.positions.resize(static_cast<size_t>(request.vertexCount) * 3);

        for (int i = 0; i < request.vertexCount; i++)
        {
            const uint8_t* v = vertices + static_cast<size_t>(i) * request.stride + request.positionOffset;
            float* out = &geometry.positions[static_cast<size_t>(i) * 3];

            if (request.positionFormat == PositionFloat16)
            {
                uint16_t h[3];
                memcpy(h, v, sizeof(h));
                out[0] = HalfToFloat(h[0]); out[1] = HalfToFloat(h[1]); out[2] = HalfToFloat(h[2]);
            }
            else
            {
                memcpy(out, v, 12);
            }
        }

        // Non-finite or absurd positions (broken modded meshes) make acceleration structures fault on some drivers:
        // triangles using them are dropped below
        std::vector<bool> badVertex;
        int badVertices = 0;
        for (int i = 0; i < request.vertexCount; i++)
        {
            const float* position = &geometry.positions[static_cast<size_t>(i) * 3];
            if (!std::isfinite(position[0]) || !std::isfinite(position[1]) || !std::isfinite(position[2]) ||
                std::fabs(position[0]) > 1e7f || std::fabs(position[1]) > 1e7f || std::fabs(position[2]) > 1e7f)
            {
                if (badVertex.empty()) badVertex.assign(request.vertexCount, false);
                badVertex[i] = true;
                badVertices++;
            }
        }
        int droppedTriangles = 0;

        const UINT indexSize = request.index32 ? 4 : 2;

        for (size_t s = 0; s + 2 < request.submeshes.size(); s += 3)
        {
            uint32_t submesh = static_cast<uint32_t>(s / 3);
            uint32_t start = static_cast<uint32_t>(request.submeshes[s]);
            uint32_t count = static_cast<uint32_t>(request.submeshes[s + 1]);
            uint32_t baseVertex = static_cast<uint32_t>(request.submeshes[s + 2]);

            if (count < 3) continue;
            if ((static_cast<uint64_t>(start) + count) * indexSize > indexBytes || baseVertex >= geometry.vertexCount)
            {
                Log("scene: mesh " + std::to_string(request.id) + " submesh outside its index buffer");
                return false;
            }

            count -= count % 3;
            uint32_t outStart = static_cast<uint32_t>(geometry.indices.size());
            uint32_t maxIndex = geometry.vertexCount - baseVertex;

            for (uint32_t t = 0; t < count; t += 3)
            {
                uint32_t triangle[3];
                for (uint32_t k = 0; k < 3; k++)
                {
                    uint32_t index;
                    if (request.index32) memcpy(&index, indices + (static_cast<size_t>(start) + t + k) * 4, 4);
                    else { uint16_t i16; memcpy(&i16, indices + (static_cast<size_t>(start) + t + k) * 2, 2); index = i16; }

                    if (index >= maxIndex)
                    {
                        Log("scene: mesh " + std::to_string(request.id) + " has indices out of range");
                        return false;
                    }
                    triangle[k] = index;
                }

                if (!badVertex.empty() && (badVertex[triangle[0] + baseVertex] || badVertex[triangle[1] + baseVertex] || badVertex[triangle[2] + baseVertex]))
                {
                    droppedTriangles++;
                    continue;
                }
                geometry.indices.insert(geometry.indices.end(), triangle, triangle + 3);
            }

            uint32_t kept = static_cast<uint32_t>(geometry.indices.size()) - outStart;
            if (kept > 0)
                geometry.ranges.push_back({ outStart, kept, baseVertex, submesh });
        }

        if (badVertices > 0)
            Log("scene: mesh " + std::to_string(request.id) + " has " + std::to_string(badVertices) + " non-finite or huge vertices, " +
                std::to_string(droppedTriangles) + " triangles dropped");

        return !geometry.ranges.empty();
    }

    // Positions read back against Mesh.bounds: false when they're from an earlier content of the buffer
    bool MatchesBounds(const MeshRequest& request, const MeshGeometry& geometry, std::string& detail)
    {
        if (!request.hasBounds || geometry.vertexCount == 0) return true;

        float lo[3] = { INFINITY, INFINITY, INFINITY }, hi[3] = { -INFINITY, -INFINITY, -INFINITY };
        for (uint32_t i = 0; i < geometry.vertexCount; i++)
        {
            const float* p = &geometry.positions[static_cast<size_t>(i) * 3];
            if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) continue;
            for (int k = 0; k < 3; k++) { lo[k] = std::min(lo[k], p[k]); hi[k] = std::max(hi[k], p[k]); }
        }

        float size = std::max({ request.bounds[3], request.bounds[4], request.bounds[5] }) * 2.0f;
        float tolerance = std::max(0.01f, size * 2e-3f);
        float worst = 0.0f;
        for (int k = 0; k < 3; k++)
        {
            worst = std::max(worst, std::fabs(lo[k] - (request.bounds[k] - request.bounds[k + 3])));
            worst = std::max(worst, std::fabs(hi[k] - (request.bounds[k] + request.bounds[k + 3])));
        }
        if (worst <= tolerance) return true;

        char text[96];
        snprintf(text, sizeof(text), "off by %.3f m (mesh %.1f m)", worst, size);
        detail = text;
        return false;
    }

    bool IsSane(const float* values, size_t count, float limit)
    {
        for (size_t i = 0; i < count; i++)
            if (!std::isfinite(values[i]) || std::fabs(values[i]) > limit) return false;
        return true;
    }

    // Render thread, D3D11 side of the scene updates: applies releases, copies newly registered meshes to staging
    // buffers, and reads back the ones the GPU is done copying (without waiting)
    // Typed format to keep a Unity texture in for alpha testing (only its alpha is used), UNKNOWN if unsupported
    nvrhi::Format AlphaTextureFormat(DXGI_FORMAT format, bool& compressed)
    {
        compressed = true;
        switch (format)
        {
        case DXGI_FORMAT_BC1_TYPELESS: case DXGI_FORMAT_BC1_UNORM: case DXGI_FORMAT_BC1_UNORM_SRGB: return nvrhi::Format::BC1_UNORM;
        case DXGI_FORMAT_BC2_TYPELESS: case DXGI_FORMAT_BC2_UNORM: case DXGI_FORMAT_BC2_UNORM_SRGB: return nvrhi::Format::BC2_UNORM;
        case DXGI_FORMAT_BC3_TYPELESS: case DXGI_FORMAT_BC3_UNORM: case DXGI_FORMAT_BC3_UNORM_SRGB: return nvrhi::Format::BC3_UNORM;
        case DXGI_FORMAT_BC7_TYPELESS: case DXGI_FORMAT_BC7_UNORM: case DXGI_FORMAT_BC7_UNORM_SRGB: return nvrhi::Format::BC7_UNORM;
        default: break;
        }

        compressed = false;
        switch (format)
        {
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return nvrhi::Format::RGBA8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return nvrhi::Format::BGRA8_UNORM;
        default: return nvrhi::Format::UNKNOWN;
        }
    }

    // Starts the readback of a Unity texture from a reduced mip (512 px at most: alpha testing and the materials of the
    // ray tracing world don't need more) down to its smallest, for sampling at the rays' footprint
    void StartTextureReadback(const TextureRequest& request, std::vector<TextureData>& ready)
    {
        const TextureData unusable = { request.id, nvrhi::Format::UNKNOWN, 0, 0, {}, {} };
        D3D11_TEXTURE2D_DESC desc = {};
        request.texture->GetDesc(&desc);

        bool compressed;
        nvrhi::Format format = AlphaTextureFormat(desc.Format, compressed);
        if (format == nvrhi::Format::UNKNOWN || desc.ArraySize != 1 || desc.SampleDesc.Count != 1)
        {
            Log("scene: texture " + std::to_string(request.id) + " not usable for alpha testing (format " + std::to_string(desc.Format) +
                ", " + std::to_string(desc.ArraySize) + " slices), not used");
            ready.push_back(unusable);
            return;
        }

        // Smallest mip under 512 px, block aligned for compressed formats
        UINT mip = 0;
        for (UINT m = 0; m < desc.MipLevels; m++)
        {
            UINT w = std::max(1u, desc.Width >> m), h = std::max(1u, desc.Height >> m);
            if (compressed && (w % 4 != 0 || h % 4 != 0)) break;
            mip = m;
            if (std::max(w, h) <= 512) break;
        }

        D3D11_TEXTURE2D_DESC stagingDesc = {};
        stagingDesc.Width = std::max(1u, desc.Width >> mip);
        stagingDesc.Height = std::max(1u, desc.Height >> mip);
        stagingDesc.MipLevels = desc.MipLevels - mip;
        stagingDesc.ArraySize = 1;
        stagingDesc.Format = desc.Format;
        stagingDesc.SampleDesc.Count = 1;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        ComPtr<ID3D11Texture2D> staging;
        if (FAILED(g_d3d11Device->CreateTexture2D(&stagingDesc, nullptr, &staging)))
        {
            Log("scene: staging texture for texture " + std::to_string(request.id) + " failed");
            ready.push_back(unusable);
            return;
        }

        for (UINT m = 0; m < stagingDesc.MipLevels; m++)
            g_d3d11Context->CopySubresourceRegion(staging.Get(), m, 0, 0, 0, request.texture.Get(), D3D11CalcSubresource(mip + m, 0, desc.MipLevels), nullptr);
        g_textureReadbacks.push_back({ request.id, staging, format, stagingDesc.Width, stagingDesc.Height, stagingDesc.MipLevels, compressed });
    }

    void UpdateTextureReadbacks(std::vector<TextureData>& ready)
    {
        for (size_t i = 0; i < g_textureReadbacks.size();)
        {
            TextureReadback& readback = g_textureReadbacks[i];

            // The last mip first: the copies were issued together, done when it is
            D3D11_MAPPED_SUBRESOURCE mapped = {};
            HRESULT hr = g_d3d11Context->Map(readback.staging.Get(), readback.mips - 1, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) { i++; continue; }
            if (SUCCEEDED(hr)) g_d3d11Context->Unmap(readback.staging.Get(), readback.mips - 1);

            TextureData data = { readback.id, readback.format, readback.width, readback.height, {}, {} };
            for (UINT m = 0; m < readback.mips && SUCCEEDED(hr); m++)
            {
                hr = g_d3d11Context->Map(readback.staging.Get(), m, D3D11_MAP_READ, 0, &mapped);
                if (FAILED(hr)) break;
                UINT height = std::max(1u, readback.height >> m);
                UINT rows = readback.compressed ? (height + 3) / 4 : height;
                const uint8_t* bytes = static_cast<const uint8_t*>(mapped.pData);
                data.rowPitches.push_back(mapped.RowPitch);
                data.mips.emplace_back(bytes, bytes + static_cast<size_t>(mapped.RowPitch) * rows);
                g_d3d11Context->Unmap(readback.staging.Get(), m);
            }

            if (SUCCEEDED(hr))
            {
                ready.push_back(std::move(data));
            }
            else
            {
                Log("scene: texture " + std::to_string(readback.id) + " readback failed " + Hex(hr));
                ready.push_back({ readback.id, nvrhi::Format::UNKNOWN, 0, 0, {}, {} });
            }

            g_textureReadbacks.erase(g_textureReadbacks.begin() + i);
        }
    }

    // Parallax's transform of one instance (see Evaluate and GetTRSMatrix in its TerrainScatters.compute), relative to
    // the quad without its scale: T(scale * localPos) * R(up -> normal) * Ry(rotation) * S(localScale)
    bool ScatterLocalMatrix(const ScatterGroupRequest& request, const ParallaxPositionData& data, float* out)
    {
        if (!IsSane(data.localPos, 3, 1e6f) || !IsSane(data.localScale, 3, 1e4f) || !std::isfinite(data.rotation))
            return false;

        float n[3] = { request.normal[0], request.normal[1], request.normal[2] };
        if (!request.triangles.empty())
        {
            // Aligned to the terrain: the normal of the quad triangle it stands on
            size_t index = data.index;
            if (index + 2 < request.triangles.size())
            {
                const float* v[3];
                bool valid = true;
                for (int k = 0; k < 3; k++)
                {
                    int vertex = request.triangles[index + k];
                    if (vertex < 0 || static_cast<size_t>(vertex) * 3 + 2 >= request.vertices.size()) { valid = false; break; }
                    v[k] = &request.vertices[static_cast<size_t>(vertex) * 3];
                }
                if (valid)
                {
                    float a[3] = { v[1][0] - v[0][0], v[1][1] - v[0][1], v[1][2] - v[0][2] };
                    float b[3] = { v[2][0] - v[0][0], v[2][1] - v[0][1], v[2][2] - v[0][2] };
                    float c[3] = { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
                    float length = std::sqrt(c[0] * c[0] + c[1] * c[1] + c[2] * c[2]);
                    if (length > 1e-12f) { n[0] = c[0] / length; n[1] = c[1] / length; n[2] = c[2] / length; }
                }
            }
        }

        // Older Parallax (before its rotation fix) aligns world up (0, 1, 0) to the world normal G n, in world space:
        // relative to the quad that's G^T R(up -> G n) Ry S. Same up -> n, a different turn around the normal.
        const float* g = request.quadRotation;
        if (request.worldAligned)
        {
            float w[3];
            for (int i = 0; i < 3; i++) w[i] = g[i * 3] * n[0] + g[i * 3 + 1] * n[1] + g[i * 3 + 2] * n[2];
            for (int i = 0; i < 3; i++) n[i] = w[i];
        }

        // R1: rotation taking up (0, 1, 0) to n
        float r1[3][3];
        float c = n[1];
        if (1.0f + c > 1e-6f)
        {
            float vx = n[2], vy = 0.0f, vz = -n[0]; // up x n
            float k[3][3] = { { 0, -vz, vy }, { vz, 0, -vx }, { -vy, vx, 0 } };
            float f = 1.0f / (1.0f + c);
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    float k2 = k[i][0] * k[0][j] + k[i][1] * k[1][j] + k[i][2] * k[2][j];
                    r1[i][j] = (i == j ? 1.0f : 0.0f) + k[i][j] + k2 * f;
                }
        }
        else
        {
            // Upside down: half turn about x
            float a[3] = { 1, 0, 0 };
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    r1[i][j] = 2.0f * a[i] * a[j] - (i == j ? 1.0f : 0.0f);
        }

        float theta = data.rotation * 0.01745329251f;
        float cs = std::cos(theta), sn = std::sin(theta);
        float ry[3][3] = { { cs, 0, sn }, { 0, 1, 0 }, { -sn, 0, cs } };

        float m[3][3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                m[i][j] = r1[i][0] * ry[0][j] + r1[i][1] * ry[1][j] + r1[i][2] * ry[2][j];

        if (request.worldAligned)
        {
            float local[3][3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    local[i][j] = g[0 * 3 + i] * m[0][j] + g[1 * 3 + i] * m[1][j] + g[2 * 3 + i] * m[2][j]; // G^T m
            std::memcpy(m, local, sizeof(m));
        }

        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
                out[i * 4 + j] = m[i][j] * data.localScale[j];
            out[i * 4 + 3] = request.scale * data.localPos[i];
        }
        return true;
    }

    void StartScatterReadback(ScatterGroupRequest& request)
    {
        D3D11_BUFFER_DESC desc = {};
        request.buffer->GetDesc(&desc);

        UINT bytes = static_cast<UINT>(std::min<uint64_t>(static_cast<uint64_t>(request.count) * request.stride, desc.ByteWidth));
        if (request.stride != sizeof(ParallaxPositionData) || bytes < sizeof(ParallaxPositionData))
        {
            Log("scene: scatter group " + std::to_string(request.id) + " has an unexpected layout (stride " + std::to_string(request.stride) + "), not used");
            return;
        }

        D3D11_BUFFER_DESC stagingDesc = {};
        stagingDesc.ByteWidth = bytes;
        stagingDesc.Usage = D3D11_USAGE_STAGING;
        stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        ComPtr<ID3D11Buffer> staging;
        if (FAILED(g_d3d11Device->CreateBuffer(&stagingDesc, nullptr, &staging)))
            return;

        D3D11_BOX box = { 0, 0, 0, bytes, 1, 1 };
        g_d3d11Context->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, request.buffer.Get(), 0, &box);

        ComPtr<ID3D11Buffer> vertexStaging, indexStaging;
        if (request.vertexBuffer && request.indexBuffer)
        {
            vertexStaging = CopyToStaging(request.vertexBuffer.Get(), static_cast<UINT>(request.vertexCount) * 12);
            indexStaging = CopyToStaging(request.indexBuffer.Get(), static_cast<UINT>(request.indexCount) * 4);
            if (!vertexStaging || !indexStaging) vertexStaging = indexStaging = nullptr; // planet normal instead
        }

        request.count = static_cast<int>(bytes / request.stride);
        request.buffer.Reset();
        request.vertexBuffer.Reset();
        request.indexBuffer.Reset();
        g_scatterReadbacks.push_back({ std::move(request), staging, vertexStaging, indexStaging });
    }

    void UpdateScatterReadbacks()
    {
        for (size_t i = 0; i < g_scatterReadbacks.size();)
        {
            ScatterReadback& readback = g_scatterReadbacks[i];

            // Source mesh of aligned scatters first (copied at the same time as the instances)
            if (readback.vertexStaging && readback.indexStaging)
            {
                D3D11_MAPPED_SUBRESOURCE vertices = {}, indices = {};
                HRESULT vertexHr = g_d3d11Context->Map(readback.vertexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &vertices);
                if (vertexHr == DXGI_ERROR_WAS_STILL_DRAWING) { i++; continue; }
                HRESULT indexHr = g_d3d11Context->Map(readback.indexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &indices);
                if (indexHr == DXGI_ERROR_WAS_STILL_DRAWING)
                {
                    if (SUCCEEDED(vertexHr)) g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
                    i++;
                    continue;
                }

                if (SUCCEEDED(vertexHr) && SUCCEEDED(indexHr))
                {
                    D3D11_BUFFER_DESC vertexDesc = {}, indexDesc = {};
                    readback.vertexStaging->GetDesc(&vertexDesc);
                    readback.indexStaging->GetDesc(&indexDesc);
                    const float* v = static_cast<const float*>(vertices.pData);
                    const int* t = static_cast<const int*>(indices.pData);
                    readback.request.vertices.assign(v, v + vertexDesc.ByteWidth / 4);
                    readback.request.triangles.assign(t, t + indexDesc.ByteWidth / 4);
                }
                if (SUCCEEDED(vertexHr)) g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
                if (SUCCEEDED(indexHr)) g_d3d11Context->Unmap(readback.indexStaging.Get(), 0);
                readback.vertexStaging = readback.indexStaging = nullptr;
            }

            D3D11_MAPPED_SUBRESOURCE mapped = {};
            HRESULT hr = g_d3d11Context->Map(readback.staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) { i++; continue; }

            if (SUCCEEDED(hr))
            {
                const ScatterGroupRequest& request = readback.request;
                ScatterGroup group;
                group.meshId = request.meshId;
                group.materialSet = request.materialSet;
                group.cullDistance = request.cullDistance;
                group.locals.reserve(static_cast<size_t>(request.count) * 12);

                const auto* data = static_cast<const ParallaxPositionData*>(mapped.pData);
                float local[12];
                for (int k = 0; k < request.count; k++)
                {
                    if (!ScatterLocalMatrix(request, data[k], local)) continue;
                    group.locals.insert(group.locals.end(), local, local + 12);
                    group.scales.push_back(std::max({ std::fabs(data[k].localScale[0]), std::fabs(data[k].localScale[1]), std::fabs(data[k].localScale[2]) }));
                }

                g_d3d11Context->Unmap(readback.staging.Get(), 0);
                g_scatterGroups[request.id] = std::move(group);
                g_forceTlasRebuild = true;
            }
            else
            {
                Log("scene: scatter group " + std::to_string(readback.request.id) + " readback failed " + Hex(hr));
            }

            g_scatterReadbacks.erase(g_scatterReadbacks.begin() + i);
        }
    }

    void ReleaseMeshVertexData(NativeMesh& mesh)
    {
        RetireRange(g_vertexDataPool, mesh.dataOffset, mesh.dataCount);
        mesh.dataCount = 0;
    }

    // Anything geometry infos refer to is gone: rebuilt from scratch at the next TLAS build
    void InvalidateGeometryInfos()
    {
        g_geometryBases.clear();
        g_geometryInfos.clear();
        g_geometryDirty = true;
        g_forceTlasRebuild = true;
    }

    void UpdateSceneReadbacks(std::vector<MeshGeometry>& ready, std::vector<TextureData>& readyTextures)
    {
        std::vector<MeshRequest> requests;
        std::vector<int> releases;
        std::vector<TextureRequest> textureRequests;
        std::vector<ScatterGroupRequest> scatterRequests;
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            requests.swap(g_meshRequests);
            releases.swap(g_meshReleases);
            textureRequests.swap(g_textureRequests);
            scatterRequests.swap(g_scatterRequests);

            for (auto& set : g_materialSetRequests)
            {
                if (!g_materialSets.insert_or_assign(set.first, std::move(set.second)).second)
                    InvalidateGeometryInfos(); // replaced: its colors changed
            }
            if (!g_materialSetRequests.empty())
                g_forceTlasRebuild = true;
            g_materialSetRequests.clear();

            for (auto& mesh : g_skinnedMeshRequests) g_pendingSkinnedMeshes.push_back(std::move(mesh));
            g_skinnedMeshRequests.clear();
            for (auto& instance : g_skinnedInstanceRequests) g_pendingSkinnedInstances.push_back(instance);
            g_skinnedInstanceRequests.clear();

            for (int id : releases)
                g_poses.erase(id);
        }

        // Readbacks of stale content from the previous frame go again (see MeshRequest::bounds), unless released
        for (MeshRequest& retry : g_meshRetries)
            requests.push_back(std::move(retry));
        g_meshRetries.clear();

        // Replaced meshes go once their replacement is built, failed or released
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            for (auto& fallback : g_meshFallbackRequests)
                g_meshFallbacks[fallback.first] = fallback.second;
            g_meshFallbackRequests.clear();
        }
        for (auto it = g_meshFallbacks.begin(); it != g_meshFallbacks.end();)
        {
            int replacement = it->first;
            bool released = std::find(releases.begin(), releases.end(), replacement) != releases.end();
            bool pending = !released && g_meshes.find(replacement) == g_meshes.end() &&
                           (std::any_of(requests.begin(), requests.end(), [&](const MeshRequest& r) { return r.id == replacement; }) ||
                            std::any_of(g_readbacks.begin(), g_readbacks.end(), [&](const MeshReadback& r) { return r.request.id == replacement; }));
            if (pending) { ++it; continue; }

            releases.push_back(it->second);
            it = g_meshFallbacks.erase(it);
        }

        for (int id : releases)
        {
            auto skinnedMesh = g_skinnedMeshes.find(id);
            if (skinnedMesh != g_skinnedMeshes.end())
            {
                Retire(skinnedMesh->second.bindPositions);
                Retire(skinnedMesh->second.boneIndices);
                Retire(skinnedMesh->second.boneWeights);
                Retire(skinnedMesh->second.indices);
                Retire(skinnedMesh->second.bindNormals);
                g_skinnedMeshes.erase(skinnedMesh);
            }

            auto skinnedInstance = g_skinnedInstances.find(id);
            if (skinnedInstance != g_skinnedInstances.end())
            {
                Retire(skinnedInstance->second.blas);
                Retire(skinnedInstance->second.posed);
                Retire(skinnedInstance->second.bones);
                Retire(skinnedInstance->second.bindings);
                g_skinnedInstances.erase(skinnedInstance);
            }

            auto skinnedData = g_skinnedVertexData.find(id);
            if (skinnedData != g_skinnedVertexData.end())
            {
                if (skinnedData->second.dataCount > 0)
                {
                    ReleaseMeshVertexData(skinnedData->second);
                    InvalidateGeometryInfos();
                }
                g_skinnedVertexData.erase(skinnedData);
            }

            g_framePoses.erase(id);
            for (size_t i = 0; i < g_pendingSkinnedMeshes.size(); i++)
            {
                if (g_pendingSkinnedMeshes[i].id == id)
                {
                    g_pendingSkinnedMeshes.erase(g_pendingSkinnedMeshes.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < g_pendingSkinnedInstances.size(); i++)
            {
                if (g_pendingSkinnedInstances[i].id == id)
                {
                    g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
                    break;
                }
            }

            auto mesh = g_meshes.find(id);
            if (mesh != g_meshes.end())
            {
                g_blasBytes -= mesh->second.geometryBytes;
                Retire(mesh->second.blas);
                if (mesh->second.dataCount > 0)
                {
                    ReleaseMeshVertexData(mesh->second);
                    InvalidateGeometryInfos();
                }
                g_meshes.erase(mesh);
            }

            auto texture = g_textures.find(id);
            if (texture != g_textures.end())
            {
                Retire(texture->second.texture);
                RetireTextureSlot(texture->second.slot);
                g_textures.erase(texture);
                InvalidateGeometryInfos();
            }
            for (size_t i = 0; i < g_textureReadbacks.size(); i++)
            {
                if (g_textureReadbacks[i].id == id)
                {
                    g_textureReadbacks.erase(g_textureReadbacks.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < textureRequests.size(); i++)
            {
                if (textureRequests[i].id == id)
                {
                    textureRequests.erase(textureRequests.begin() + i);
                    break;
                }
            }

            if (g_materialSets.erase(id) > 0)
                InvalidateGeometryInfos();

            if (g_scatterGroups.erase(id) > 0)
                g_forceTlasRebuild = true;
            for (size_t i = 0; i < g_scatterReadbacks.size(); i++)
            {
                if (g_scatterReadbacks[i].request.id == id)
                {
                    g_scatterReadbacks.erase(g_scatterReadbacks.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < scatterRequests.size(); i++)
            {
                if (scatterRequests[i].id == id)
                {
                    scatterRequests.erase(scatterRequests.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < g_readbacks.size(); i++)
            {
                if (g_readbacks[i].request.id == id)
                {
                    g_readbacks.erase(g_readbacks.begin() + i);
                    break;
                }
            }
            for (size_t i = 0; i < requests.size(); i++)
            {
                if (requests[i].id == id)
                {
                    requests.erase(requests.begin() + i);
                    break;
                }
            }
        }

        for (const TextureRequest& request : textureRequests)
            StartTextureReadback(request, readyTextures);
        UpdateTextureReadbacks(readyTextures);

        for (ScatterGroupRequest& request : scatterRequests)
            StartScatterReadback(request);
        UpdateScatterReadbacks();

        std::vector<MeshRequest>& retries = g_meshRetries;

        for (MeshRequest& request : requests)
        {
            MeshReadback readback;
            readback.vertexStaging = CreateStagingCopy(request.vertexBuffer.Get());
            readback.indexStaging = CreateStagingCopy(request.indexBuffer.Get());
            if (!readback.vertexStaging || !readback.indexStaging)
            {
                Log("scene: staging buffers for mesh " + std::to_string(request.id) + " failed");
                continue;
            }

            // Attribute streams other than the positions': one staging copy per buffer
            std::vector<ID3D11Buffer*> streamBuffers;
            for (int a = 0; a < AttributeCount; a++)
            {
                const MeshRequest::Attribute& attribute = request.attributes[a];
                if (attribute.format == FormatNone || !attribute.buffer) continue;

                ID3D11Buffer* buffer = attribute.buffer.Get();
                if (buffer == request.vertexBuffer.Get())
                {
                    readback.attributeStream[a] = 0;
                    continue;
                }
                auto known = std::find(streamBuffers.begin(), streamBuffers.end(), buffer);
                if (known != streamBuffers.end())
                {
                    readback.attributeStream[a] = static_cast<int>(known - streamBuffers.begin()) + 1;
                    continue;
                }
                ComPtr<ID3D11Buffer> staging = CreateStagingCopy(buffer);
                if (!staging) continue;
                streamBuffers.push_back(buffer);
                readback.streamStaging.push_back(staging);
                readback.attributeStream[a] = static_cast<int>(streamBuffers.size());
            }

            // Unity's buffers are kept while the content may have to be read again (bounds check)
            if (!request.hasBounds)
            {
                request.vertexBuffer.Reset();
                request.indexBuffer.Reset();
                for (MeshRequest::Attribute& attribute : request.attributes)
                    attribute.buffer.Reset();
            }
            readback.request = std::move(request);
            g_readbacks.push_back(std::move(readback));
        }

        for (size_t i = 0; i < g_readbacks.size();)
        {
            MeshReadback& readback = g_readbacks[i];

            D3D11_MAPPED_SUBRESOURCE vertices = {}, indices = {};

            // The attribute streams first: the other copies were issued at the same time
            const size_t streamCount = readback.streamStaging.size();
            std::vector<D3D11_MAPPED_SUBRESOURCE> streams(streamCount);
            std::vector<bool> streamMapped(streamCount, false);
            auto unmapStreams = [&]()
            {
                for (size_t k = 0; k < streamCount; k++)
                    if (streamMapped[k]) g_d3d11Context->Unmap(readback.streamStaging[k].Get(), 0);
            };
            bool drawing = false;
            for (size_t k = 0; k < streamCount && !drawing; k++)
            {
                HRESULT streamHr = g_d3d11Context->Map(readback.streamStaging[k].Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &streams[k]);
                drawing = streamHr == DXGI_ERROR_WAS_STILL_DRAWING;
                streamMapped[k] = SUCCEEDED(streamHr);
            }
            if (drawing)
            {
                unmapStreams();
                i++;
                continue;
            }

            HRESULT hr = g_d3d11Context->Map(readback.vertexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &vertices);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
            {
                unmapStreams();
                i++;
                continue;
            }

            if (SUCCEEDED(hr))
            {
                hr = g_d3d11Context->Map(readback.indexStaging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &indices);
                if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
                {
                    g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
                    unmapStreams();
                    i++;
                    continue;
                }

                if (SUCCEEDED(hr))
                {
                    D3D11_BUFFER_DESC vertexDesc = {}, indexDesc = {};
                    readback.vertexStaging->GetDesc(&vertexDesc);
                    readback.indexStaging->GetDesc(&indexDesc);

                    MeshGeometry geometry;
                    std::string staleDetail;
                    bool extracted = ExtractGeometry(readback.request, static_cast<const uint8_t*>(vertices.pData), vertexDesc.ByteWidth,
                                                     static_cast<const uint8_t*>(indices.pData), indexDesc.ByteWidth, geometry);
                    if (extracted && !MatchesBounds(readback.request, geometry, staleDetail))
                    {
                        if (++readback.request.attempts < MaxReadbackAttempts)
                        {
                            // Stale content: read Unity's buffers again next frame
                            g_staleReadbacks++;
                            extracted = false;
                            retries.push_back(std::move(readback.request));
                        }
                        else if (g_staleWarnings++ < 20)
                        {
                            Log("scene: mesh " + std::to_string(readback.request.id) + " still doesn't match its bounds after " +
                                std::to_string(MaxReadbackAttempts) + " readbacks (" + staleDetail + "), used as is");
                        }
                    }
                    if (extracted)
                    {
                        for (int a = 0; a < AttributeCount; a++)
                        {
                            const int stream = readback.attributeStream[a];
                            if (stream == 0)
                            {
                                ExtractAttribute(readback.request, a, vertices.pData, vertexDesc.ByteWidth, geometry);
                            }
                            else if (stream > 0 && streamMapped[stream - 1])
                            {
                                D3D11_BUFFER_DESC streamDesc = {};
                                readback.streamStaging[stream - 1]->GetDesc(&streamDesc);
                                ExtractAttribute(readback.request, a, streams[stream - 1].pData, streamDesc.ByteWidth, geometry);
                            }
                        }
                        geometry.vertexData = readback.request.vertexData;
                        ready.push_back(std::move(geometry));
                    }

                    g_d3d11Context->Unmap(readback.indexStaging.Get(), 0);
                }
                g_d3d11Context->Unmap(readback.vertexStaging.Get(), 0);
            }
            unmapStreams();

            if (FAILED(hr))
                Log("scene: mesh " + std::to_string(readback.request.id) + " readback failed " + Hex(hr));

            g_readbacks.erase(g_readbacks.begin() + i);
        }
    }

    nvrhi::BufferHandle CreateStructuredBuffer(uint64_t bytes, uint32_t stride, bool uav, bool buildInput, nvrhi::ResourceStates state, const char* name)
    {
        return g_device->createBuffer(nvrhi::BufferDesc()
            .setByteSize(bytes)
            .setStructStride(stride)
            .setCanHaveUAVs(uav)
            .setIsAccelStructBuildInput(buildInput)
            .setInitialState(state)
            .setKeepInitialState(true)
            .setDebugName(name));
    }

    void StoreVertexData(const MeshGeometry& geometry, NativeMesh& mesh, bool motion = false);
    void EnsurePools();

    // The BLAS geometries of a skinned instance: one per submesh (its range of the indices), as GetGeometryBase expects
    std::vector<nvrhi::rt::GeometryDesc> SkinnedGeometries(const SkinnedMesh& mesh, nvrhi::IBuffer* posed)
    {
        std::vector<nvrhi::rt::GeometryDesc> geometries;
        for (const MeshGeometry::Range& range : mesh.geometry.ranges)
        {
            nvrhi::rt::GeometryTriangles triangles;
            triangles.setIndexBuffer(mesh.indices)
                .setIndexFormat(nvrhi::Format::R32_UINT)
                .setIndexOffset(static_cast<uint64_t>(range.indexStart) * 4)
                .setIndexCount(range.indexCount)
                .setVertexBuffer(posed)
                .setVertexFormat(nvrhi::Format::RGB32_FLOAT)
                .setVertexStride(12)
                .setVertexCount(mesh.vertexCount);
            // Not opaque, as the other meshes': instances without alpha cut materials are forced opaque (InstanceFlagsFor),
            // the others (DMagic's SIGINT dish, KSP/Alpha/Cutoff) are tested
            geometries.push_back(nvrhi::rt::GeometryDesc().setTriangles(triangles).setFlags(nvrhi::rt::GeometryFlags::NoDuplicateAnyHitInvocation));
        }
        return geometries;
    }

    // Skinned meshes and instances created from C#'s requests, then every instance with a new pose skinned and its
    // BLAS refit (rebuilt the first time and every SkinnedRebuildInterval refits)
    void UpdateSkinned()
    {
        for (SkinnedMeshData& data : g_pendingSkinnedMeshes)
        {
            SkinnedMesh mesh;
            mesh.vertexCount = data.vertexCount;
            mesh.indexCount = static_cast<uint32_t>(data.indices.size());

            // Bind pose normals: the mesh's, or smooth ones from its faces (Unity's front faces are clockwise)
            const size_t vertexCount = data.vertexCount;
            if (data.normals.size() != vertexCount * 3)
            {
                data.normals.assign(vertexCount * 3, 0.0f);
                for (size_t t = 0; t + 2 < data.indices.size(); t += 3)
                {
                    const uint32_t v[3] = { data.indices[t], data.indices[t + 1], data.indices[t + 2] };
                    const float* a = &data.positions[static_cast<size_t>(v[0]) * 3];
                    const float* b = &data.positions[static_cast<size_t>(v[1]) * 3];
                    const float* c = &data.positions[static_cast<size_t>(v[2]) * 3];
                    float e1[3] = { b[0] - a[0], b[1] - a[1], b[2] - a[2] }, e2[3] = { c[0] - a[0], c[1] - a[1], c[2] - a[2] };
                    float n[3] = { e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0] };
                    for (int k = 0; k < 3; k++)
                        for (int j = 0; j < 3; j++)
                            data.normals[static_cast<size_t>(v[k]) * 3 + j] += n[j];
                }
            }
            for (size_t v = 0; v < vertexCount; v++)
            {
                float* n = &data.normals[v * 3];
                float l = std::sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
                if (l > 1e-20f && std::isfinite(l)) { n[0] /= l; n[1] /= l; n[2] /= l; }
                else { n[0] = 0.0f; n[1] = 1.0f; n[2] = 0.0f; }
            }

            // The vertex data every instance starts from (StoreVertexData), its normals skinned with each pose
            if (data.ranges.empty())
                data.ranges.push_back({ 0, mesh.indexCount, 0, 0 });
            MeshGeometry& geometry = mesh.geometry;
            geometry.id = data.id;
            geometry.vertexData = true;
            geometry.vertexCount = data.vertexCount;
            geometry.positions = data.positions;
            geometry.indices = data.indices;
            geometry.uvs = std::move(data.uvs);
            geometry.uvs1 = std::move(data.uvs1);
            geometry.colors = std::move(data.colors);
            geometry.ranges = std::move(data.ranges);
            geometry.normals.resize(vertexCount);
            for (size_t v = 0; v < vertexCount; v++)
                geometry.normals[v] = EncodeOct16(data.normals[v * 3], data.normals[v * 3 + 1], data.normals[v * 3 + 2]);

            mesh.bindPositions = CreateStructuredBuffer(data.positions.size() * 4, 12, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bind positions");
            mesh.boneIndices = CreateStructuredBuffer(data.boneIndices.size() * 4, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bone indices");
            mesh.boneWeights = CreateStructuredBuffer(data.boneWeights.size() * 4, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bone weights");
            mesh.indices = CreateStructuredBuffer(data.indices.size() * 4, 4, false, true, nvrhi::ResourceStates::AccelStructBuildInput, "skinned indices");
            mesh.bindNormals = CreateStructuredBuffer(data.normals.size() * 4, 12, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bind normals");
            if (!mesh.bindPositions || !mesh.boneIndices || !mesh.boneWeights || !mesh.indices || !mesh.bindNormals) continue;

            g_commandList->writeBuffer(mesh.bindPositions, data.positions.data(), data.positions.size() * 4);
            g_commandList->writeBuffer(mesh.boneIndices, data.boneIndices.data(), data.boneIndices.size() * 4);
            g_commandList->writeBuffer(mesh.boneWeights, data.boneWeights.data(), data.boneWeights.size() * 4);
            g_commandList->writeBuffer(mesh.indices, data.indices.data(), data.indices.size() * 4);
            g_commandList->writeBuffer(mesh.bindNormals, data.normals.data(), data.normals.size() * 4);

            g_skinnedMeshes[data.id] = std::move(mesh);
        }
        g_pendingSkinnedMeshes.clear();

        for (size_t i = 0; i < g_pendingSkinnedInstances.size();)
        {
            const SkinnedInstanceRequest request = g_pendingSkinnedInstances[i];
            auto mesh = g_skinnedMeshes.find(request.meshId);
            if (mesh == g_skinnedMeshes.end() || request.boneCount <= 0)
            {
                Log("scene: skinned instance " + std::to_string(request.id) + " without its mesh " + std::to_string(request.meshId));
                g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
                continue;
            }

            SkinnedInstance instance;
            instance.meshId = request.meshId;
            instance.boneCount = static_cast<uint32_t>(request.boneCount);
            instance.bones = CreateStructuredBuffer(static_cast<uint64_t>(request.boneCount) * 48, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned bones");
            instance.prevBones = CreateStructuredBuffer(static_cast<uint64_t>(request.boneCount) * 48, 16, false, false, nvrhi::ResourceStates::ShaderResource, "skinned previous bones");
            instance.posed = CreateStructuredBuffer(static_cast<uint64_t>(mesh->second.vertexCount) * 12, 12, true, true, nvrhi::ResourceStates::UnorderedAccess, "skinned posed vertices");

            if (instance.bones && instance.prevBones && instance.posed)
            {
                // Bindings with the vertex data pool made before each dispatch (the pool grows)
                nvrhi::rt::AccelStructDesc desc;
                desc.setDebugName("skinned " + std::to_string(request.id));
                desc.setBuildFlags(nvrhi::rt::AccelStructBuildFlags::AllowUpdate | nvrhi::rt::AccelStructBuildFlags::PreferFastBuild);
                for (const nvrhi::rt::GeometryDesc& geometry : SkinnedGeometries(mesh->second, instance.posed))
                    desc.addBottomLevelGeometry(geometry);
                instance.blas = g_device->createAccelStruct(desc);
            }

            if (instance.blas)
            {
                g_skinnedInstances[request.id] = instance;

                // Its own vertex data, the bind pose's until its first pose
                NativeMesh& data = g_skinnedVertexData[request.id];
                if (data.dataCount > 0)
                {
                    ReleaseMeshVertexData(data);
                    InvalidateGeometryInfos();
                }
                data = NativeMesh();
                StoreVertexData(mesh->second.geometry, data, true);
            }

            g_pendingSkinnedInstances.erase(g_pendingSkinnedInstances.begin() + i);
        }

        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            for (auto& pose : g_poses)
                g_framePoses[pose.first].swap(pose.second);
            g_poses.clear();
        }

        if (!g_framePoses.empty()) BeginSection(GpuSkinning);
        for (auto& pose : g_framePoses)
        {
            auto found = g_skinnedInstances.find(pose.first);
            if (found == g_skinnedInstances.end()) continue;

            SkinnedInstance& instance = found->second;
            auto meshFound = g_skinnedMeshes.find(instance.meshId);
            if (meshFound == g_skinnedMeshes.end() || pose.second.size() != static_cast<size_t>(instance.boneCount) * 12) continue;
            const SkinnedMesh& mesh = meshFound->second;

            static int badPoseWarnings = 0;
            if (!IsSane(pose.second.data(), pose.second.size(), 1e7f))
            {
                if (badPoseWarnings++ < 10)
                    Log("scene: skinned instance " + std::to_string(pose.first) + " has non-finite or huge bone matrices, pose skipped");
                continue;
            }

            // 3x4 matrices as rows of float4: same layout. The pose before it kept for the motion (none before the first)
            const uint64_t boneBytes = pose.second.size() * 4;
            if (instance.hasPose) g_commandList->copyBuffer(instance.prevBones, 0, instance.bones, 0, boneBytes);
            g_commandList->writeBuffer(instance.bones, pose.second.data(), boneBytes);
            if (!instance.hasPose) g_commandList->copyBuffer(instance.prevBones, 0, instance.bones, 0, boneBytes);
            instance.hasPose = true;

            // Bindings with the current vertex data pool
            EnsurePools();
            if (!instance.bindings || instance.bindingsPool != g_vertexDataPool.buffer.Get())
            {
                if (instance.bindings) Retire(instance.bindings);
                instance.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(0, mesh.bindPositions))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(1, mesh.boneIndices))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, mesh.boneWeights))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(3, instance.bones))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(4, mesh.bindNormals))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(5, mesh.indices))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(6, instance.prevBones))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_UAV(0, instance.posed))
                    .addItem(nvrhi::BindingSetItem::TypedBuffer_UAV(1, g_vertexDataPool.buffer, g_vertexDataPool.format))
                    .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(SkinningConstants))),
                    g_skinningLayout);
                instance.bindingsPool = instance.bindings ? g_vertexDataPool.buffer.Get() : nullptr;
            }
            if (!instance.bindings) continue;

            // The normals into its vertex data, when it has its slice of the pool
            SkinningConstants constants = { mesh.vertexCount, instance.boneCount, 0, 0, 0, 0, 0, 0 };
            auto data = g_skinnedVertexData.find(pose.first);
            if (data != g_skinnedVertexData.end() && data->second.dataCount > 0)
            {
                const uint32_t attributes = data->second.dataLayout >> 8;
                constants.triangleCount = mesh.indexCount / 3;
                constants.dataStart = data->second.dataOffset;
                constants.stride = data->second.dataLayout & 0xFF;
                constants.normalsOffset = ((attributes & VertexHasUv0) ? 3 : 0) + ((attributes & VertexHasUv1) ? 3 : 0);
                if (attributes & VertexHasMotion)
                    constants.motionOffset = constants.normalsOffset + ((attributes & VertexHasColors) ? 3 : 2);
            }

            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_skinningPipeline).addBindingSet(instance.bindings));
            g_commandList->setPushConstants(&constants, sizeof(constants));
            g_commandList->dispatch((std::max(mesh.vertexCount, constants.triangleCount) + 63) / 64);

            std::vector<nvrhi::rt::GeometryDesc> geometries = SkinnedGeometries(mesh, instance.posed);

            auto flags = nvrhi::rt::AccelStructBuildFlags::AllowUpdate | nvrhi::rt::AccelStructBuildFlags::PreferFastBuild;
            if (instance.built && instance.refits < SkinnedRebuildInterval && g_skinnedRefit.load())
            {
                flags = flags | nvrhi::rt::AccelStructBuildFlags::PerformUpdate;
                instance.refits++;
                g_frameRefits++;
            }
            else
            {
                instance.refits = 0;
                g_frameRebuilds++;
            }

            g_commandList->buildBottomLevelAccelStruct(instance.blas, geometries.data(), geometries.size(), flags);
            instance.built = true;
            g_framePosed++;
        }
        if (!g_framePoses.empty()) EndSection(GpuSkinning);
        g_framePoses.clear();
    }

    // A slice of a pool, growing it (GPU copy into a larger buffer, the old one retired) when it's full. Offsets stay
    // valid across growth, BLASes don't reference the pools.
    bool AllocatePool(GeometryPool& pool, uint32_t count, uint32_t& offset)
    {
        if (pool.allocator.Allocate(count, offset))
            return true;

        uint32_t capacity = std::max(pool.allocator.capacity, 1u << 16);
        while (capacity < pool.allocator.capacity + count) capacity *= 2;
        if (capacity == pool.allocator.capacity) capacity *= 2;

        nvrhi::BufferHandle buffer = g_device->createBuffer(nvrhi::BufferDesc()
            .setByteSize(static_cast<uint64_t>(capacity) * pool.elementSize)
            .setFormat(pool.format)
            .setCanHaveTypedViews(true)
            .setCanHaveUAVs(true) // skinned instances' normals (Skinning.hlsl)
            .setInitialState(nvrhi::ResourceStates::ShaderResource)
            .setKeepInitialState(true)
            .setDebugName(pool.name));
        if (!buffer) return false;

        if (pool.buffer)
        {
            g_commandList->copyBuffer(buffer, 0, pool.buffer, 0, static_cast<uint64_t>(pool.allocator.capacity) * pool.elementSize);
            Retire(pool.buffer);
        }

        pool.buffer = buffer;
        pool.allocator.Grow(capacity);
        g_bindingsVersion++;
        return pool.allocator.Allocate(count, offset);
    }

    // UVs, normals and colors of a mesh into the vertex data pool, per triangle in index order, the triangles of each BLAS
    // geometry back to back: a hit reads its triangle's data in one place, without an index lookup. Per triangle, what
    // the mesh has, in this order: the corners' UV0 (half2, 3 uints), their UV1 (3 uints), then 16 bit values two per
    // uint: their normals (oct16, always: face normals without) and their colors (RGB565). The layout (stride and what's
    // there) goes in the mesh's geometry infos. motion (skinned instances): then the corners' motion since the previous
    // pose (half3 each, 2 uints, written by Skinning.hlsl, 0 here).
    void StoreVertexData(const MeshGeometry& geometry, NativeMesh& mesh, bool motion)
    {
        if (!geometry.vertexData || geometry.indices.empty()) return;

        size_t triangles = 0;
        for (const MeshGeometry::Range& range : geometry.ranges)
            triangles += range.indexCount / 3;
        if (triangles == 0) return;

        const bool hasUv0 = !geometry.uvs.empty(), hasUv1 = !geometry.uvs1.empty(), hasColors = !geometry.colors.empty();
        const uint32_t shorts = hasColors ? 6 : 3;
        const uint32_t stride = (hasUv0 ? 3 : 0) + (hasUv1 ? 3 : 0) + (shorts + 1) / 2 + (motion ? 6 : 0);
        const uint32_t layout = stride | ((hasUv0 ? VertexHasUv0 : 0) | (hasUv1 ? VertexHasUv1 : 0) | (hasColors ? VertexHasColors : 0) |
                                          (motion ? VertexHasMotion : 0)) << 8;

        std::vector<uint32_t> data(triangles * stride);
        std::vector<uint32_t> rangeData;
        std::vector<std::array<float, 2>> rangeUvDensity;
        size_t t = 0;

        // Area of a triangle in UV space (half2 corners)
        auto uvArea = [](const std::vector<uint32_t>& uvs, const uint32_t* v)
        {
            float u[3], w[3];
            for (int k = 0; k < 3; k++) { u[k] = HalfToFloat(static_cast<uint16_t>(uvs[v[k]])); w[k] = HalfToFloat(static_cast<uint16_t>(uvs[v[k]] >> 16)); }
            float area = 0.5f * std::fabs((u[1] - u[0]) * (w[2] - w[0]) - (u[2] - u[0]) * (w[1] - w[0]));
            return std::isfinite(area) ? area : 0.0f;
        };

        for (const MeshGeometry::Range& range : geometry.ranges)
        {
            rangeData.push_back(static_cast<uint32_t>(t * stride));
            double worldArea = 0.0, uv0Area = 0.0, uv1Area = 0.0;
            for (uint32_t p = 0; p < range.indexCount / 3; p++, t++)
            {
                uint32_t v[3];
                for (int k = 0; k < 3; k++)
                    v[k] = range.baseVertex + geometry.indices[range.indexStart + p * 3 + k];

                {
                    const float* a = &geometry.positions[static_cast<size_t>(v[0]) * 3];
                    const float* b = &geometry.positions[static_cast<size_t>(v[1]) * 3];
                    const float* c = &geometry.positions[static_cast<size_t>(v[2]) * 3];
                    float e1[3] = { b[0] - a[0], b[1] - a[1], b[2] - a[2] }, e2[3] = { c[0] - a[0], c[1] - a[1], c[2] - a[2] };
                    float x = e1[1] * e2[2] - e1[2] * e2[1], y = e1[2] * e2[0] - e1[0] * e2[2], z = e1[0] * e2[1] - e1[1] * e2[0];
                    worldArea += 0.5 * std::sqrt(static_cast<double>(x) * x + static_cast<double>(y) * y + static_cast<double>(z) * z);
                    if (hasUv0) uv0Area += uvArea(geometry.uvs, v);
                    if (hasUv1) uv1Area += uvArea(geometry.uvs1, v);
                }

                uint16_t values[6] = {};
                if (!geometry.normals.empty())
                {
                    for (int k = 0; k < 3; k++) values[k] = geometry.normals[v[k]];
                }
                else
                {
                    // Unity's front faces are clockwise: (b - a) x (c - a) points out of them
                    const float* a = &geometry.positions[static_cast<size_t>(v[0]) * 3];
                    const float* b = &geometry.positions[static_cast<size_t>(v[1]) * 3];
                    const float* c = &geometry.positions[static_cast<size_t>(v[2]) * 3];
                    float e1[3] = { b[0] - a[0], b[1] - a[1], b[2] - a[2] }, e2[3] = { c[0] - a[0], c[1] - a[1], c[2] - a[2] };
                    values[0] = values[1] = values[2] = EncodeOct16(e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]);
                }
                if (hasColors)
                    for (int k = 0; k < 3; k++) values[3 + k] = geometry.colors[v[k]];

                uint32_t* out = &data[t * stride];
                if (hasUv0)
                    for (int k = 0; k < 3; k++) *out++ = geometry.uvs[v[k]];
                if (hasUv1)
                    for (int k = 0; k < 3; k++) *out++ = geometry.uvs1[v[k]];
                for (uint32_t k = 0; k < shorts; k += 2)
                    *out++ = values[k] | (k + 1 < shorts ? static_cast<uint32_t>(values[k + 1]) << 16 : 0u);
            }

            // UV units per meter: the square root of the UV area per world area, over the geometry
            auto density = [worldArea](double uv) { return worldArea > 1e-12 ? static_cast<float>(std::sqrt(uv / worldArea)) : 0.0f; };
            rangeUvDensity.push_back({ density(uv0Area), density(uv1Area) });
        }

        uint32_t offset;
        if (!AllocatePool(g_vertexDataPool, static_cast<uint32_t>(data.size()), offset)) return;
        g_commandList->writeBuffer(g_vertexDataPool.buffer, data.data(), data.size() * 4, static_cast<uint64_t>(offset) * 4);

        mesh.dataOffset = offset;
        mesh.dataCount = static_cast<uint32_t>(data.size());
        mesh.dataLayout = layout;
        mesh.rangeData = std::move(rangeData);
        mesh.rangeUvDensity = std::move(rangeUvDensity);
        mesh.ranges = geometry.ranges;
        mesh.hasUvs = hasUv0;
        g_forceTlasRebuild = true;
    }

    void UploadTextures(const std::vector<TextureData>& ready)
    {
        for (const TextureData& data : ready)
        {
            if (data.format == nvrhi::Format::UNKNOWN || data.mips.empty())
            {
                g_textures[data.id] = {};
                g_forceTlasRebuild = true;
                continue;
            }

            nvrhi::TextureHandle texture = g_device->createTexture(nvrhi::TextureDesc()
                .setWidth(data.width)
                .setHeight(data.height)
                .setMipLevels(static_cast<uint32_t>(data.mips.size()))
                .setFormat(data.format)
                .setInitialState(nvrhi::ResourceStates::ShaderResource)
                .setKeepInitialState(true)
                .setDebugName("material texture " + std::to_string(data.id)));
            if (!texture)
            {
                g_textures[data.id] = {};
                continue;
            }

            uint32_t slot;
            if (!g_freeTextureSlots.empty())
            {
                slot = g_freeTextureSlots.back();
                g_freeTextureSlots.pop_back();
            }
            else if (g_textureSlotNext < TextureTableCapacity)
            {
                slot = g_textureSlotNext++;
            }
            else
            {
                Log("scene: texture table full, texture " + std::to_string(data.id) + " not used");
                g_textures[data.id] = {};
                continue;
            }

            uint64_t bytes = 0;
            for (size_t m = 0; m < data.mips.size(); m++)
            {
                g_commandList->writeTexture(texture, 0, static_cast<uint32_t>(m), data.mips[m].data(), data.rowPitches[m]);
                bytes += data.mips[m].size();
            }
            g_device->writeDescriptorTable(g_textureTable, nvrhi::BindingSetItem::Texture_SRV(slot, texture));

            g_textures[data.id] = { texture, slot, bytes };
            g_newTextures.push_back(texture);
            g_forceTlasRebuild = true;
        }
    }

    // The first geometry info: instances without vertex data (InstanceContributionToHitGroupIndex 0)
    void EnsureNoDataInfo()
    {
        if (!g_geometryInfos.empty()) return;
        GeometryInfo info = {};
        info.dataStart = info.alphaSlot = info.albedoSlot = info.albedo2Slot = info.maskSlot = ~0u;
        info.st[0] = info.st[1] = 1.0f;
        info.color[0] = info.color[1] = info.color[2] = 0.5f;
        info.color[3] = 1.0f;
        g_geometryInfos.push_back(info);
        g_geometryDirty = true;
    }

    // Geometry infos of a mesh used with a material set (-1: none), one per BLAS geometry: its vertex data and material.
    // False (base 0, the no data info) without vertex data, or while a texture of the set is on its way (retried at the
    // next build). alphaTested: some geometry has an alpha test texture, the instance can't be forced opaque.
    bool GetGeometryBase(int meshId, const NativeMesh& mesh, int materialSet, uint32_t& base, bool& alphaTested)
    {
        base = 0;
        alphaTested = false;

        uint64_t key = (static_cast<uint64_t>(static_cast<uint32_t>(meshId)) << 32) | static_cast<uint32_t>(materialSet);
        auto found = g_geometryBases.find(key);
        if (found != g_geometryBases.end())
        {
            base = found->second.base;
            alphaTested = found->second.alphaTested;
            return true;
        }

        if (mesh.dataCount == 0) return false;

        const std::vector<MaterialEntry>* entries = nullptr;
        if (materialSet >= 0)
        {
            auto set = g_materialSets.find(materialSet);
            if (set == g_materialSets.end()) return false;
            for (const MaterialEntry& entry : set->second)
            {
                if (entry.textureId >= 0 && g_textures.find(entry.textureId) == g_textures.end()) return false;
                for (int32_t id : { entry.albedoTextureId, entry.albedo2TextureId, entry.maskTextureId, entry.specularTextureId, entry.emissiveTextureId })
                    if (id >= 0 && g_textures.find(id) == g_textures.end()) return false;
            }
            entries = &set->second;
        }

        // A texture that couldn't be used is there without a slot
        auto slotOf = [](int32_t id) { auto texture = g_textures.find(id); return texture != g_textures.end() ? texture->second.slot : ~0u; };

        EnsureNoDataInfo();
        base = static_cast<uint32_t>(g_geometryInfos.size());
        for (size_t r = 0; r < mesh.ranges.size(); r++)
        {
            GeometryInfo info = {};
            info.dataStart = mesh.dataOffset + mesh.rangeData[r];
            info.dataLayout = mesh.dataLayout;
            info.uvDensity[0] = mesh.rangeUvDensity[r][0];
            info.uvDensity[1] = mesh.rangeUvDensity[r][1];
            info.alphaSlot = info.albedoSlot = info.albedo2Slot = info.maskSlot = info.specularSlot = info.emissiveSlot = ~0u;
            info.st[0] = info.st[1] = 1.0f;
            info.color[0] = info.color[1] = info.color[2] = info.color[3] = 1.0f;

            uint32_t submesh = mesh.ranges[r].submesh;
            if (entries && submesh < entries->size())
            {
                const MaterialEntry& entry = (*entries)[submesh];
                memcpy(info.st, entry.st, sizeof(info.st));
                memcpy(info.color, entry.color, sizeof(info.color));
                info.flags = entry.flags;
                memcpy(info.st2, entry.st2, sizeof(info.st2));
                memcpy(info.color2, entry.color2, sizeof(info.color2));
                memcpy(info.maskSt, entry.maskSt, sizeof(info.maskSt));
                memcpy(info.specularSt, entry.specularSt, sizeof(info.specularSt));
                memcpy(info.emissiveSt, entry.emissiveSt, sizeof(info.emissiveSt));
                memcpy(info.specular, entry.specular, sizeof(info.specular));
                memcpy(info.emissive, entry.emissive, sizeof(info.emissive));
                if (entry.specularTextureId >= 0)
                    info.specularSlot = slotOf(entry.specularTextureId);
                if (entry.emissiveTextureId >= 0)
                    info.emissiveSlot = slotOf(entry.emissiveTextureId);
                if (entry.albedoTextureId >= 0)
                    info.albedoSlot = slotOf(entry.albedoTextureId);
                if (entry.albedo2TextureId >= 0)
                    info.albedo2Slot = slotOf(entry.albedo2TextureId);
                if (entry.maskTextureId >= 0)
                    info.maskSlot = slotOf(entry.maskTextureId);
                if (entry.textureId >= 0 && mesh.hasUvs)
                {
                    info.alphaSlot = slotOf(entry.textureId);
                    info.cutoff = entry.cutoff;
                    alphaTested |= info.alphaSlot != ~0u;
                }
            }
            g_geometryInfos.push_back(info);
        }

        g_geometryBases[key] = { base, alphaTested };
        g_geometryDirty = true;
        return true;
    }

    // Uploads the geometry infos (and makes sure the buffer exists for the bindings)
    void UploadGeometryInfos()
    {
        if (!g_geometryDirty && g_geometryBuffer) return;
        g_geometryDirty = false;
        EnsureNoDataInfo();

        size_t count = std::max<size_t>(g_geometryInfos.size(), 1);
        if (!g_geometryBuffer || count > g_geometryCapacity)
        {
            size_t capacity = std::max<size_t>(g_geometryCapacity, 1024);
            while (capacity < count) capacity *= 2;

            Retire(g_geometryBuffer);
            g_geometryBuffer = CreateStructuredBuffer(capacity * sizeof(GeometryInfo), sizeof(GeometryInfo), false, false,
                                                      nvrhi::ResourceStates::ShaderResource, "alpha geometry infos");
            g_geometryCapacity = g_geometryBuffer ? capacity : 0;
            g_bindingsVersion++;
        }

        if (g_geometryBuffer && !g_geometryInfos.empty())
            g_commandList->writeBuffer(g_geometryBuffer, g_geometryInfos.data(), g_geometryInfos.size() * sizeof(GeometryInfo));
    }

    // The pool has to exist for the bindings, even empty
    void EnsurePools()
    {
        uint32_t offset;
        if (!g_vertexDataPool.buffer && AllocatePool(g_vertexDataPool, 1, offset)) g_vertexDataPool.allocator.Free(offset, 1);
    }

    // D3D12 side: BLAS builds for the meshes read back, then the TLAS from the latest instance list
    // Previous transform of an instance key, or the current one (new instance: no motion)
    const float* PreviousTransform(int32_t key, const float* current)
    {
        if (g_prevStill) return current;
        auto previous = g_generationPrevTransforms.find(key);
        return previous != g_generationPrevTransforms.end() ? previous->second.data() : current;
    }

    void UploadPrevTransforms()
    {
        size_t count = std::max<size_t>(g_prevTransformData.size() / 12, 1);
        if (!g_prevTransformBuffer || count > g_prevTransformCapacity)
        {
            size_t capacity = std::max<size_t>(g_prevTransformCapacity, 1024);
            while (capacity < count) capacity *= 2;

            Retire(g_prevTransformBuffer);
            g_prevTransformBuffer = CreateStructuredBuffer(capacity * 48, 16, false, false, nvrhi::ResourceStates::ShaderResource, "previous transforms");
            g_prevTransformCapacity = g_prevTransformBuffer ? capacity : 0;
            g_bindingsVersion++;
        }

        if (g_prevTransformBuffer && !g_prevTransformData.empty())
            g_commandList->writeBuffer(g_prevTransformBuffer, g_prevTransformData.data(), g_prevTransformData.size() * sizeof(float));
    }

    void UploadInstanceEmissive()
    {
        size_t count = std::max<size_t>(g_instanceEmissiveData.size() / 4, 1);
        if (!g_instanceEmissiveBuffer || count > g_instanceEmissiveCapacity)
        {
            size_t capacity = std::max<size_t>(g_instanceEmissiveCapacity, 1024);
            while (capacity < count) capacity *= 2;

            Retire(g_instanceEmissiveBuffer);
            g_instanceEmissiveBuffer = CreateStructuredBuffer(capacity * 16, 16, false, false, nvrhi::ResourceStates::ShaderResource, "instance emission");
            g_instanceEmissiveCapacity = g_instanceEmissiveBuffer ? capacity : 0;
            g_bindingsVersion++;
        }

        if (g_instanceEmissiveBuffer && !g_instanceEmissiveData.empty())
            g_commandList->writeBuffer(g_instanceEmissiveBuffer, g_instanceEmissiveData.data(), g_instanceEmissiveData.size() * sizeof(float));
    }

    void BuildScene(const std::vector<MeshGeometry>& ready, const std::vector<TextureData>& readyTextures, int view, uint64_t wantedGeneration)
    {
        EnsurePools();
        UploadTextures(readyTextures);

        if (!ready.empty()) BeginSection(GpuMeshBuilds);
        for (const MeshGeometry& geometry : ready)
        {
            const uint64_t vertexBytes = geometry.positions.size() * sizeof(float);
            const uint64_t indexBytes = geometry.indices.size() * sizeof(uint32_t);

            nvrhi::BufferHandle vertexBuffer = g_device->createBuffer(nvrhi::BufferDesc()
                .setByteSize(vertexBytes)
                .setIsAccelStructBuildInput(true)
                .setInitialState(nvrhi::ResourceStates::AccelStructBuildInput)
                .setKeepInitialState(true)
                .setDebugName("mesh vertices"));
            nvrhi::BufferHandle indexBuffer = g_device->createBuffer(nvrhi::BufferDesc()
                .setByteSize(indexBytes)
                .setIsAccelStructBuildInput(true)
                .setInitialState(nvrhi::ResourceStates::AccelStructBuildInput)
                .setKeepInitialState(true)
                .setDebugName("mesh indices"));
            if (!vertexBuffer || !indexBuffer) continue;

            g_commandList->writeBuffer(vertexBuffer, geometry.positions.data(), vertexBytes);
            g_commandList->writeBuffer(indexBuffer, geometry.indices.data(), indexBytes);

            nvrhi::rt::AccelStructDesc desc;
            desc.setDebugName("mesh " + std::to_string(geometry.id));
            desc.setBuildFlags(nvrhi::rt::AccelStructBuildFlags::PreferFastTrace);

            for (const MeshGeometry::Range& range : geometry.ranges)
            {
                nvrhi::rt::GeometryTriangles triangles;
                triangles.setIndexBuffer(indexBuffer)
                    .setIndexFormat(nvrhi::Format::R32_UINT)
                    .setIndexOffset(static_cast<uint64_t>(range.indexStart) * sizeof(uint32_t))
                    .setIndexCount(range.indexCount)
                    .setVertexBuffer(vertexBuffer)
                    .setVertexFormat(nvrhi::Format::RGB32_FLOAT)
                    .setVertexOffset(static_cast<uint64_t>(range.baseVertex) * 12)
                    .setVertexStride(12)
                    .setVertexCount(geometry.vertexCount - range.baseVertex);

                // Not opaque: instances without alpha cut materials are forced opaque (fast path), the others are tested
                desc.addBottomLevelGeometry(nvrhi::rt::GeometryDesc().setTriangles(triangles).setFlags(nvrhi::rt::GeometryFlags::NoDuplicateAnyHitInvocation));
            }

            nvrhi::rt::AccelStructHandle blas = g_device->createAccelStruct(desc);
            if (!blas) continue;

            g_commandList->buildBottomLevelAccelStruct(blas, desc.bottomLevelGeometries.data(), desc.bottomLevelGeometries.size(), desc.buildFlags);

            NativeMesh& mesh = g_meshes[geometry.id];
            mesh.blas = blas;
            mesh.geometryBytes = vertexBytes + indexBytes;
            mesh.blasBytes = AccelStructBytes(blas);
            for (size_t v = 0; v + 2 < geometry.positions.size(); v += 3)
            {
                const float* position = &geometry.positions[v];
                mesh.radius = std::max(mesh.radius, std::sqrt(position[0] * position[0] + position[1] * position[1] + position[2] * position[2]));
            }
            StoreVertexData(geometry, mesh);
            g_blasBytes += vertexBytes + indexBytes;
            g_frameBlasBuilds++;
        }
        if (!ready.empty()) EndSection(GpuMeshBuilds);

        UpdateSkinned();

        uint64_t generation;
        float camera[3];
        {
            std::lock_guard<std::mutex> lock(g_sceneMutex);
            generation = g_instancesGeneration;
            const std::vector<InstanceData>* list = &g_instances;
            if (wantedGeneration != 0)
            {
                for (const auto& entry : g_instanceHistory)
                    if (entry.first == wantedGeneration)
                    {
                        generation = entry.first;
                        list = &entry.second;
                        break;
                    }
            }
            // Never back to an older list than the one built (events run in order, this is only a safety)
            if (g_tlasGeneration != ~0ull && generation < g_tlasGeneration)
                generation = g_tlasGeneration;
            else if (generation != g_tlasGeneration)
                g_frameInstances = *list;
            memcpy(camera, g_cameraPosition, sizeof(camera));
        }

        // Rebuilt for every new instance list, and once more when new BLASes or alpha data arrive with an unchanged list
        if (generation == g_tlasGeneration && ready.empty() && g_tlas && !g_forceTlasRebuild)
        {
            UploadGeometryInfos();

            // Same instance list as the last build. Another view of the same frame: keeps the previous transforms of the
            // build. The same view again: a frame without a new list, nothing moved since.
            const uint32_t viewBit = view >= 0 && view < 32 ? (1u << view) : 0u;
            const bool sameView = (g_tlasViewsUsed & viewBit) != 0;
            g_tlasViewsUsed |= viewBit;
            if (sameView && !g_prevTransformsStill)
            {
                g_prevTransformData.clear();
                for (const auto& desc : g_instanceDescs)
                    g_prevTransformData.insert(g_prevTransformData.end(), desc.transform, desc.transform + 12);
                UploadPrevTransforms();
                g_prevTransformsStill = true;
            }
            return;
        }
        {
            const uint32_t viewBit = view >= 0 && view < 32 ? (1u << view) : 0u;
            const bool sameGeneration = generation == g_tlasGeneration && g_tlas != nullptr;
            g_prevStill = sameGeneration && (g_tlasViewsUsed & viewBit) != 0;
            if (!sameGeneration)
                g_generationPrevTransforms.swap(g_lastTransforms); // g_lastTransforms is rebuilt below
            g_tlasViewsUsed = sameGeneration ? (g_tlasViewsUsed | viewBit) : viewBit;
        }
        g_tlasGeneration = generation;
        g_forceTlasRebuild = false;

        g_instanceDescs.clear();
        g_tlasInputsBuilding.clear();
        g_prevTransformData.clear();
        g_instanceEmissiveData.clear();
        g_lastTransformsBuilding.clear();
        g_tlasMissingBlas = 0;
        g_tlasScatterInstances = 0;
        g_tlasClutterInstances = 0;
        g_tlasDroppedInstances = 0;
        const uint32_t clutterLimit = static_cast<uint32_t>(std::max(0, g_clutterLimit.load()));
        const float scatterMinSize = g_scatterMinSize.load();
        for (size_t input = 0; input < g_frameInstances.size(); input++)
        {
            const InstanceData& instance = g_frameInstances[input];

            // Parallax scatter group: the quad's transform times each instance's quad relative matrix
            auto scatter = g_scatterGroups.find(instance.meshId);
            if (scatter != g_scatterGroups.end())
            {
                auto mesh = g_meshes.find(scatter->second.meshId);
                if (mesh == g_meshes.end() || !IsSane(instance.transform, 12, 1e7f))
                {
                    g_tlasMissingBlas++;
                    continue;
                }

                uint32_t geometryBase = 0;
                bool alphaTested = false;
                GetGeometryBase(scatter->second.meshId, mesh->second, scatter->second.materialSet, geometryBase, alphaTested);

                const float* g = instance.transform;
                const float* gPrev = PreviousTransform(instance.key, g);
                std::copy(g, g + 12, g_lastTransformsBuilding[instance.key].begin());
                const std::vector<float>& locals = scatter->second.locals;
                const std::vector<float>& scales = scatter->second.scales;
                const float diameter = 2.0f * mesh->second.radius;
                const bool clutter = scatter->second.cullDistance > 0.0f;
                const float cullDistance = g_clutterDistance.load();
                for (size_t k = 0; k + 12 <= locals.size(); k += 12)
                {
                    if (diameter * scales[k / 12] < scatterMinSize)
                        continue;

                    const float* l = &locals[k];
                    float m[12];
                    for (int i = 0; i < 3; i++)
                    {
                        for (int j = 0; j < 4; j++)
                            m[i * 4 + j] = g[i * 4 + 0] * l[0 * 4 + j] + g[i * 4 + 1] * l[1 * 4 + j] + g[i * 4 + 2] * l[2 * 4 + j];
                        m[i * 4 + 3] += g[i * 4 + 3];
                    }

                    // Ground clutter: around the camera only, within its own budget
                    if (clutter)
                    {
                        float dx = m[3] - camera[0], dy = m[7] - camera[1], dz = m[11] - camera[2];
                        if (dx * dx + dy * dy + dz * dz > cullDistance * cullDistance)
                            continue;
                        if (g_tlasClutterInstances >= clutterLimit)
                        {
                            g_tlasDroppedInstances++;
                            continue;
                        }
                    }

                    if (g_instanceDescs.size() >= MaxTlasInstances)
                    {
                        g_tlasDroppedInstances++;
                        continue;
                    }
                    if (clutter) g_tlasClutterInstances++;

                    nvrhi::rt::InstanceDesc desc;
                    desc.setTransform(m)
                        .setInstanceMask(InstanceMaskOf(instance.mask))
                        .setInstanceID(instance.mask & 0xFFFFFF)
                        .setInstanceContributionToHitGroupIndex(geometryBase)
                        .setFlags(InstanceFlagsFor(instance.mask, alphaTested))
                        .setBLAS(mesh->second.blas);
                    g_instanceDescs.push_back(desc);

                    float prev[12];
                    for (int i = 0; i < 3; i++)
                    {
                        for (int j = 0; j < 4; j++)
                            prev[i * 4 + j] = gPrev[i * 4 + 0] * l[0 * 4 + j] + gPrev[i * 4 + 1] * l[1 * 4 + j] + gPrev[i * 4 + 2] * l[2 * 4 + j];
                        prev[i * 4 + 3] += gPrev[i * 4 + 3];
                    }
                    g_prevTransformData.insert(g_prevTransformData.end(), prev, prev + 12);
                    g_instanceEmissiveData.insert(g_instanceEmissiveData.end(), instance.emissive, instance.emissive + 4);
                    g_tlasInputsBuilding.push_back(static_cast<int32_t>(input));
                    g_tlasScatterInstances++;
                }
                continue;
            }

            static int badTransformWarnings = 0;
            if (!IsSane(instance.transform, 12, 1e7f))
            {
                if (badTransformWarnings++ < 10)
                    Log("scene: instance of mesh " + std::to_string(instance.meshId) + " has a non-finite or huge transform, skipped");
                continue;
            }

            nvrhi::rt::IAccelStruct* blas = nullptr;
            uint32_t geometryBase = 0;
            bool alphaTested = false;
            // A mesh registered again uses the mesh it replaces until its own BLAS is built
            int meshId = instance.meshId;
            auto mesh = g_meshes.find(meshId);
            for (int hops = 0; mesh == g_meshes.end() && hops < 4; hops++)
            {
                auto fallback = g_meshFallbacks.find(meshId);
                if (fallback == g_meshFallbacks.end()) break;
                meshId = fallback->second;
                mesh = g_meshes.find(meshId);
            }
            if (mesh != g_meshes.end())
            {
                blas = mesh->second.blas;
                GetGeometryBase(meshId, mesh->second, instance.materialSet, geometryBase, alphaTested);
            }
            else
            {
                auto skinned = g_skinnedInstances.find(instance.meshId);
                if (skinned != g_skinnedInstances.end() && skinned->second.built)
                {
                    blas = skinned->second.blas;
                    // Its own vertex data (skinned normals) with the renderer's materials, alpha tested as the others
                    auto data = g_skinnedVertexData.find(instance.meshId);
                    if (data != g_skinnedVertexData.end())
                        GetGeometryBase(instance.meshId, data->second, instance.materialSet, geometryBase, alphaTested);
                }
            }

            if (!blas)
            {
                g_tlasMissingBlas++; // still being read back, or no pose yet
                continue;
            }

            nvrhi::rt::InstanceDesc desc;
            desc.setTransform(instance.transform)
                .setInstanceMask(InstanceMaskOf(instance.mask))
                .setInstanceID(instance.mask & 0xFFFFFF) // category (read back by the world debug view), Helpers.hlsli's flags
                .setInstanceContributionToHitGroupIndex(geometryBase) // geometry infos, see GeometryData.hlsli
                .setFlags(InstanceFlagsFor(instance.mask, alphaTested))
                .setBLAS(blas);
            g_instanceDescs.push_back(desc);

            const float* prev = PreviousTransform(instance.key, instance.transform);
            g_prevTransformData.insert(g_prevTransformData.end(), prev, prev + 12);
            g_instanceEmissiveData.insert(g_instanceEmissiveData.end(), instance.emissive, instance.emissive + 4);
            std::copy(instance.transform, instance.transform + 12, g_lastTransformsBuilding[instance.key].begin());
            g_tlasInputsBuilding.push_back(static_cast<int32_t>(input));
        }

        {
            std::lock_guard<std::mutex> lock(g_tlasInputsMutex);
            g_tlasInputs.swap(g_tlasInputsBuilding);
            g_tlasInputsGeneration = generation;
        }

        UploadGeometryInfos();
        g_lastTransforms.swap(g_lastTransformsBuilding);

        // Other instances past the limit (scatters already stopped at it)
        if (g_instanceDescs.size() > MaxTlasInstances)
        {
            g_tlasDroppedInstances += static_cast<uint32_t>(g_instanceDescs.size() - MaxTlasInstances);
            g_instanceDescs.resize(MaxTlasInstances);
            g_tlasInputsBuilding.resize(MaxTlasInstances);
            g_prevTransformData.resize(MaxTlasInstances * 12);
            g_instanceEmissiveData.resize(MaxTlasInstances * 4);
        }

        UploadPrevTransforms();
        UploadInstanceEmissive();
        g_prevTransformsStill = false;

        static int droppedWarnings = 0;
        if (g_tlasDroppedInstances > 0 && droppedWarnings++ % 600 == 0)
            Log("scene: TLAS limited to " + std::to_string(MaxTlasInstances) + " instances, " + std::to_string(g_tlasDroppedInstances) +
                " left out (raise parallaxMinScatterSize?)");

        if (!g_tlas || g_instanceDescs.size() > g_tlasCapacity)
        {
            size_t capacity = 1024;
            while (capacity < g_instanceDescs.size()) capacity *= 2;

            Retire(g_tlas);
            g_bindingsVersion++;
            g_tlas = g_device->createAccelStruct(nvrhi::rt::AccelStructDesc()
                .setTopLevelMaxInstances(capacity)
                .setBuildFlags(nvrhi::rt::AccelStructBuildFlags::PreferFastBuild)
                .setDebugName("scene TLAS"));
            g_tlasCapacity = g_tlas ? capacity : 0;
            if (!g_tlas) return;
        }

        BeginSection(GpuTlas);
        g_commandList->buildTopLevelAccelStruct(g_tlas, g_instanceDescs.data(), g_instanceDescs.size(), nvrhi::rt::AccelStructBuildFlags::PreferFastBuild);
        EndSection(GpuTlas);
        g_tlasInstances = static_cast<uint32_t>(g_instanceDescs.size());

        if (g_tlasBuilds++ % 600 == 0)
            Log("scene: " + std::to_string(g_tlasInstances) + " instances, " + std::to_string(g_tlasMissingBlas) + " waiting for their mesh, " +
                std::to_string(g_meshes.size()) + " meshes (" + std::to_string(g_blasBytes / (1024 * 1024)) + " MB of geometry), " +
                std::to_string(g_skinnedInstances.size()) + " skinned, " + std::to_string(g_retiredCount) + " retired, " +
                std::to_string(g_textures.size()) + " alpha textures, " + std::to_string(g_geometryInfos.size()) + " alpha geometries, " +
                std::to_string(g_scatterGroups.size()) + " scatter groups (" + std::to_string(g_tlasScatterInstances) + " instances, " +
                std::to_string(g_tlasClutterInstances) + " ground clutter), " +
                std::to_string(g_readbacks.size()) + " being read back, " + std::to_string(g_staleReadbacks) + " stale readbacks read again; " +
                "NVRHI upload " + std::to_string(g_commandList->getInternalMemoryUsage().uploadBytes / (1024 * 1024)) + " MB, scratch " +
                std::to_string(g_commandList->getInternalMemoryUsage().scratchBytes / (1024 * 1024)) + " MB, process committed " +
                std::to_string(ProcessCommitBytes() / (1024 * 1024)) + " MB");
    }

    uint64_t AccelStructBytes(nvrhi::rt::IAccelStruct* as)
    {
        if (!as) return 0;
        auto* resource = static_cast<ID3D12Resource*>(static_cast<void*>(as->getNativeObject(nvrhi::ObjectTypes::D3D12_Resource)));
        return resource ? resource->GetDesc().Width : 0;
    }

    uint64_t BufferBytes(nvrhi::IBuffer* buffer)
    {
        return buffer ? buffer->getDesc().byteSize : 0;
    }

    void BeginSection(GpuSection section)
    {
        if (!g_currentTimers) return;
        g_commandList->beginTimerQuery(g_currentTimers->queries[section]);
    }

    void EndSection(GpuSection section)
    {
        if (!g_currentTimers) return;
        g_commandList->endTimerQuery(g_currentTimers->queries[section]);
        g_currentTimers->used[section] = true;
    }

    // Completed timer sets, in submission order: a set of a newer frame publishes the previous frame's sums
    void PollTimers()
    {
        for (int n = 0; n < TimerSetCount; n++)
        {
            TimerSet& set = g_timerSets[(g_timerNext + n) % TimerSetCount]; // oldest first
            if (!set.pending) continue;

            bool done = true;
            for (int i = 0; i < GpuSectionCount && done; i++)
                if (set.used[i] && !g_device->pollTimerQuery(set.queries[i])) done = false;
            if (!done) break; // later sets can't be done either

            if (set.frame != g_gpuAccumFrame)
            {
                if (g_gpuAccumFrame >= 0.0f) memcpy(g_gpuPublished, g_gpuAccum, sizeof(g_gpuAccum));
                memset(g_gpuAccum, 0, sizeof(g_gpuAccum));
                g_gpuAccumFrame = set.frame;
            }

            for (int i = 0; i < GpuSectionCount; i++)
            {
                if (!set.used[i]) continue;
                g_gpuAccum[i] += g_device->getTimerQueryTime(set.queries[i]) * 1000.0f;
                g_device->resetTimerQuery(set.queries[i]);
                set.used[i] = false;
            }
            set.pending = false;
        }
    }

    // Snapshot of the scene for KSPRT_GetStats, once per frame
    void PublishStats()
    {
        NativeStats stats = {};
        memcpy(stats.gpuMs, g_gpuPublished, sizeof(stats.gpuMs));

        stats.staticMeshes = static_cast<int32_t>(g_meshes.size());
        stats.skinnedMeshes = static_cast<int32_t>(g_skinnedMeshes.size());
        stats.skinnedInstances = static_cast<int32_t>(g_skinnedInstances.size());
        stats.tlasInstances = static_cast<int32_t>(g_tlasInstances);
        stats.missingInstances = static_cast<int32_t>(g_tlasMissingBlas);
        stats.pendingReadbacks = static_cast<int32_t>(g_readbacks.size());
        stats.blasBuilds = g_frameBlasBuilds;
        stats.refits = g_frameRefits;
        stats.rebuilds = g_frameRebuilds;
        stats.posed = g_framePosed;

        for (const auto& mesh : g_meshes)
        {
            stats.staticGeometryBytes += mesh.second.geometryBytes;
            stats.staticBlasBytes += mesh.second.blasBytes;
        }
        for (const auto& mesh : g_skinnedMeshes)
            stats.skinnedBytes += BufferBytes(mesh.second.bindPositions) + BufferBytes(mesh.second.boneIndices) +
                                  BufferBytes(mesh.second.boneWeights) + BufferBytes(mesh.second.indices);
        for (const auto& instance : g_skinnedInstances)
            stats.skinnedBytes += BufferBytes(instance.second.bones) + BufferBytes(instance.second.posed) + AccelStructBytes(instance.second.blas);
        stats.tlasBytes = AccelStructBytes(g_tlas);
        if (g_commandList)
        {
            nvrhi::CommandListMemoryUsage usage = g_commandList->getInternalMemoryUsage();
            stats.uploadBytes = static_cast<int64_t>(usage.uploadBytes);
            stats.scratchBytes = static_cast<int64_t>(usage.scratchBytes);
        }
        stats.processCommitBytes = ProcessCommitBytes();

        for (int i = 0; i < MaxViews; i++)
        {
            const CameraView& view = g_cameraViews[i];
            if (view.input) stats.textureBytes += static_cast<int64_t>(view.input.width) * view.input.height * 16;
            if (view.mask) stats.textureBytes += static_cast<int64_t>(view.mask.width) * view.mask.height;
            if (view.guide) stats.textureBytes += static_cast<int64_t>(view.guide.width) * view.guide.height * 8;
            if (g_debugViews[i].output) stats.textureBytes += static_cast<int64_t>(g_debugViews[i].output.width) * g_debugViews[i].output.height * 16;
            for (int slot : { GIViewSlot(i, false), GIViewSlot(i, true) })
            {
                const GIView& gi = g_giViews[slot];
                if (gi.output) stats.textureBytes += static_cast<int64_t>(gi.output.width) * gi.output.height * 8;
                if (gi.environment) stats.textureBytes += static_cast<int64_t>(gi.environment.width) * gi.environment.height * 8;
                if (gi.relaxIn0)
                {
                    // ReLAX's 4 and the low GI (RGBA16F), the low guides (4 + 4 + 8 bytes)
                    const int64_t pixels = static_cast<int64_t>(gi.traceWidth) * gi.traceHeight;
                    stats.textureBytes += pixels * 8 * 4;
                    if (gi.low) stats.textureBytes += pixels * (8 + 16);
                }
            }
        }

        std::lock_guard<std::mutex> lock(g_statsMutex);
        g_stats = stats;
    }

    // Called at the start of every shadow event: new frame -> stats of the previous one published
    void BeginStatsFrame()
    {
        float frame = g_time.load();
        if (frame == g_statsFrame) return;

        if (g_statsFrame >= 0.0f)
            PublishStats();

        g_statsFrame = frame;
        g_frameBlasBuilds = g_frameRefits = g_frameRebuilds = g_framePosed = 0;
    }

    // A free timer set for this command list (none while all are in flight), with the total section started
    void BeginTimers()
    {
        PollTimers();

        g_currentTimers = nullptr;
        TimerSet& set = g_timerSets[g_timerNext];
        if (set.pending) return;

        for (auto& query : set.queries)
        {
            if (!query) query = g_device->createTimerQuery();
            if (!query) return;
        }

        set.frame = g_statsFrame;
        g_currentTimers = &set;
        g_timerNext = (g_timerNext + 1) % TimerSetCount;
        BeginSection(GpuTotal);
    }

    void EndTimers()
    {
        if (!g_currentTimers) return;
        EndSection(GpuTotal);
        g_currentTimers->pending = true;
        g_currentTimers = nullptr;
    }

    // Render thread: picks up a new output texture and the parameters of a view's debug view, returns false when it
    // isn't traced this frame
    bool UpdateDebugView(int index, DebugConstants& constants)
    {
        ID3D11Texture2D* output = nullptr;
        ID3D11Texture2D* environment = nullptr;
        bool pending, enabled;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            DebugViewRequest& request = g_debugRequests[index];
            pending = request.pending;
            if (pending)
            {
                output = request.output;
                environment = request.environment;
                request.output = request.environment = nullptr;
                request.pending = false;
            }
            enabled = request.enabled;
            constants = request.constants;
        }

        DebugView& view = g_debugViews[index];

        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared texture may still be in use
            view = DebugView();

            if (output)
            {
                if (CreateSharedTexture(output, true, "debug view " + std::to_string(index), view.output))
                    Log("debug view " + std::to_string(index) + ": shared " + std::to_string(view.output.width) + "x" + std::to_string(view.output.height) + " output created");
                output->Release(); // reference taken in KSPRT_SetDebugView
            }
            if (environment)
            {
                CreateSharedTexture(environment, false, "debug view " + std::to_string(index) + " environment", view.environment);
                environment->Release();
            }
        }

        if (!enabled || !view.output)
            return false;

        constants.width = view.output.width;
        constants.height = view.output.height;
        constants.sunColor[3] = view.environment ? 1.0f : 0.0f;
        return true;
    }

    // Render thread: picks up new textures and the parameters of a GI or reflection view (slot: GIViewSlot), returns
    // false when it isn't traced this frame
    bool UpdateGIView(int index, GIConstants& constants)
    {
        ID3D11Texture2D* output = nullptr;
        ID3D11Texture2D* environment = nullptr;
        bool pending, enabled;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            GIViewRequest& request = g_giRequests[index];
            pending = request.pending;
            if (pending)
            {
                output = request.output;
                environment = request.environment;
                request.output = request.environment = nullptr;
                request.pending = false;
            }
            enabled = request.enabled;
            constants = request.constants;
        }

        GIView& view = g_giViews[index];

        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared textures may still be in use
            view = GIView();
            view.reflection = index >= MaxViews;

            std::string name = GIViewName(index);
            if (output && environment &&
                CreateSharedTexture(output, true, name + " output", view.output) &&
                CreateSharedTexture(environment, false, name + " environment", view.environment))
            {
                Log(name + ": shared " + std::to_string(view.output.width) + "x" + std::to_string(view.output.height) + " output and " +
                    std::to_string(view.environment.width) + "x" + std::to_string(view.environment.height) + " environment created");
            }
            else
            {
                view = GIView();
                view.reflection = index >= MaxViews;
            }
            if (output) output->Release();           // references taken in KSPRT_SetGIView
            if (environment) environment->Release();
        }

        if (!enabled || !view.output || !view.environment)
            return false;

        static uint32_t frames[GIViewSlots] = {};
        constants.frame = frames[index]++;
        return true;
    }

    // Render thread: picks up new screen material textures of a shadow view, returns whether it has them
    bool UpdateScreenMaterial(int index)
    {
        ScreenMaterialRequest adopted;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            ScreenMaterialRequest& request = g_screenMaterialRequests[index];
            if (request.pending)
            {
                adopted = request;
                request = ScreenMaterialRequest();
            }
        }

        ScreenMaterialView& view = g_screenMaterials[index];
        if (adopted.pending)
        {
            if (view.albedo)
                g_device->waitForIdle(); // the previous shared textures may still be in use
            const uint32_t version = view.version + 1;
            view = ScreenMaterialView();
            view.version = version;

            const std::string name = "Screen material " + std::to_string(index);
            if (adopted.albedo && adopted.specular &&
                CreateSharedTexture(adopted.albedo, false, name + " albedo", view.albedo) &&
                CreateSharedTexture(adopted.specular, false, name + " specular", view.specular))
            {
                Log(name + ": shared " + std::to_string(view.albedo.width) + "x" + std::to_string(view.albedo.height) + " albedo and specular created");
            }
            else
            {
                view.albedo = SharedTexture();
                view.specular = SharedTexture();
            }
            if (adopted.albedo) adopted.albedo->Release(); // references taken in KSPRT_SetScreenMaterial
            if (adopted.specular) adopted.specular->Release();
        }
        return view.albedo && view.specular;
    }

    // Render thread: picks up new textures and the parameters of a glass view, returns false when it isn't traced this
    // frame
    bool UpdateGlassView(int index, GIConstants& constants)
    {
        GlassViewRequest adopted;
        bool pending, enabled;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            GlassViewRequest& request = g_glassRequests[index];
            pending = request.pending;
            if (pending)
            {
                adopted.output = request.output;
                adopted.environment = request.environment;
                adopted.positions = request.positions;
                adopted.normals = request.normals;
                request.output = request.environment = request.positions = request.normals = nullptr;
                request.pending = false;
            }
            enabled = request.enabled;
            constants = request.constants;
        }

        GlassView& view = g_glassViews[index];
        if (pending)
        {
            if (view.bindings)
                g_device->waitForIdle(); // the previous shared textures may still be in use
            view = GlassView();

            const std::string name = "Glass view " + std::to_string(index);
            if (adopted.output && adopted.environment && adopted.positions && adopted.normals &&
                CreateSharedTexture(adopted.output, true, name + " output", view.output) &&
                CreateSharedTexture(adopted.environment, false, name + " environment", view.environment) &&
                CreateSharedTexture(adopted.positions, false, name + " positions", view.positions) &&
                CreateSharedTexture(adopted.normals, false, name + " normals", view.normals))
            {
                // The output at the G-buffer's size divided by an integer scale (rounded up): the trace's resolution;
                // the scale rounded up from the sizes too (odd widths: 2293 / 1147 is 1 rounded down)
                const uint32_t scale = std::max<uint32_t>(1, view.output.width ? (view.positions.width + view.output.width - 1) / view.output.width : 1);
                if (view.normals.width != view.positions.width || view.normals.height != view.positions.height ||
                    (view.positions.width + scale - 1) / scale != view.output.width ||
                    (view.positions.height + scale - 1) / scale != view.output.height)
                {
                    Log(name + ": the positions, normals and output sizes don't match, not traced");
                    view = GlassView();
                }
                else
                {
                    view.scale = scale;
                    Log(name + ": shared " + std::to_string(view.output.width) + "x" + std::to_string(view.output.height) +
                        " textures created (1/" + std::to_string(scale) + " of the G-buffer per axis)");
                }
            }
            else
            {
                view = GlassView();
            }
            adopted.Release(); // references taken in KSPRT_SetGlassView
        }

        if (!enabled || !view.output)
            return false;

        constants.width = view.output.width;
        constants.height = view.output.height;
        constants.scale = view.scale;
        constants.mode = 0;
        constants.flags = 0;
        static uint32_t frames[MaxViews] = {};
        constants.frame = frames[index]++;
        return true;
    }

    // NRD's matrices (column vectors, column-major) for a frame camera: view space z forward (positive depth), and clip
    // y flipped, as our textures store the bottom row first (NRD's uv from clip has y down)
    void NrdMatrices(const FrameCamera& camera, float viewToClip[16], float worldToView[16])
    {
        const float p00 = camera.projection[0], p11 = camera.projection[1], p02 = camera.projection[2], p12 = camera.projection[3];
        const float rows[4][4] = {
            { p00, 0.0f, -p02, 0.0f },
            { 0.0f, -p11, p12, 0.0f },
            { 0.0f, 0.0f, 0.0f, std::max(camera.cameraPos[3], 0.01f) }, // infinite far plane, depth = near / z
            { 0.0f, 0.0f, 1.0f, 0.0f },
        };

        // Camera space (Unity: z backward) = R^T (p - c), then z flipped
        float view[4][4] = {};
        for (int i = 0; i < 3; i++)
        {
            const float sign = i == 2 ? -1.0f : 1.0f;
            for (int j = 0; j < 3; j++)
                view[i][j] = sign * camera.cameraToWorld[j * 4 + i];
            view[i][3] = -(view[i][0] * camera.cameraPos[0] + view[i][1] * camera.cameraPos[1] + view[i][2] * camera.cameraPos[2]);
        }
        view[3][3] = 1.0f;

        for (int column = 0; column < 4; column++)
            for (int row = 0; row < 4; row++)
            {
                viewToClip[column * 4 + row] = rows[row][column];
                worldToView[column * 4 + row] = view[row][column];
            }
    }

    ID3D12Resource* NativeResource(nvrhi::ITexture* texture)
    {
        return static_cast<ID3D12Resource*>(static_cast<void*>(texture->getNativeObject(nvrhi::ObjectTypes::D3D12_Resource)));
    }

    // Orders every UAV access before it with every one after it (automatic barriers are off around the shadow and GI
    // passes, their textures stay in UNORDERED_ACCESS)
    void GlobalUavBarrier()
    {
        g_commandList->commitBarriers();
        auto* native = static_cast<ID3D12GraphicsCommandList*>(static_cast<void*>(
            g_commandList->getNativeObject(nvrhi::ObjectTypes::D3D12_GraphicsCommandList)));
        D3D12_RESOURCE_BARRIER barrier = {};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        native->ResourceBarrier(1, &barrier);
    }

    // The GI view's targets at the trace resolution (g_giScale, g_reflectionScale), made again when the scale or the output changes (the
    // denoiser's history restarts), and the trace resolution in the constants. False if they can't be made.
    bool EnsureGITargets(int index, GIView& view, GIConstants& constants, bool fullResolution)
    {
        const uint32_t scale = fullResolution ? 1u : static_cast<uint32_t>(std::clamp((view.reflection ? g_reflectionScale : g_giScale).load(), 1, MaxGIScale));
        const uint32_t width = (view.output.width + scale - 1) / scale, height = (view.output.height + scale - 1) / scale;
        if (view.scale != scale || view.traceWidth != width || view.traceHeight != height)
        {
            if (view.relaxIn0)
                g_device->waitForIdle(); // the previous ones may still be in use
            view.relaxIn0 = view.relaxIn1 = view.relaxOut0 = view.relaxOut1 = nullptr;
            view.low = view.lowViewZ = view.lowNormalRoughness = view.lowMotion = nullptr;
            view.bindings = view.resolveBindings = view.downsampleBindings = view.upsampleBindings = nullptr;
            view.splitBindings = nullptr;
            view.validation = nullptr;
            view.validationBindings = nullptr;
            view.hitA = view.hitB = view.hitC = nullptr;
            view.queue = view.counter = view.args = nullptr;
            view.relaxMode = 0;
            view.relaxFailed = false;
            view.scale = 0;

            const std::string name = GIViewName(index);
            auto target = [&](nvrhi::Format format, const char* label)
            {
                return g_device->createTexture(nvrhi::TextureDesc()
                    .setWidth(width).setHeight(height).setFormat(format)
                    .setIsUAV(true).setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                    .setDebugName(name + " " + label));
            };
            view.relaxIn0 = target(nvrhi::Format::RGBA16_FLOAT, "ReLAX in 0");
            view.relaxIn1 = target(nvrhi::Format::RGBA16_FLOAT, "ReLAX in 1");
            view.relaxOut0 = target(nvrhi::Format::RGBA16_FLOAT, "ReLAX out 0");
            view.relaxOut1 = target(nvrhi::Format::RGBA16_FLOAT, "ReLAX out 1");
            bool ok = view.relaxIn0 && view.relaxIn1 && view.relaxOut0 && view.relaxOut1;
            if (scale > 1)
            {
                // Same formats as the render resolution guides (Guides.hlsl)
                view.low = target(nvrhi::Format::RGBA16_FLOAT, "low GI");
                view.lowViewZ = target(nvrhi::Format::R32_FLOAT, "low viewZ");
                view.lowNormalRoughness = target(nvrhi::Format::R10G10B10A2_UNORM, "low normal roughness");
                view.lowMotion = target(nvrhi::Format::RGBA16_FLOAT, "low motion");
                ok = ok && view.low && view.lowViewZ && view.lowNormalRoughness && view.lowMotion;
            }
            if (!ok)
            {
                Log(name + ": trace resolution textures failed");
                view.relaxIn0 = view.relaxIn1 = view.relaxOut0 = view.relaxOut1 = nullptr;
                view.low = view.lowViewZ = view.lowNormalRoughness = view.lowMotion = nullptr;
                view.traceWidth = view.traceHeight = 0;
                return false;
            }
            view.scale = scale;
            view.traceWidth = width;
            view.traceHeight = height;
            Log(name + ": traced at " + std::to_string(width) + "x" + std::to_string(height) + " (1/" + std::to_string(scale) +
                " of " + std::to_string(view.output.width) + "x" + std::to_string(view.output.height) + " per axis)");
        }

        // The split pipeline's hit record, while it's on (rebound when it comes or goes)
        const bool split = (g_splitIndirect.load() & (view.reflection ? 2u : 1u)) != 0;
        if (split && !view.hitA)
        {
            const std::string name = GIViewName(index);
            auto target = [&](nvrhi::Format format, const char* label)
            {
                return g_device->createTexture(nvrhi::TextureDesc()
                    .setWidth(view.traceWidth).setHeight(view.traceHeight).setFormat(format)
                    .setIsUAV(true).setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                    .setDebugName(name + " " + label));
            };
            view.hitA = target(nvrhi::Format::RGBA32_FLOAT, "hit A");
            view.hitB = target(nvrhi::Format::RGBA32_UINT, "hit B");
            view.hitC = target(nvrhi::Format::RGBA32_UINT, "hit C");
            auto buffer = [&](uint64_t size, uint32_t stride, bool indirect, const char* label)
            {
                return g_device->createBuffer(nvrhi::BufferDesc()
                    .setByteSize(size).setStructStride(stride).setCanHaveUAVs(true).setIsDrawIndirectArgs(indirect)
                    .setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                    .setDebugName(name + " " + label));
            };
            view.queue = buffer(uint64_t(view.traceWidth) * view.traceHeight * 8, 8, false, "ray queue");
            view.counter = buffer(4, 4, false, "ray count");
            view.args = buffer(12, 4, true, "trace arguments");
            if (!view.hitA || !view.hitB || !view.hitC || !view.queue || !view.counter || !view.args)
            {
                Log(name + ": hit record textures failed, single pass instead");
                view.hitA = view.hitB = view.hitC = nullptr;
                view.queue = view.counter = view.args = nullptr;
            }
            view.splitBindings = nullptr;
        }
        else if (!split && view.hitA)
        {
            g_device->waitForIdle(); // may still be in use
            view.hitA = view.hitB = view.hitC = nullptr;
            view.queue = view.counter = view.args = nullptr;
            view.splitBindings = nullptr;
        }

        constants.width = view.traceWidth;
        constants.height = view.traceHeight;
        constants.scale = view.scale;
        return true;
    }

    // Below the render resolution, not denoised: the low resolution GI (raw rays) into the GI output (GIUpsample.hlsl)
    void UpsampleGI(GIView& giView, CameraView& view)
    {
        if (!giView.upsampleBindings)
        {
            giView.upsampleBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(1, view.guide.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, giView.output.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, giView.low))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(GIScaleConstants))),
                g_giUpsampleLayout);
            if (!giView.upsampleBindings) return;
        }

        const GpuSection section = giView.reflection ? GpuReflectionsUpsample : GpuGIUpsample;
        BeginSection(section);
        GlobalUavBarrier();
        const GIScaleConstants constants = { giView.output.width, giView.output.height, giView.traceWidth, giView.traceHeight, giView.scale, { 0, 0, 0 } };
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giUpsamplePipeline).addBindingSet(giView.upsampleBindings));
        g_commandList->setPushConstants(&constants, sizeof(constants));
        g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);
        EndSection(section);
    }

    // NRD's validation overlay (ReLAX wrote it this frame) over the GI view's output, for its debug view to show
    void OverlayValidation(GIView& giView)
    {
        if (!giView.validationBindings)
        {
            giView.validationBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, giView.output.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, giView.validation))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, 16)),
                g_validationLayout);
            if (!giView.validationBindings) return;
        }

        GlobalUavBarrier();
        const uint32_t constants[4] = { giView.output.width, giView.output.height, giView.traceWidth, giView.traceHeight };
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_validationPipeline).addBindingSet(giView.validationBindings));
        g_commandList->setPushConstants(constants, sizeof(constants));
        g_commandList->dispatch((constants[0] + 7) / 8, (constants[1] + 7) / 8);
    }

    // Render thread, inside RenderView after the GI rays (automatic barriers off): ReLAX on the rays' packed radiance,
    // then GIResolve.hlsl into the GI output. On failure the raw rays come back from the next frame. index: GIViewSlot,
    // settings.mode: Denoiser::GIRelaxSpecular or GIRelaxSpecularSh for the reflections.
    void DenoiseGI(int index, GIView& giView, CameraView& view, const FrameCamera& camera, const GIDenoiserSettings& settings)
    {
        const uint32_t width = giView.traceWidth, height = giView.traceHeight;
        const GpuSection section = giView.reflection ? GpuReflectionsDenoise : GpuGIDenoise;
        BeginSection(section);
        const bool low = giView.scale > 1;
        if (low)
        {
            // ReLAX's guides at the trace resolution, after Guides.hlsl wrote them
            if (!giView.downsampleBindings)
            {
                giView.downsampleBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.viewZ))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(1, view.normalRoughness))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(2, view.motion))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(3, giView.lowViewZ))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(4, giView.lowNormalRoughness))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(5, giView.lowMotion))
                    .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(GIScaleConstants))),
                    g_giDownsampleLayout);
            }
            GlobalUavBarrier();
            const GIScaleConstants scaleConstants = { view.input.width, view.input.height, width, height, giView.scale, { 0, 0, 0 } };
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giDownsamplePipeline).addBindingSet(giView.downsampleBindings));
            g_commandList->setPushConstants(&scaleConstants, sizeof(scaleConstants));
            g_commandList->dispatch((width + 7) / 8, (height + 7) / 8);
            GlobalUavBarrier();
        }

        Denoiser::GIFrame frame;
        frame.width = static_cast<uint16_t>(width);
        frame.height = static_cast<uint16_t>(height);
        frame.mode = settings.mode;
        NrdMatrices(camera, frame.viewToClip, frame.worldToView);
        const bool history = giView.relaxMode == settings.mode && giView.relaxCheckerboard == giView.checkerboard;
        memcpy(frame.viewToClipPrev, history ? giView.relaxPrevViewToClip : frame.viewToClip, sizeof(frame.viewToClipPrev));
        memcpy(frame.worldToViewPrev, history ? giView.relaxPrevWorldToView : frame.worldToView, sizeof(frame.worldToViewPrev));
        frame.frameIndex = giView.relaxFrame++;
        frame.restart = !history;
        frame.checkerboard = giView.checkerboard;
        frame.maxAccumulatedFrameNum = settings.maxAccumulatedFrameNum;
        frame.maxFastAccumulatedFrameNum = std::max(1u, settings.maxAccumulatedFrameNum / 5);
        frame.prepassBlurRadius = settings.prepassBlurRadius;
        frame.antilag = settings.antilag;
        {
            std::lock_guard<std::mutex> lock(g_sigmaTuningMutex);
            frame.disocclusionThreshold = g_sigmaTuning.disocclusionThreshold;
        }

        // NRD's validation overlay, on the view it's asked for
        if (g_nrdValidation.load() == (giView.reflection ? 2 : 1))
        {
            if (!giView.validation)
                giView.validation = g_device->createTexture(nvrhi::TextureDesc()
                    .setWidth(width).setHeight(height).setFormat(nvrhi::Format::RGBA8_UNORM)
                    .setIsUAV(true).setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                    .setDebugName(GIViewName(index) + " NRD validation"));
            if (giView.validation) frame.validation = NativeResource(giView.validation);
        }
        frame.viewZ = NativeResource(low ? giView.lowViewZ.Get() : view.viewZ.Get());
        frame.normalRoughness = NativeResource(low ? giView.lowNormalRoughness.Get() : view.normalRoughness.Get());
        frame.motion = NativeResource(low ? giView.lowMotion.Get() : view.motion.Get());
        frame.in0 = NativeResource(giView.relaxIn0);
        frame.in1 = NativeResource(giView.relaxIn1);
        frame.out0 = NativeResource(giView.relaxOut0);
        frame.out1 = NativeResource(giView.relaxOut1);

        g_commandList->commitBarriers();
        auto* native = static_cast<ID3D12GraphicsCommandList*>(static_cast<void*>(
            g_commandList->getNativeObject(nvrhi::ObjectTypes::D3D12_GraphicsCommandList)));

        std::string error;
        bool denoised = Denoiser::DenoiseGI(index % MaxViews, g_d3d12Device, KSPD3D12_GetQueue(), native, frame, error);
        g_commandList->clearState(); // NRD bound its own descriptor heaps and pipelines

        if (denoised)
        {
            // ReLAX's last pass wrote its outputs as UAVs, read as UAVs next
            D3D12_RESOURCE_BARRIER barrier = {};
            barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
            native->ResourceBarrier(1, &barrier);

            if (!giView.resolveBindings)
            {
                giView.resolveBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(1, view.guide.texture))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(0, giView.output.texture))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(1, giView.relaxOut0))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(2, giView.relaxOut1))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(3, low ? giView.low.Get() : giView.output.texture.Get()))
                    .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(GIResolveConstants))),
                    g_giResolveLayout);
            }

            // Upsampled and resolved at the render resolution in one pass (no UpsampleGI afterwards)
            GIResolveConstants resolve = {};
            resolve.width = giView.output.width;
            resolve.height = giView.output.height;
            resolve.lowWidth = width;
            resolve.lowHeight = height;
            resolve.sh = Denoiser::IsSh(settings.mode) ? 1u : 0u;
            resolve.reblur = Denoiser::IsReblur(settings.mode) ? 1u : 0u;
            resolve.scale = giView.scale;
            resolve.specularResolve = g_specularResolve.load();
            resolve.specularStrength = g_specularStrength.load();
            memcpy(resolve.cameraPos, camera.cameraPos, sizeof(resolve.cameraPos));
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giResolvePipeline[giView.reflection ? 1 : 0]).addBindingSet(giView.resolveBindings));
            g_commandList->setPushConstants(&resolve, sizeof(resolve));
            g_commandList->dispatch((resolve.width + 7) / 8, (resolve.height + 7) / 8);

            memcpy(giView.relaxPrevViewToClip, frame.viewToClip, sizeof(giView.relaxPrevViewToClip));
            memcpy(giView.relaxPrevWorldToView, frame.worldToView, sizeof(giView.relaxPrevWorldToView));
            giView.relaxMode = settings.mode;
            giView.relaxCheckerboard = giView.checkerboard;
        }
        else
        {
            Log(GIViewName(index) + ": ReLAX failed (" + error + "), raw rays instead");
            giView.relaxFailed = true;
            giView.relaxMode = 0;
        }
        EndSection(section);
    }

    // Render thread, after Unity rendered the ray origins: D3D11 copies them to the shared input, D3D12 computes the
    // mask, D3D11 copies it back into Unity's mask texture. The shared fence orders both directions on the GPU.
    // data: the view index, + (frame slot + 1) << 8 (KSPRT_CommitViewFrame)
    void RenderView(intptr_t data)
    {
        const int index = static_cast<int>(data & 0xFF);
        const int slot = static_cast<int>((data >> 8) & 0xFF) - 1;
        if (CheckDeviceLost() || index < 0 || index >= MaxViews)
            return;

        BeginStatsFrame();
        CollectRetired();

        ShadowConstants constants = {};
        if (!UpdateCameraView(index, slot, constants))
            return;

        CameraView& view = g_cameraViews[index];
        memcpy(g_glassLightDir[index], constants.lightDir, sizeof(g_glassLightDir[index]));
        g_glassCosSunRadius[index] = constants.cosSunRadius;
        g_waterViews[index].normalsReady = false;
        static uint64_t viewEvents[MaxViews] = {};
        const uint64_t viewEvent = ++viewEvents[index];

        // Not run for a few frames (nothing traced meanwhile): the denoisers' histories hold what was in view back then.
        // A margin of frames, the render thread can run a frame behind the main thread's count.
        const uint64_t frameCount = g_frameCount.load();
        const bool resumed = view.lastFrame != 0 && frameCount > view.lastFrame + 3;
        view.lastFrame = frameCount;
        if (resumed) view.sigmaHistory = false;

        // Left to the upscaler's ray reconstruction (Upscaling.h, DLSS RR): the noise as it is, from one ray per pixel of each
        // kind (shadows, GI, reflections) at the render resolution, whatever the settings: no SIGMA, ReLAX, ReBLUR, scaled
        // or checkerboard rays. Only with its guides: the G-buffer's material, the same size (not in forward rendering)
        ScreenMaterialView& screenMaterial = g_screenMaterials[index];
        const bool screenMaterialReady = UpdateScreenMaterial(index) &&
                                         screenMaterial.albedo.width == view.input.width && screenMaterial.albedo.height == view.input.height;
        const bool rayReconstruction = Upscaling::RayReconstructs(index) && view.guide && screenMaterialReady;
        if (rayReconstruction) constants.samples = std::min(constants.samples, 1u); // 0: no ray traced shadows

        if (view.guide) constants.flags |= 8u; // FlagGuide
        if (g_sigma.load() && !rayReconstruction)
        {
            constants.flags |= 1u; // FlagSigma
            if (g_guideDebugMode.load() == GuideDebugPenumbra) constants.flags |= 2u; // FlagShowPenumbra
        }

        DebugConstants debugConstants = {};
        bool debug = UpdateDebugView(index, debugConstants);
        DebugView& debugView = g_debugViews[index];

        // The diffuse GI (kind 0) and the reflections (kind 1): the same passes on their own views
        GIConstants giConstantsOf[2] = {};
        bool giOf[2] = {};
        GIView* giViewOf[2] = {};
        for (int kind = 0; kind < 2; kind++)
        {
            const int giSlot = GIViewSlot(index, kind == 1);
            GIView& giView = g_giViews[giSlot];
            giViewOf[kind] = &giView;
            bool gi = UpdateGIView(giSlot, giConstantsOf[kind]);
            if (gi && (!view.guide || giView.output.width != view.input.width || giView.output.height != view.input.height))
            {
                if (!giView.loggedNoGuide)
                    Log(GIViewName(giSlot) + ": needs the guide (normals) and the input's size, not traced");
                giView.loggedNoGuide = true;
                gi = false;
            }
            if (gi && !EnsureGITargets(giSlot, giView, giConstantsOf[kind], rayReconstruction))
                gi = false;
            giOf[kind] = gi;
            // Off for a while (the reflections or the GI turned off and on again): the history holds what was in view
            // back then, ghosts of it
            if (gi && (resumed || giView.lastViewEvent + 1 != viewEvent))
                giView.relaxMode = 0;
            if (gi) giView.lastViewEvent = viewEvent;
        }
        std::vector<MeshGeometry> ready;
        std::vector<TextureData> readyTextures;
        UpdateSceneReadbacks(ready, readyTextures);

        // The screen trace: the split passes with the view's G-buffer material, the same size as the input
        ScreenTraceSettings screenTraceOf[2];
        {
            std::lock_guard<std::mutex> lock(g_screenTraceMutex);
            screenTraceOf[0] = g_screenTrace[0];
            screenTraceOf[1] = g_screenTrace[1];
        }
        bool screenTracedOf[2] = {};
        for (int kind = 0; kind < 2; kind++)
            screenTracedOf[kind] = screenMaterialReady && screenTraceOf[kind].enabled && giOf[kind] && giViewOf[kind]->hitA;
        const bool screenTraced = screenTracedOf[0] || screenTracedOf[1];

        KSPD3D12_CopyToShared(view.input.shared.get());
        if (view.guide) KSPD3D12_CopyToShared(view.guide.shared.get());
        if (debug && debugView.environment) KSPD3D12_CopyToShared(debugView.environment.shared.get());
        for (int kind = 0; kind < 2; kind++)
            if (giOf[kind]) KSPD3D12_CopyToShared(giViewOf[kind]->environment.shared.get());
        if (screenTraced || rayReconstruction)
        {
            KSPD3D12_CopyToShared(screenMaterial.albedo.shared.get());
            KSPD3D12_CopyToShared(screenMaterial.specular.shared.get());
        }
        KSPD3D12_D3D11ToD3D12();

        g_commandList->open();
        BeginTimers();

        BuildScene(ready, readyTextures, index, g_frameInstancesWanted);
        if (!g_tlas || !g_geometryBuffer || !g_vertexDataPool.buffer)
        {
            EndTimers();
            g_commandList->close();
            g_device->executeCommandList(g_commandList);
            return;
        }

        // Everything the rays read has to be ready (TLAS build, uploads of geometry infos, pools and textures), issued now
        // since automatic barriers are off for the dispatches
        g_commandList->setAccelStructState(g_tlas, nvrhi::ResourceStates::AccelStructRead);
        if (!g_blueNoiseData.empty())
        {
            g_commandList->writeTexture(g_blueNoise, 0, 0, g_blueNoiseData.data(), static_cast<size_t>(BlueNoiseSize) * 2 * sizeof(float));
            g_blueNoiseData.clear();
        }
        g_commandList->setTextureState(g_blueNoise, nvrhi::AllSubresources, nvrhi::ResourceStates::ShaderResource);
        g_commandList->setBufferState(g_geometryBuffer, nvrhi::ResourceStates::ShaderResource);
        if (g_prevTransformBuffer)
            g_commandList->setBufferState(g_prevTransformBuffer, nvrhi::ResourceStates::ShaderResource);
        if (g_instanceEmissiveBuffer)
            g_commandList->setBufferState(g_instanceEmissiveBuffer, nvrhi::ResourceStates::ShaderResource);
        g_commandList->setBufferState(g_vertexDataPool.buffer, nvrhi::ResourceStates::ShaderResource);
        for (nvrhi::ITexture* texture : g_newTextures)
            g_commandList->setTextureState(texture, nvrhi::AllSubresources, nvrhi::ResourceStates::ShaderResource);
        g_newTextures.clear();
        g_commandList->commitBarriers();

        if (!view.bindings || view.boundVersion != g_bindingsVersion)
        {
            view.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(4, g_blueNoise))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(5, view.guide ? view.guide.texture : view.input.texture)) // FlagGuide
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.mask.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, view.penumbra))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(ShadowConstants))),
                g_shadowLayout);
            view.boundVersion = g_bindingsVersion;
        }

        if (debug && !g_instanceEmissiveBuffer) UploadInstanceEmissive(); // before the first TLAS build
        if (debug && (!debugView.bindings || debugView.boundVersion != g_bindingsVersion))
        {
            debugView.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(6, g_instanceEmissiveBuffer))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(7, debugView.environment ? debugView.environment.texture : view.input.texture)) // sunColor.w
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(8, g_giLightBuffer))
                .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, debugView.output.texture))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(DebugConstants))),
                g_debugLayout);
            debugView.boundVersion = g_bindingsVersion;
        }
        debug = debug && debugView.bindings;

        if ((giOf[0] || giOf[1]) && !g_instanceEmissiveBuffer) UploadInstanceEmissive();
        for (int kind = 0; kind < 2; kind++)
        {
        GIView& giView = *giViewOf[kind];
        if (giOf[kind] && (!giView.bindings || giView.boundVersion != g_bindingsVersion || (giView.hitA && !giView.splitBindings) ||
                           (giView.hitA && giView.boundMaterialVersion != screenMaterial.version)))
        {
            auto desc = nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(4, view.guide.texture))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(5, g_blueNoise))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(6, g_instanceEmissiveBuffer))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(7, giView.environment.texture))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(8, g_giLightBuffer))
                .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, giView.scale > 1 ? giView.low.Get() : giView.output.texture.Get()))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, giView.relaxIn0))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(2, giView.relaxIn1))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(GIConstants)));
            giView.bindings = g_device->createBindingSet(desc, g_giLayout);
            giView.splitBindings = nullptr;
            if (giView.hitA)
            {
                // The screen material, or the input in its place (not read: the screen trace is off without it)
                const bool material = screenMaterial.albedo && screenMaterial.specular;
                desc.addItem(nvrhi::BindingSetItem::Texture_UAV(3, giView.hitA))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(4, giView.hitB))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(5, giView.hitC))
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(9, material ? screenMaterial.albedo.texture.Get() : view.input.texture.Get()))
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(10, material ? screenMaterial.specular.texture.Get() : view.input.texture.Get()))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_UAV(6, giView.queue))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_UAV(7, giView.counter))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_UAV(8, giView.args));
                giView.splitBindings = g_device->createBindingSet(desc, g_giSplitLayout);
                giView.boundMaterialVersion = screenMaterial.version;
            }
            giView.boundVersion = g_bindingsVersion;
        }
        giOf[kind] = giOf[kind] && giView.bindings;
        }
        const bool anyGI = giOf[0] || giOf[1];

        if (anyGI || debug)
        {
            std::lock_guard<std::mutex> lock(g_giLightMutex);
            if (g_giLightsChanged)
            {
                g_giLightsChanged = false;
                g_giLightCount = static_cast<uint32_t>(std::min<size_t>(g_giLightData.size() / GILightFloats, MaxGILights));
                if (g_giLightCount > 0)
                    g_commandList->writeBuffer(g_giLightBuffer, g_giLightData.data(), g_giLightCount * GILightFloats * sizeof(float));
            }
            g_commandList->setBufferState(g_giLightBuffer, nvrhi::ResourceStates::ShaderResource);
            g_commandList->commitBarriers();
            giConstantsOf[0].lightCount = giConstantsOf[1].lightCount = g_giLightCount;
            debugConstants.lightCount = g_giLightCount;
        }

        g_commandList->setEnableAutomaticBarriers(false); // shared textures, see CreateSharedTexture

        // Denoiser guides, before the shadow rays: a guide debug view replaces the mask (the shared mask can't take a
        // UAV barrier between two dispatches writing it)
        const FrameCamera& camera = g_frameCameras[index];
        const int guideDebugMode = g_guideDebugMode.load();
        bool guidesDebug = false, guidesRan = false;
        if (view.guide && camera.valid && g_guidesPipeline && g_prevTransformBuffer)
        {
            if (!view.guideBindings || view.guideBoundVersion != g_bindingsVersion)
            {
                view.guideBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                    .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                    .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                    .addItem(nvrhi::BindingSetItem::Texture_SRV(4, view.guide.texture))
                    .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(5, g_prevTransformBuffer))
                    .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.viewZ))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(1, view.normalRoughness))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(2, view.motion))
                    .addItem(nvrhi::BindingSetItem::Texture_UAV(3, view.mask.texture))
                    .addItem(nvrhi::BindingSetItem::ConstantBuffer(0, g_guidesConstants)),
                    g_guidesLayout);
                view.guideBoundVersion = g_bindingsVersion;
            }

            if (view.guideBindings)
            {
                GuideConstants guide = {};
                memcpy(guide.projection, camera.projection, sizeof(guide.projection));
                memcpy(guide.cameraPos, camera.cameraPos, sizeof(guide.cameraPos));
                memcpy(guide.cameraToWorld, camera.cameraToWorld, sizeof(guide.cameraToWorld));
                memcpy(guide.prevViewProj, view.prevViewProj, sizeof(guide.prevViewProj));
                memcpy(guide.lightDir, constants.lightDir, sizeof(guide.lightDir));
                guide.debugMode = guideDebugMode < GuideDebugPenumbra ? static_cast<uint32_t>(std::max(0, guideDebugMode)) : 0u;
                guide.width = constants.width;
                guide.height = constants.height;
                guide.hasPrev = view.hasPrev ? 1u : 0u;
                guide.rayMask = camera.rayMask;
                g_commandList->writeBuffer(g_guidesConstants, &guide, sizeof(guide));

                g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_guidesPipeline).addBindingSet(view.guideBindings).addBindingSet(g_textureTable));
                g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);

                memcpy(view.prevViewProj, camera.viewProj, sizeof(view.prevViewProj));
                view.hasPrev = true;
                guidesRan = true;
                guidesDebug = guideDebugMode > 0 && guideDebugMode < GuideDebugPenumbra;
            }
        }

        // SIGMA denoises the single ray: the shadow rays leave the mask to SigmaResolve.hlsl
        const bool shadowRays = constants.samples > 0;
        const bool denoise = shadowRays && (constants.flags & 1u) && !(constants.flags & 2u) && guidesRan && view.sigmaOutput &&
                             g_resolvePipeline && !view.sigmaFailed;
        if (denoise) constants.flags |= 4u; // FlagNoMask

        if (!guidesDebug && shadowRays)
        {
            BeginSection(GpuShadows);
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_shadowPipeline).addBindingSet(view.bindings).addBindingSet(g_textureTable));
            g_commandList->setPushConstants(&constants, sizeof(constants));
            g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);
            EndSection(GpuShadows);
        }

        if (debug)
        {
            memcpy(debugConstants.ocean, camera.ocean, sizeof(debugConstants.ocean));
            memcpy(debugConstants.oceanColor, camera.oceanColor, sizeof(debugConstants.oceanColor));
            debugConstants.rayMask = camera.rayMask;
            BeginSection(GpuDebug);
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_debugPipeline).addBindingSet(debugView.bindings).addBindingSet(g_textureTable));
            g_commandList->setPushConstants(&debugConstants, sizeof(debugConstants));
            g_commandList->dispatch((debugConstants.width + 7) / 8, (debugConstants.height + 7) / 8);
            EndSection(GpuDebug);
        }

        // ReLAX denoises the GI: the rays leave the output to GIResolve.hlsl
        GIDenoiserSettings giDenoiser;
        {
            std::lock_guard<std::mutex> lock(g_giDenoiserMutex);
            giDenoiser = g_giDenoiser;
        }
        // The reflections: ReLAX specular, their own settings
        GIDenoiserSettings reflectionDenoiser;
        {
            std::lock_guard<std::mutex> lock(g_giDenoiserMutex);
            reflectionDenoiser = g_reflectionDenoiser;
        }
        if (rayReconstruction) giDenoiser.mode = reflectionDenoiser.mode = 0;
        // (KSPRT_SetReflectionDenoiser stores the specular modes already)
        const GIDenoiserSettings* denoiserOf[2] = { &giDenoiser, &reflectionDenoiser };
        bool giDenoiseOf[2] = {};
        bool splitOf[2] = {};
        // The rays' thread groups along x: half the pixels with the checkerboard
        auto groupsX = [](const GIConstants& c) { return ((c.checkerboard ? (c.width + 1) / 2 : c.width) + 7) / 8; };
        for (int kind = 0; kind < 2; kind++)
        {
            if (!giOf[kind]) continue;
            GIView& giView = *giViewOf[kind];
            GIConstants& giConstants = giConstantsOf[kind];
            const int mode = denoiserOf[kind]->mode;
            giDenoiseOf[kind] = mode != 0 && guidesRan && !guidesDebug && g_giResolvePipeline[kind] && !giView.relaxFailed;
            if (giDenoiseOf[kind])
                giConstants.flags = 1u | (Denoiser::IsSh(mode) ? 2u : 0u) | (Denoiser::IsReblur(mode) ? 16u : 0u); // FlagDenoise, FlagSh, FlagReblur
            if (g_giSpecular.load()) giConstants.flags |= 4u; // FlagSpecular
            if (g_eonDiffuse.load()) giConstants.flags |= 8u; // FlagEon
            if (rayReconstruction && kind == 1) giConstants.flags |= 32u; // FlagHitDistance
            giConstants.missAmbient = g_missAmbient.load();
            // Checkerboard: NRD's valid pixels (BLACK: the diffuse instance's where (x ^ y ^ frameIndex) is even, the
            // specular's where odd), frameIndex the one DenoiseGI passes (relaxFrame before it counts this frame)
            giView.checkerboard = giDenoiseOf[kind] && giConstants.mode == 0 && (g_giCheckerboard.load() & (1u << kind)) != 0;
            giConstants.checkerboard = giView.checkerboard ? 1u | (((giView.relaxFrame ^ (kind == 1 ? 1u : 0u)) & 1u) << 1) : 0u;
            memcpy(giConstants.cameraPos, camera.cameraPos, sizeof(giConstants.cameraPos));
            memcpy(giConstants.ocean, camera.ocean, sizeof(giConstants.ocean));
            memcpy(giConstants.oceanColor, camera.oceanColor, sizeof(giConstants.oceanColor));
            giConstants.rayMask = camera.rayMask;
            memcpy(giConstants.lightDir, constants.lightDir, sizeof(giConstants.lightDir));
            memcpy(giConstants.viewProj, camera.viewProj, sizeof(giConstants.viewProj));
            const ScreenTraceSettings& screenTrace = screenTraceOf[kind];
            if (screenTracedOf[kind])
            {
                giConstants.ssFlags = 1u | (screenTrace.emission ? 2u : 0u); // SsEnabled, SsEmission
                giConstants.ssSteps = screenTrace.steps;
                giConstants.ssMaxDistance = screenTrace.maxDistance;
                giConstants.ssThickness = screenTrace.thickness;
            }

            // Split (the trace pass fills the hit record, the shade pass lights it): dispatched below, both kinds' passes
            // side by side between the barriers
            splitOf[kind] = giView.splitBindings && (giConstants.mode == 0 || giConstants.mode == GIModeScreenTrace) && g_giPipeline[GITraceVariant(kind == 1)] && g_giPipeline[GIShadeVariant(kind == 1)];
            if (splitOf[kind] && !(screenTracedOf[kind] && g_giPipeline[GIScreenVariant(kind == 1)] && g_giPipeline[GIArgs]))
                giConstants.ssFlags = 0; // no screen trace: the trace pass takes every pixel
            if (!splitOf[kind])
            {
                const GpuSection section = kind == 1 ? GpuReflections : GpuGI;
                BeginSection(section);
                g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giPipeline[GIVariantOf(kind == 1, giConstants.mode != 0)]).addBindingSet(giView.bindings).addBindingSet(g_textureTable));
                g_commandList->setPushConstants(&giConstants, sizeof(giConstants));
                g_commandList->dispatch(groupsX(giConstants), (giConstants.height + 7) / 8);
                EndSection(section);
            }
        }
        if (splitOf[0] || splitOf[1])
        {
            auto computeState = [&](int kind, GIVariant variant)
            {
                return nvrhi::ComputeState().setPipeline(g_giPipeline[variant]).addBindingSet(giViewOf[kind]->splitBindings).addBindingSet(g_textureTable);
            };
            bool screenOf[2] = {};
            for (int kind = 0; kind < 2; kind++)
                screenOf[kind] = splitOf[kind] && (giConstantsOf[kind].ssFlags & 1u);

            if (screenOf[0] || screenOf[1])
            {
                // The screen trace: the queues emptied, each ray marched in the depth buffer, the ones it can't settle
                // queued, the trace pass's dispatch from their count
                for (int kind = 0; kind < 2; kind++)
                    if (screenOf[kind]) g_commandList->clearBufferUInt(giViewOf[kind]->counter, 0);
                GlobalUavBarrier();
                for (int kind = 0; kind < 2; kind++)
                {
                    if (!screenOf[kind]) continue;
                    const GIConstants& giConstants = giConstantsOf[kind];
                    const GpuSection screen = kind == 1 ? GpuReflectionsScreen : GpuGIScreen;
                    BeginSection(screen);
                    g_commandList->setComputeState(computeState(kind, GIScreenVariant(kind == 1)));
                    g_commandList->setPushConstants(&giConstants, sizeof(giConstants));
                    g_commandList->dispatch(groupsX(giConstants), (giConstants.height + 7) / 8);
                    EndSection(screen);
                }
                GlobalUavBarrier();
                for (int kind = 0; kind < 2; kind++)
                {
                    if (!screenOf[kind]) continue;
                    g_commandList->setComputeState(computeState(kind, GIArgs));
                    g_commandList->setPushConstants(&giConstantsOf[kind], sizeof(GIConstants));
                    g_commandList->dispatch(1, 1, 1);
                }
                GlobalUavBarrier();
                for (int kind = 0; kind < 2; kind++)
                    if (screenOf[kind]) g_commandList->setBufferState(giViewOf[kind]->args, nvrhi::ResourceStates::IndirectArgument);
                g_commandList->commitBarriers();
            }

            // The rays: the queued ones (indirect) after the screen trace, every pixel without it
            for (int kind = 0; kind < 2; kind++)
            {
                if (!splitOf[kind]) continue;
                const GIConstants& giConstants = giConstantsOf[kind];
                const GpuSection trace = kind == 1 ? GpuReflectionsTrace : GpuGITrace;
                BeginSection(trace);
                if (screenOf[kind])
                {
                    g_commandList->setComputeState(computeState(kind, GITraceVariant(kind == 1)).setIndirectParams(giViewOf[kind]->args));
                    g_commandList->setPushConstants(&giConstants, sizeof(giConstants));
                    g_commandList->dispatchIndirect(0);
                }
                else
                {
                    g_commandList->setComputeState(computeState(kind, GITraceVariant(kind == 1)));
                    g_commandList->setPushConstants(&giConstants, sizeof(giConstants));
                    g_commandList->dispatch(groupsX(giConstants), (giConstants.height + 7) / 8);
                }
                EndSection(trace);
            }
            for (int kind = 0; kind < 2; kind++)
                if (screenOf[kind]) g_commandList->setBufferState(giViewOf[kind]->args, nvrhi::ResourceStates::UnorderedAccess);

            GlobalUavBarrier();
            for (int kind = 0; kind < 2; kind++)
            {
                if (!splitOf[kind]) continue;
                const GIConstants& giConstants = giConstantsOf[kind];
                const GpuSection shade = kind == 1 ? GpuReflectionsShade : GpuGIShade;
                BeginSection(shade);
                g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giPipeline[GIShadeVariant(kind == 1)]).addBindingSet(giViewOf[kind]->splitBindings).addBindingSet(g_textureTable));
                g_commandList->setPushConstants(&giConstants, sizeof(giConstants));
                g_commandList->dispatch(groupsX(giConstants), (giConstants.height + 7) / 8);
                EndSection(shade);
            }
        }

        if (denoise && !guidesDebug)
        {
            Denoiser::Frame frame;
            frame.width = static_cast<uint16_t>(constants.width);
            frame.height = static_cast<uint16_t>(constants.height);
            NrdMatrices(camera, frame.viewToClip, frame.worldToView);
            if (view.sigmaHistory)
            {
                memcpy(frame.viewToClipPrev, view.sigmaPrevViewToClip, sizeof(frame.viewToClipPrev));
                memcpy(frame.worldToViewPrev, view.sigmaPrevWorldToView, sizeof(frame.worldToViewPrev));
            }
            else
            {
                memcpy(frame.viewToClipPrev, frame.viewToClip, sizeof(frame.viewToClipPrev));
                memcpy(frame.worldToViewPrev, frame.worldToView, sizeof(frame.worldToViewPrev));
            }
            memcpy(frame.lightDirection, constants.lightDir, sizeof(frame.lightDirection));
            frame.frameIndex = view.sigmaFrame++;
            {
                std::lock_guard<std::mutex> lock(g_sigmaTuningMutex);
                frame.planeDistanceSensitivity = g_sigmaTuning.planeDistanceSensitivity;
                frame.maxStabilizedFrameNum = camera.stabilizedFrames >= 0
                    ? std::min(g_sigmaTuning.maxStabilizedFrameNum, static_cast<uint32_t>(camera.stabilizedFrames))
                    : g_sigmaTuning.maxStabilizedFrameNum;
                frame.disocclusionThreshold = g_sigmaTuning.disocclusionThreshold;
                frame.splitScreen = g_sigmaTuning.splitScreen;
            }
            frame.restart = !view.sigmaHistory;
            frame.viewZ = NativeResource(view.viewZ);
            frame.normalRoughness = NativeResource(view.normalRoughness);
            frame.motion = NativeResource(view.motion);
            frame.penumbra = NativeResource(view.penumbra);
            frame.output = NativeResource(view.sigmaOutput);

            BeginSection(GpuDenoise);
            g_commandList->commitBarriers();
            auto* native = static_cast<ID3D12GraphicsCommandList*>(static_cast<void*>(
                g_commandList->getNativeObject(nvrhi::ObjectTypes::D3D12_GraphicsCommandList)));

            std::string error;
            bool denoised = Denoiser::Denoise(index, g_d3d12Device, KSPD3D12_GetQueue(), native, frame, error);

            // NRD bound its own descriptor heaps and pipelines
            g_commandList->clearState();

            if (denoised)
            {
                // SIGMA's last pass wrote its output as a UAV, read as a UAV next: no transition to order them
                D3D12_RESOURCE_BARRIER barrier = {};
                barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
                native->ResourceBarrier(1, &barrier);

                if (!view.resolveBindings || !view.sigmaHistory)
                {
                    view.resolveBindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                        .addItem(nvrhi::BindingSetItem::Texture_SRV(0, view.input.texture))
                        .addItem(nvrhi::BindingSetItem::Texture_UAV(0, view.mask.texture))
                        .addItem(nvrhi::BindingSetItem::Texture_UAV(1, view.sigmaOutput))
                        .addItem(nvrhi::BindingSetItem::PushConstants(0, 8)),
                        g_resolveLayout);
                }

                const uint32_t size[2] = { constants.width, constants.height };
                g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_resolvePipeline).addBindingSet(view.resolveBindings));
                g_commandList->setPushConstants(size, sizeof(size));
                g_commandList->dispatch((constants.width + 7) / 8, (constants.height + 7) / 8);

                memcpy(view.sigmaPrevViewToClip, frame.viewToClip, sizeof(view.sigmaPrevViewToClip));
                memcpy(view.sigmaPrevWorldToView, frame.worldToView, sizeof(view.sigmaPrevWorldToView));
                view.sigmaHistory = true;
            }
            else
            {
                // The mask wasn't written this frame: the raw rays again from the next one
                Log("shadow view " + std::to_string(index) + ": SIGMA failed (" + error + "), raw shadow rays instead");
                view.sigmaFailed = true;
            }
            EndSection(GpuDenoise);
        }
        else
        {
            // Diagnostics: a frame without denoising (the history restarts afterwards: a visible pop)
            if (view.sigmaHistory && (constants.flags & 1u) && view.historyResetLogs < 40)
            {
                view.historyResetLogs++;
                Log("shadow view " + std::to_string(index) + ": SIGMA skipped a frame (guides " + (guidesRan ? "ran" : "didn't run") +
                    ", camera " + (camera.valid ? "valid" : "invalid") + ", guides debug " + (guidesDebug ? "on" : "off") + "), history restarts");
            }
            view.sigmaHistory = false; // history restarts when denoising resumes
        }

        for (int kind = 0; kind < 2; kind++)
        {
            if (!giOf[kind]) continue;
            GIView& giView = *giViewOf[kind];
            if (giDenoiseOf[kind])
                DenoiseGI(GIViewSlot(index, kind == 1), giView, view, camera, *denoiserOf[kind]);
            else
                giView.relaxMode = 0; // history restarts when denoising resumes
            if (giView.scale > 1 && !giDenoiseOf[kind]) // denoised: GIResolve.hlsl upsampled it
                UpsampleGI(giView, view);
            if (giDenoiseOf[kind] && !giView.relaxFailed && giView.validation && g_nrdValidation.load() == kind + 1)
                OverlayValidation(giView);
        }

        g_commandList->setEnableAutomaticBarriers(true);
        EndTimers();
        g_commandList->close();
        g_device->executeCommandList(g_commandList);

        view.rayReconstructionFrame = rayReconstruction ? frameCount : 0;
        view.rayReconstructionRays = rayReconstruction && giOf[1];

        KSPD3D12_D3D12ToD3D11();
        KSPD3D12_CopyFromShared(view.mask.shared.get());
        if (debug)
            KSPD3D12_CopyFromShared(debugView.output.shared.get());
        for (int kind = 0; kind < 2; kind++)
            if (giOf[kind]) KSPD3D12_CopyFromShared(giViewOf[kind]->output.shared.get());

        if (CheckDeviceLost())
            return;

        g_device->runGarbageCollection();
    }

    // Render thread, at the upscale event: a view's textures for the ray reconstruction's guides (Upscaling.h), false if it
    // didn't run for it this frame (g_frameCount is the main thread's, which can be a frame ahead)
    bool RayReconstructionGuides(int index, Upscaling::GuideView& result)
    {
        if (index < 0 || index >= MaxViews) return false;
        const CameraView& view = g_cameraViews[index];
        const ScreenMaterialView& material = g_screenMaterials[index];
        const GIView& reflections = g_giViews[GIViewSlot(index, true)];
        if (view.rayReconstructionFrame == 0 || g_frameCount.load() > view.rayReconstructionFrame + 1 ||
            !view.input || !view.guide || !material.albedo || !material.specular)
            return false;
        result.input = NativeResource(view.input.texture);
        result.guide = NativeResource(view.guide.texture);
        result.albedo = NativeResource(material.albedo.texture);
        result.specular = NativeResource(material.specular.texture);
        result.reflectionRays = view.rayReconstructionRays && reflections.relaxIn0 ? NativeResource(reflections.relaxIn0) : nullptr;
        result.width = view.input.width;
        result.height = view.input.height;
        const WaterView& water = g_waterViews[index];
        if (water.normalsReady && water.normals->getDesc().width == result.width && water.normals->getDesc().height == result.height)
        {
            result.waterNormals = NativeResource(water.normals);
            result.waterReflected = water.reflected;
        }

        // Without the projection's jitter: KSP's cameras have no other offset
        FrameCamera camera = g_frameCameras[index];
        camera.projection[2] = camera.projection[3] = 0.0f;
        memcpy(result.cameraPos, camera.cameraPos, sizeof(result.cameraPos));
        NrdMatrices(camera, result.viewToClip, result.worldToView); // column vectors stored by columns: row vectors by rows
        return true;
    }

    // Render thread, in a water event's command list: its shadow mask and normals (WaterView). Returns whether the mask is
    // written, to be copied to Unity's
    bool RenderWater(int index, intptr_t data, const GlassView& glass, const FrameCamera& camera, float maxDistance)
    {
        WaterView& water = g_waterViews[index];
        const uint32_t width = glass.positions.width, height = glass.positions.height;
        if (Upscaling::RayReconstructs(index))
        {
            if (!water.normals || water.normals->getDesc().width != width || water.normals->getDesc().height != height)
                water.normals = g_device->createTexture(nvrhi::TextureDesc()
                    .setWidth(width).setHeight(height).setFormat(nvrhi::Format::RGBA16_FLOAT)
                    .setInitialState(nvrhi::ResourceStates::ShaderResource).setKeepInitialState(true)
                    .setDebugName("water normals"));
            if (water.normals)
            {
                // The shared texture stays in COMMON (CreateSharedTexture): only ours is transitioned
                g_commandList->setTextureState(water.normals, nvrhi::AllSubresources, nvrhi::ResourceStates::CopyDest);
                g_commandList->commitBarriers();
                g_commandList->setEnableAutomaticBarriers(false);
                g_commandList->copyTexture(water.normals, nvrhi::TextureSlice(), glass.normals.texture, nvrhi::TextureSlice());
                g_commandList->setEnableAutomaticBarriers(true);
                water.normalsReady = true;
                water.reflected = (data & GlassNoMirrors) == 0;
            }
        }
        if (!(data & GlassWaterShadows) || !water.mask || !g_shadowPipeline || water.mask.width != width || water.mask.height != height)
            return false;

        if (!water.penumbra || water.penumbra->getDesc().width != width || water.penumbra->getDesc().height != height)
        {
            water.penumbra = g_device->createTexture(nvrhi::TextureDesc()
                .setWidth(width).setHeight(height).setFormat(nvrhi::Format::R16_FLOAT).setIsUAV(true)
                .setInitialState(nvrhi::ResourceStates::UnorderedAccess).setKeepInitialState(true)
                .setDebugName("water penumbra"));
            water.bindings = nullptr;
            if (!water.penumbra) return false;
        }
        if (!water.bindings || water.boundVersion != g_bindingsVersion || water.boundPositions != glass.positions.texture)
        {
            water.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, glass.positions.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(4, g_blueNoise))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(5, glass.positions.texture)) // FlagGuide: off
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, water.mask.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, water.penumbra))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(ShadowConstants))),
                g_shadowLayout);
            water.boundVersion = g_bindingsVersion;
            water.boundPositions = glass.positions.texture;
            if (!water.bindings) return false;
        }

        // The rays from the water itself (not in the scene), the same pattern every frame: averaged over the pixels around
        // (OceanShade.hlsl), not through the frames.
        ShadowConstants constants = {};
        memcpy(constants.lightDir, g_glassLightDir[index], sizeof(constants.lightDir));
        constants.maxDistance = maxDistance;
        constants.width = width;
        constants.height = height;
        constants.cosSunRadius = g_glassCosSunRadius[index];
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            constants.samples = g_waterRequests[index].samples;
        }
        // Ray Reconstruction denoises them through the frames: another pattern each
        constants.frame = Upscaling::RayReconstructs(index) ? static_cast<uint32_t>(g_frameCount.load() & 0xFFFF) : 0;
        constants.rayMask = camera.rayMask;
        g_commandList->setAccelStructState(g_tlas, nvrhi::ResourceStates::AccelStructRead);
        g_commandList->setTextureState(g_blueNoise, nvrhi::AllSubresources, nvrhi::ResourceStates::ShaderResource);
        g_commandList->setBufferState(g_geometryBuffer, nvrhi::ResourceStates::ShaderResource);
        g_commandList->setBufferState(g_vertexDataPool.buffer, nvrhi::ResourceStates::ShaderResource);
        g_commandList->commitBarriers();
        g_commandList->setEnableAutomaticBarriers(false); // shared textures
        g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_shadowPipeline).addBindingSet(water.bindings).addBindingSet(g_textureTable));
        g_commandList->setPushConstants(&constants, sizeof(constants));
        g_commandList->dispatch((width + 7) / 8, (height + 7) / 8);
        g_commandList->setEnableAutomaticBarriers(true);
        return true;
    }

    // Render thread: Unity's mask of a view's water shadows, new or gone
    void UpdateWaterView(int index)
    {
        ID3D11Texture2D* mask = nullptr;
        {
            std::lock_guard<std::mutex> lock(g_viewMutex);
            WaterViewRequest& request = g_waterRequests[index];
            if (!request.pending) return;
            request.pending = false;
            std::swap(mask, request.mask);
        }
        WaterView& water = g_waterViews[index];
        if (water.bindings) g_device->waitForIdle(); // the previous one may still be in use
        water.bindings = nullptr;
        water.mask = SharedTexture();
        if (!mask) return;
        CreateSharedTexture(mask, true, "Water view " + std::to_string(index) + " shadows", water.mask);
        mask->Release();
    }

    // The glass mirrors of a shadow view (RenderEvent_Glass, after the view's shadow event in the same camera: its TLAS
    // and frame camera): later in Unity's frame than the shadows, as the glass G-buffer has what is drawn after the
    // opaque pass (Scatterer's ocean). One exact ray per pixel, the specular highlights at the hits (FlagSpecular) as
    // the reflections', never denoised.
    void RenderGlass(intptr_t data)
    {
        const int index = static_cast<int>(data & 0xFF);
        if (CheckDeviceLost() || index < 0 || index >= MaxViews)
            return;

        GIConstants glassConstants = {};
        UpdateWaterView(index);
        if (!UpdateGlassView(index, glassConstants))
            return;
        const bool mirrors = (data & GlassNoMirrors) == 0;
        GlassView& glassView = g_glassViews[index];
        const FrameCamera& camera = g_frameCameras[index];
        if (!camera.valid || !g_tlas || !g_geometryBuffer || !g_vertexDataPool.buffer || !g_giPipeline[GIMirror])
            return;

        if (mirrors) KSPD3D12_CopyToShared(glassView.environment.shared.get());
        KSPD3D12_CopyToShared(glassView.positions.shared.get());
        KSPD3D12_CopyToShared(glassView.normals.shared.get());
        KSPD3D12_D3D11ToD3D12();

        g_commandList->open();
        BeginTimers();

        BeginSection(GpuGlass);
        const bool waterShadows = (data & GlassWater) && RenderWater(index, data, glassView, camera, glassConstants.shadowMaxDistance);

        if (!g_instanceEmissiveBuffer) UploadInstanceEmissive();
        if (!glassView.bindings || glassView.boundVersion != g_bindingsVersion)
        {
            // The ReLAX inputs aren't written (never denoised): the output again
            glassView.bindings = g_device->createBindingSet(nvrhi::BindingSetDesc()
                .addItem(nvrhi::BindingSetItem::Texture_SRV(0, glassView.positions.texture))
                .addItem(nvrhi::BindingSetItem::RayTracingAccelStruct(1, g_tlas))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(2, g_geometryBuffer))
                .addItem(nvrhi::BindingSetItem::TypedBuffer_SRV(3, g_vertexDataPool.buffer, g_vertexDataPool.format))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(4, glassView.normals.texture))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(5, g_blueNoise))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(6, g_instanceEmissiveBuffer))
                .addItem(nvrhi::BindingSetItem::Texture_SRV(7, glassView.environment.texture))
                .addItem(nvrhi::BindingSetItem::StructuredBuffer_SRV(8, g_giLightBuffer))
                .addItem(nvrhi::BindingSetItem::Sampler(0, g_alphaSampler))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(0, glassView.output.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(1, glassView.output.texture))
                .addItem(nvrhi::BindingSetItem::Texture_UAV(2, glassView.output.texture))
                .addItem(nvrhi::BindingSetItem::PushConstants(0, sizeof(GIConstants))),
                g_giLayout);
            glassView.boundVersion = g_bindingsVersion;
        }

        const bool traced = mirrors && glassView.bindings != nullptr;
        if (traced)
        {
            {
                std::lock_guard<std::mutex> lock(g_giLightMutex);
                if (g_giLightsChanged)
                {
                    g_giLightsChanged = false;
                    g_giLightCount = static_cast<uint32_t>(std::min<size_t>(g_giLightData.size() / GILightFloats, MaxGILights));
                    if (g_giLightCount > 0)
                        g_commandList->writeBuffer(g_giLightBuffer, g_giLightData.data(), g_giLightCount * GILightFloats * sizeof(float));
                }
            }
            glassConstants.lightCount = g_giLightCount;

            // What the rays read, as in RenderView (automatic barriers off for the shared textures)
            g_commandList->setAccelStructState(g_tlas, nvrhi::ResourceStates::AccelStructRead);
            g_commandList->setTextureState(g_blueNoise, nvrhi::AllSubresources, nvrhi::ResourceStates::ShaderResource);
            g_commandList->setBufferState(g_geometryBuffer, nvrhi::ResourceStates::ShaderResource);
            g_commandList->setBufferState(g_instanceEmissiveBuffer, nvrhi::ResourceStates::ShaderResource);
            g_commandList->setBufferState(g_vertexDataPool.buffer, nvrhi::ResourceStates::ShaderResource);
            g_commandList->setBufferState(g_giLightBuffer, nvrhi::ResourceStates::ShaderResource);
            g_commandList->commitBarriers();
            g_commandList->setEnableAutomaticBarriers(false);

            glassConstants.flags = 4u | (g_eonDiffuse.load() ? 8u : 0u); // FlagSpecular, FlagEon
            memcpy(glassConstants.cameraPos, camera.cameraPos, sizeof(glassConstants.cameraPos));
            memcpy(glassConstants.ocean, camera.ocean, sizeof(glassConstants.ocean));
            memcpy(glassConstants.oceanColor, camera.oceanColor, sizeof(glassConstants.oceanColor));
            glassConstants.rayMask = camera.rayMask;
            memcpy(glassConstants.lightDir, g_glassLightDir[index], sizeof(glassConstants.lightDir));
            g_commandList->setComputeState(nvrhi::ComputeState().setPipeline(g_giPipeline[GIMirror]).addBindingSet(glassView.bindings).addBindingSet(g_textureTable));
            g_commandList->setPushConstants(&glassConstants, sizeof(glassConstants));
            g_commandList->dispatch((glassConstants.width + 7) / 8, (glassConstants.height + 7) / 8);

            g_commandList->setEnableAutomaticBarriers(true);
        }
        EndSection(GpuGlass);

        EndTimers();
        g_commandList->close();
        g_device->executeCommandList(g_commandList);

        KSPD3D12_D3D12ToD3D11();
        if (traced) KSPD3D12_CopyFromShared(glassView.output.shared.get());
        if (waterShadows) KSPD3D12_CopyFromShared(g_waterViews[index].mask.shared.get());
        CheckDeviceLost();
    }

    // Render thread: every shader read again (file first), each pipeline recreated with its existing binding layouts
    // (binding sets stay valid). A shader that fails keeps its previous pipeline.
    void ReloadShaders()
    {
        g_device->waitForIdle();

        struct Entry
        {
            const char* name;
            const void* embedded;
            size_t size;
            nvrhi::ShaderHandle* shader;
            nvrhi::ComputePipelineHandle* pipeline;
            nvrhi::IBindingLayout* layout;
            bool bindless;
        };
        Entry entries[] = {
            { "ShadowRays", g_ShadowRaysCS, sizeof(g_ShadowRaysCS), std::addressof(g_shadowShader), std::addressof(g_shadowPipeline), g_shadowLayout, true },
            { "WorldDebugRays", g_WorldDebugRaysCS, sizeof(g_WorldDebugRaysCS), std::addressof(g_debugShader), std::addressof(g_debugPipeline), g_debugLayout, true },
            { "IndirectRaysDiffuse", g_IndirectRaysDiffuseCS, sizeof(g_IndirectRaysDiffuseCS), std::addressof(g_giShader[GIDiffuse]), std::addressof(g_giPipeline[GIDiffuse]), g_giLayout, true },
            { "IndirectRaysDiffuseDebug", g_IndirectRaysDiffuseDebugCS, sizeof(g_IndirectRaysDiffuseDebugCS), std::addressof(g_giShader[GIDiffuseDebug]), std::addressof(g_giPipeline[GIDiffuseDebug]), g_giLayout, true },
            { "IndirectRaysSpecular", g_IndirectRaysSpecularCS, sizeof(g_IndirectRaysSpecularCS), std::addressof(g_giShader[GISpecular]), std::addressof(g_giPipeline[GISpecular]), g_giLayout, true },
            { "IndirectRaysSpecularDebug", g_IndirectRaysSpecularDebugCS, sizeof(g_IndirectRaysSpecularDebugCS), std::addressof(g_giShader[GISpecularDebug]), std::addressof(g_giPipeline[GISpecularDebug]), g_giLayout, true },
            { "IndirectRaysMirror", g_IndirectRaysMirrorCS, sizeof(g_IndirectRaysMirrorCS), std::addressof(g_giShader[GIMirror]), std::addressof(g_giPipeline[GIMirror]), g_giLayout, true },
            { "IndirectTraceDiffuse", g_IndirectTraceDiffuseCS, sizeof(g_IndirectTraceDiffuseCS), std::addressof(g_giShader[GITraceDiffuse]), std::addressof(g_giPipeline[GITraceDiffuse]), g_giSplitLayout, true },
            { "IndirectShadeDiffuse", g_IndirectShadeDiffuseCS, sizeof(g_IndirectShadeDiffuseCS), std::addressof(g_giShader[GIShadeDiffuse]), std::addressof(g_giPipeline[GIShadeDiffuse]), g_giSplitLayout, true },
            { "IndirectTraceSpecular", g_IndirectTraceSpecularCS, sizeof(g_IndirectTraceSpecularCS), std::addressof(g_giShader[GITraceSpecular]), std::addressof(g_giPipeline[GITraceSpecular]), g_giSplitLayout, true },
            { "IndirectShadeSpecular", g_IndirectShadeSpecularCS, sizeof(g_IndirectShadeSpecularCS), std::addressof(g_giShader[GIShadeSpecular]), std::addressof(g_giPipeline[GIShadeSpecular]), g_giSplitLayout, true },
            { "IndirectScreenDiffuse", g_IndirectScreenDiffuseCS, sizeof(g_IndirectScreenDiffuseCS), std::addressof(g_giShader[GIScreenDiffuse]), std::addressof(g_giPipeline[GIScreenDiffuse]), g_giSplitLayout, true },
            { "IndirectScreenSpecular", g_IndirectScreenSpecularCS, sizeof(g_IndirectScreenSpecularCS), std::addressof(g_giShader[GIScreenSpecular]), std::addressof(g_giPipeline[GIScreenSpecular]), g_giSplitLayout, true },
            { "IndirectArgs", g_IndirectArgsCS, sizeof(g_IndirectArgsCS), std::addressof(g_giShader[GIArgs]), std::addressof(g_giPipeline[GIArgs]), g_giSplitLayout, true },
            { "Skinning", g_SkinningCS, sizeof(g_SkinningCS), std::addressof(g_skinningShader), std::addressof(g_skinningPipeline), g_skinningLayout, false },
            { "Guides", g_GuidesCS, sizeof(g_GuidesCS), std::addressof(g_guidesShader), std::addressof(g_guidesPipeline), g_guidesLayout, true },
            { "SigmaResolve", g_SigmaResolveCS, sizeof(g_SigmaResolveCS), std::addressof(g_resolveShader), std::addressof(g_resolvePipeline), g_resolveLayout, false },
            { "GIResolveDiffuse", g_GIResolveDiffuseCS, sizeof(g_GIResolveDiffuseCS), std::addressof(g_giResolveShader[0]), std::addressof(g_giResolvePipeline[0]), g_giResolveLayout, false },
            { "GIResolveSpecular", g_GIResolveSpecularCS, sizeof(g_GIResolveSpecularCS), std::addressof(g_giResolveShader[1]), std::addressof(g_giResolvePipeline[1]), g_giResolveLayout, false },
            { "GIDownsample", g_GIDownsampleCS, sizeof(g_GIDownsampleCS), std::addressof(g_giDownsampleShader), std::addressof(g_giDownsamplePipeline), g_giDownsampleLayout, false },
            { "GIUpsample", g_GIUpsampleCS, sizeof(g_GIUpsampleCS), std::addressof(g_giUpsampleShader), std::addressof(g_giUpsamplePipeline), g_giUpsampleLayout, false },
            { "NrdValidation", g_NrdValidationCS, sizeof(g_NrdValidationCS), std::addressof(g_validationShader), std::addressof(g_validationPipeline), g_validationLayout, false },
        };

        std::string report;
        for (const Entry& entry : entries)
        {
            std::string source;
            nvrhi::ShaderHandle shader = LoadShader(entry.name, entry.embedded, entry.size, source);
            nvrhi::ComputePipelineDesc desc = nvrhi::ComputePipelineDesc().setComputeShader(shader).addBindingLayout(entry.layout);
            if (entry.bindless) desc.addBindingLayout(g_bindlessLayout);
            nvrhi::ComputePipelineHandle pipeline = shader ? g_device->createComputePipeline(desc) : nullptr;

            if (pipeline)
            {
                *entry.shader = shader;
                *entry.pipeline = pipeline;
                report += std::string(report.empty() ? "" : ", ") + entry.name + " (" + source + ")";
            }
            else
            {
                report += std::string(report.empty() ? "" : ", ") + entry.name + " (FAILED, previous kept)";
            }
        }
        Log("shaders reloaded from " + ShaderDirectory() + ": " + report);
    }

    void __stdcall OnRenderEvent(int eventId)
    {
        if (!g_device) return;

        switch (eventId)
        {
        case RenderEvent_Shutdown:
            ReleaseAll(); // the bridge logs the device release
            g_status = "shut down";
            break;
        case RenderEvent_ReloadShaders: ReloadShaders(); break;
        case RenderEvent_Upscale: Upscaling::Render(); break;
        case RenderEvent_PrepareUpscaler: Upscaling::Prepare(); break;
        default: break;
        }
    }

    void __stdcall OnRenderEventAndData(int eventId, void* data)
    {
        if (!g_device) return;

        switch (eventId)
        {
        case RenderEvent_View: RenderView(reinterpret_cast<intptr_t>(data)); break;
        case RenderEvent_Glass: RenderGlass(reinterpret_cast<intptr_t>(data)); break;
        case RenderEvent_OceanSurface:
            OceanSurface::Render(KSPD3D12_GetD3D11Device(), KSPD3D12_GetD3D11Context(), data);
            if (const char* error = OceanSurface::TakeError(); *error) Log(std::string("Scatterer's ocean surface can't be made: ") + error);
            break;
        default: break;
        }
    }
}

// Gets the D3D12 device from the bridge (created on the GPU of Unity's D3D11 device), and NVRHI on top of it.
// d3d11Resource: Texture.GetNativeTexturePtr() of any texture. Returns true when ray tracing with inline RayQuery
// (tier 1.1) is available.
KSPRT_EXPORT bool KSPRT_Initialize(void* d3d11Resource)
{
    if (g_device)
        return true;

    KSPD3D12_SetLogCallback([](const char* message) { Log(message); });
    Upscaling::SetLog([](const std::string& message) { Log(message); });
    Upscaling::SetGuideSource(&RayReconstructionGuides);
    if (!KSPD3D12_Initialize(d3d11Resource))
    {
        char status[512];
        KSPD3D12_GetStatus(status, sizeof(status));
        g_status = std::string("D3D12 bridge ") + status;
        return false;
    }
    g_bridgeAcquired = true;
    g_d3d11Device = KSPD3D12_GetD3D11Device();
    g_d3d11Context = KSPD3D12_GetD3D11Context();
    g_d3d12Device = KSPD3D12_GetDevice();

    char bridgeStatus[512];
    KSPD3D12_GetStatus(bridgeStatus, sizeof(bridgeStatus));

    D3D12_FEATURE_DATA_D3D12_OPTIONS5 options5 = {};
    g_d3d12Device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &options5, sizeof(options5));
    std::string deviceInfo = std::string(bridgeStatus) + ", ray tracing tier " + RaytracingTierName(options5.RaytracingTier);

    if (options5.RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
        return Fail(deviceInfo + " (inline ray tracing needs tier 1.1)");

    nvrhi::d3d12::DeviceDesc nvrhiDesc;
    nvrhiDesc.errorCB = &g_messageCallback;
    nvrhiDesc.pDevice = g_d3d12Device;
    nvrhiDesc.pGraphicsCommandQueue = KSPD3D12_GetQueue();
    nvrhiDesc.shaderResourceViewHeapSize = 65536; // the alpha texture table takes 16384
    g_device = nvrhi::d3d12::createDevice(nvrhiDesc);
    if (!g_device)
        return Fail("nvrhi::d3d12::createDevice failed");

    g_commandList = g_device->createCommandList();

    if (!CreateShadowPipeline())
        return Fail("shadow pipeline creation failed");

    // NRD (SIGMA shadow denoiser): an instance per shadow view, created at its first denoised frame
    Log(Denoiser::LibraryInfo() + " linked, SIGMA shadow denoiser available");

    g_status = "NVRHI on " + deviceInfo;
    return true;
}

// Copies the status text (null terminated) into buffer, returns its full length
KSPRT_EXPORT int KSPRT_GetStatus(char* buffer, int size)
{
    if (buffer && size > 0)
        strncpy_s(buffer, static_cast<size_t>(size), g_status.c_str(), _TRUNCATE);
    return static_cast<int>(g_status.size());
}

// Pops the oldest log message into buffer. Returns its full length, or -1 when the log is empty.
// A buffer too small truncates the message (call with size 0 first to get the length without popping).
KSPRT_EXPORT int KSPRT_PopLog(char* buffer, int size)
{
    std::lock_guard<std::mutex> lock(g_logMutex);
    if (g_log.empty())
        return -1;

    int length = static_cast<int>(g_log.front().size());
    if (buffer && size > 0)
    {
        strncpy_s(buffer, static_cast<size_t>(size), g_log.front().c_str(), _TRUNCATE);
        g_log.pop_front();
    }
    return length;
}

// Shadow view (one per camera, 0..7): Unity's ray origin texture (ARGBFloat RenderTexture, w = linear view depth),
// shadow mask (R8 RenderTexture, same size) and optional denoiser guides (ARGBHalf, same size: world normal), all
// GetNativeTexturePtr. Adopted on the render thread at the view's next shadow
// event. nullptr releases the view.
KSPRT_EXPORT void KSPRT_SetView(int view, void* inputTexture, void* maskTexture, void* guideTexture)
{
    if (view < 0 || view >= MaxViews) return;

    auto* input = static_cast<ID3D11Texture2D*>(inputTexture);
    auto* mask = static_cast<ID3D11Texture2D*>(maskTexture);
    auto* guide = static_cast<ID3D11Texture2D*>(guideTexture);
    if (input) input->AddRef();
    if (mask) mask->AddRef();
    if (guide) guide->AddRef();

    std::lock_guard<std::mutex> lock(g_viewMutex);
    CameraViewRequest& request = g_viewRequests[view];
    if (request.input) request.input->Release();
    if (request.mask) request.mask->Release();
    if (request.guide) request.guide->Release();
    request.input = input;
    request.mask = mask;
    request.guide = guide;
    request.pending = true;
}

// Camera of a shadow view for the denoiser guides (main thread, every frame): projection P[0][0], P[1][1], P[0][2],
// P[1][2]; position xyz + near plane; camera to world 3x3 rotation, row major; projection * world to camera (GL
// convention, non jittered), 4x4 row major
KSPRT_EXPORT void KSPRT_SetViewCamera(int view, const float* projection, const float* cameraPos, const float* cameraToWorld, const float* viewProj)
{
    if (view < 0 || view >= MaxViews || !projection || !cameraPos || !cameraToWorld || !viewProj) return;

    std::lock_guard<std::mutex> lock(g_viewMutex);
    CameraViewRequest& request = g_viewRequests[view];
    request.hasCamera = true;
    memcpy(request.projection, projection, sizeof(request.projection));
    memcpy(request.cameraPos, cameraPos, sizeof(request.cameraPos));
    for (int row = 0; row < 3; row++)
    {
        for (int column = 0; column < 3; column++)
            request.cameraToWorld[row * 4 + column] = cameraToWorld[row * 3 + column];
        request.cameraToWorld[row * 4 + 3] = 0.0f;
    }
    memcpy(request.viewProj, viewProj, sizeof(request.viewProj));
}

// Scatterer's ocean for the view's next frames (main thread, every frame, before KSPRT_CommitViewFrame): the body's
// center in the ray traced world, the sea level radius (0: no ocean, the rays go through to the seabed), the water's
// albedo (gamma space). Hit by the GI, reflection, glass and world debug rays (Ocean.hlsli).
KSPRT_EXPORT void KSPRT_SetViewOcean(int view, float centerX, float centerY, float centerZ, float radius, float r, float g, float b)
{
    if (view < 0 || view >= MaxViews) return;
    std::lock_guard<std::mutex> lock(g_viewMutex);
    CameraViewRequest& request = g_viewRequests[view];
    const float ocean[4] = { centerX, centerY, centerZ, radius > 0.0f ? radius : 0.0f };
    const float color[4] = { r, g, b, 0.0f };
    memcpy(request.ocean, ocean, sizeof(request.ocean));
    memcpy(request.oceanColor, color, sizeof(request.oceanColor));
}

// The instances the view's rays see (main thread, before KSPRT_CommitViewFrame): an instance mask (NativeScene's
// categories), 0xFF everything. The flight cameras leave the interiors out (they poke through their parts' hulls).
KSPRT_EXPORT void KSPRT_SetViewRayMask(int view, int mask)
{
    if (view < 0 || view >= MaxViews) return;
    std::lock_guard<std::mutex> lock(g_viewMutex);
    g_viewRequests[view].rayMask = static_cast<uint32_t>(mask) & SceneRayMask;
}

// Snapshots the view's current parameters and camera for this frame's render event, returns the slot to pass with it
KSPRT_EXPORT int KSPRT_CommitViewFrame(int view)
{
    if (view < 0 || view >= MaxViews) return -1;

    uint64_t instancesGeneration;
    {
        std::lock_guard<std::mutex> sceneLock(g_sceneMutex);
        instancesGeneration = g_instancesGeneration;
    }

    std::lock_guard<std::mutex> lock(g_viewMutex);
    const int slot = g_viewFrameNext[view];
    g_viewFrameNext[view] = (slot + 1) % ViewFrameSlots;

    CameraViewRequest& frame = g_viewFrames[view][slot];
    frame = g_viewRequests[view];
    frame.input = frame.mask = frame.guide = nullptr; // textures stay with the request
    frame.pending = false;
    frame.instancesGeneration = instancesGeneration;
    return slot;
}

// SIGMA tuning: plane distance sensitivity, stabilized frames (0-7), disocclusion threshold, split screen (0-1, noisy
// input left of it)
KSPRT_EXPORT void KSPRT_SetSigmaSettings(float planeDistanceSensitivity, int maxStabilizedFrameNum, float disocclusionThreshold, float splitScreen)
{
    std::lock_guard<std::mutex> lock(g_sigmaTuningMutex);
    g_sigmaTuning.planeDistanceSensitivity = std::max(planeDistanceSensitivity, 0.0f);
    g_sigmaTuning.maxStabilizedFrameNum = static_cast<uint32_t>(std::clamp(maxStabilizedFrameNum, 0, 7));
    g_sigmaTuning.disocclusionThreshold = std::max(disocclusionThreshold, 0.0f);
    g_sigmaTuning.splitScreen = std::clamp(splitScreen, 0.0f, 1.0f);
}

// Shadow rays in SIGMA mode: one ray per pixel, closest occluder, penumbra for NRD SIGMA
KSPRT_EXPORT void KSPRT_SetSigma(bool enabled)
{
    g_sigma.store(enabled);
}

// Denoiser guide debug view, replacing the shadow mask: 0 off, 1 motion, 2 normals, 3 depth, 4 primary ray hit,
// 5 penumbra (SIGMA mode)
KSPRT_EXPORT void KSPRT_SetGuideDebugMode(int mode)
{
    g_guideDebugMode.store(mode);
}

// Per view shadow parameters: direction towards the light (world space, normalized), maximum ray length, the sun's
// apparent angular radius (radians, 0 = hard shadows) and the rays per pixel spread over its disc
KSPRT_EXPORT void KSPRT_SetShadowParams(int view, float lightX, float lightY, float lightZ, float maxDistance, float sunRadius, int samples)
{
    if (view < 0 || view >= MaxViews) return;

    std::lock_guard<std::mutex> lock(g_viewMutex);
    CameraViewRequest& request = g_viewRequests[view];
    request.lightDir[0] = lightX;
    request.lightDir[1] = lightY;
    request.lightDir[2] = lightZ;
    request.maxDistance = maxDistance;
    request.sunRadius = sunRadius;
    request.samples = samples;
}

// SIGMA's stabilized frames for a view this frame, at most the setting (-1: the setting). Lowered while the sun turns
// relative to the vessel: its shadows slide over surfaces the motion vectors follow, the history would lag behind
KSPRT_EXPORT void KSPRT_SetShadowStabilization(int view, int frames)
{
    if (view < 0 || view >= MaxViews) return;

    std::lock_guard<std::mutex> lock(g_viewMutex);
    g_viewRequests[view].stabilizedFrames = frames;
}

// World debug view of a shadow view: Unity's output texture (ARGBFloat RenderTexture, GetNativeTexturePtr), adopted
// at the view's next shadow event. nullptr releases it. environmentTexture: the GI's or the reflections' (KSPRT_SetGIView),
// for the Lit mode, nullptr without.
KSPRT_EXPORT void KSPRT_SetDebugView(int view, void* outputTexture, void* environmentTexture)
{
    if (view < 0 || view >= MaxViews) return;

    auto* output = static_cast<ID3D11Texture2D*>(outputTexture);
    auto* environment = static_cast<ID3D11Texture2D*>(environmentTexture);
    if (output) output->AddRef();
    if (environment) environment->AddRef();

    std::lock_guard<std::mutex> lock(g_viewMutex);
    DebugViewRequest& request = g_debugRequests[view];
    if (request.output) request.output->Release();
    if (request.environment) request.environment->Release();
    request.output = output;
    request.environment = environment;
    request.pending = true;
}

// Per frame debug view parameters (main thread). enabled = 0 stops tracing it. projection: P[0][0], P[1][1], P[0][2],
// P[1][2]; cameraPos: xyz + near plane; cameraToWorld: 3x3 rotation, row major. sun: the light's color * intensity.
KSPRT_EXPORT void KSPRT_SetDebugParams(int view, int enabled, int mode, const float* projection, const float* cameraPos, const float* cameraToWorld,
                                       float lightX, float lightY, float lightZ, float sunR, float sunG, float sunB,
                                       float maxDistance, float shadowMaxDistance)
{
    if (view < 0 || view >= MaxViews) return;

    std::lock_guard<std::mutex> lock(g_viewMutex);
    DebugViewRequest& request = g_debugRequests[view];
    request.enabled = enabled != 0;
    if (!request.enabled || !projection || !cameraPos || !cameraToWorld) return;

    DebugConstants& c = request.constants;
    memcpy(c.projection, projection, sizeof(c.projection));
    memcpy(c.cameraPos, cameraPos, sizeof(c.cameraPos));
    for (int row = 0; row < 3; row++)
    {
        for (int column = 0; column < 3; column++)
            c.cameraToWorld[row * 4 + column] = cameraToWorld[row * 3 + column];
        c.cameraToWorld[row * 4 + 3] = 0.0f;
    }
    c.lightDir[0] = lightX;
    c.lightDir[1] = lightY;
    c.lightDir[2] = lightZ;
    c.sunColor[0] = sunR;
    c.sunColor[1] = sunG;
    c.sunColor[2] = sunB;
    c.maxDistance = maxDistance;
    c.shadowMaxDistance = shadowMaxDistance;
    c.mode = static_cast<uint32_t>(mode);
}

// GI debug view of a shadow view: Unity's output (ARGBHalf RenderTexture, the size of the shadow view's input) and
// environment (lat-long ARGBHalf, copied to D3D12 at every traced event), adopted at the view's next shadow event.
// nullptr releases them.
namespace
{
    void SetGIView(int slot, void* outputTexture, void* environmentTexture)
    {
    auto* output = static_cast<ID3D11Texture2D*>(outputTexture);
    auto* environment = static_cast<ID3D11Texture2D*>(environmentTexture);
    if (output) output->AddRef();
    if (environment) environment->AddRef();

    std::lock_guard<std::mutex> lock(g_viewMutex);
    GIViewRequest& request = g_giRequests[slot];
    if (request.output) request.output->Release();
    if (request.environment) request.environment->Release();
    request.output = output;
    request.environment = environment;
    request.pending = true;
    }

    void SetGIParams(int slot, int enabled, int mode, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance)
    {
        std::lock_guard<std::mutex> lock(g_viewMutex);
        GIViewRequest& request = g_giRequests[slot];
        request.enabled = enabled != 0;
        GIConstants& c = request.constants;
        c.sunColor[0] = sunR;
        c.sunColor[1] = sunG;
        c.sunColor[2] = sunB;
        c.maxDistance = maxDistance;
        c.shadowMaxDistance = shadowMaxDistance;
        c.mode = static_cast<uint32_t>(std::max(mode, 0));
    }
}

KSPRT_EXPORT void KSPRT_SetGIView(int view, void* outputTexture, void* environmentTexture)
{
    if (view < 0 || view >= MaxViews) return;
    SetGIView(GIViewSlot(view, false), outputTexture, environmentTexture);
}

// RT reflections of a shadow view, as its GI view: Unity's output (ARGBHalf, the input's size: rgb = the radiance
// averaged over the GGX lobe, w = 1, 0 on sky) and the environment the rays miss into
KSPRT_EXPORT void KSPRT_SetReflectionView(int view, void* outputTexture, void* environmentTexture)
{
    if (view < 0 || view >= MaxViews) return;
    SetGIView(GIViewSlot(view, true), outputTexture, environmentTexture);
}

// Per frame GI debug view parameters (main thread). enabled = 0 stops tracing it. sun: the sun light's color *
// intensity (the direction is the shadow view's).
KSPRT_EXPORT void KSPRT_SetGIParams(int view, int enabled, int mode, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance)
{
    if (view < 0 || view >= MaxViews) return;
    SetGIParams(GIViewSlot(view, false), enabled, mode, sunR, sunG, sunB, maxDistance, shadowMaxDistance);
}

// Per frame reflection parameters (main thread), as KSPRT_SetGIParams
KSPRT_EXPORT void KSPRT_SetReflectionParams(int view, int enabled, int mode, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance)
{
    if (view < 0 || view >= MaxViews) return;
    SetGIParams(GIViewSlot(view, true), enabled, mode, sunR, sunG, sunB, maxDistance, shadowMaxDistance);
}

// Glass mirror reflections of a shadow view (IndirectRays.hlsl, MIRROR): Unity's output (ARGBHalf: rgb = the mirrored
// radiance, w = 1 on glass, 0 elsewhere), the environment the rays miss into (the reflections' sharp one) and the glass
// G-buffer: positions (world, w = 1 on glass) and normals (facing the camera, w > 0 on glass), all the same size.
// Adopted at the view's next shadow event; nullptr releases them.
KSPRT_EXPORT void KSPRT_SetGlassView(int view, void* outputTexture, void* environmentTexture, void* positionsTexture, void* normalsTexture)
{
    if (view < 0 || view >= MaxViews) return;
    ID3D11Texture2D* textures[4] = { static_cast<ID3D11Texture2D*>(outputTexture), static_cast<ID3D11Texture2D*>(environmentTexture),
                                     static_cast<ID3D11Texture2D*>(positionsTexture), static_cast<ID3D11Texture2D*>(normalsTexture) };
    for (ID3D11Texture2D* texture : textures)
        if (texture) texture->AddRef();

    std::lock_guard<std::mutex> lock(g_viewMutex);
    GlassViewRequest& request = g_glassRequests[view];
    request.Release();
    request.output = textures[0];
    request.environment = textures[1];
    request.positions = textures[2];
    request.normals = textures[3];
    request.pending = true;
}

// The sun's shadows on the water of a glass view, traced in its water event (GlassWaterShadows): Unity's R8 mask (random
// write, the positions' size; 1 lit), nullptr releases it. Main thread, when it changes
KSPRT_EXPORT void KSPRT_SetWaterView(int view, void* maskTexture)
{
    if (view < 0 || view >= MaxViews) return;
    auto* texture = static_cast<ID3D11Texture2D*>(maskTexture);
    if (texture) texture->AddRef();
    std::lock_guard<std::mutex> lock(g_viewMutex);
    WaterViewRequest& request = g_waterRequests[view];
    if (request.mask) request.mask->Release();
    request.mask = texture;
    request.pending = true;
}

// Main thread, per frame: rays per pixel
KSPRT_EXPORT void KSPRT_SetWaterParams(int view, int samples)
{
    if (view < 0 || view >= MaxViews) return;
    std::lock_guard<std::mutex> lock(g_viewMutex);
    g_waterRequests[view].samples = static_cast<uint32_t>(std::clamp(samples, 1, 32));
}

// Per frame glass parameters (main thread), as KSPRT_SetGIParams (no debug modes)
KSPRT_EXPORT void KSPRT_SetGlassParams(int view, int enabled, float sunR, float sunG, float sunB, float maxDistance, float shadowMaxDistance)
{
    if (view < 0 || view >= MaxViews) return;
    std::lock_guard<std::mutex> lock(g_viewMutex);
    GlassViewRequest& request = g_glassRequests[view];
    request.enabled = enabled != 0;
    GIConstants& c = request.constants;
    c.sunColor[0] = sunR;
    c.sunColor[1] = sunG;
    c.sunColor[2] = sunB;
    c.maxDistance = maxDistance;
    c.shadowMaxDistance = shadowMaxDistance;
}

// Point and spot lights for the GI hits (main thread, when they change): count lights of 12 floats, world space:
// position, range, color * intensity (gamma space, as Unity's), cos of the spot's outer half angle (-2: point light, -3: directional),
// spot direction, 1 if it casts shadows (else lit through everything). At most 64.
KSPRT_EXPORT void KSPRT_SetGILights(const float* lights, int count)
{
    count = std::clamp(count, 0, static_cast<int>(MaxGILights));
    std::lock_guard<std::mutex> lock(g_giLightMutex);
    g_giLightData.assign(lights, lights + (lights ? count * GILightFloats : 0));
    g_giLightsChanged = true;
}

// GI denoiser (NRD ReLAX or ReBLUR, needs the denoiser guides): mode 0 off (raw rays), 1 ReLAX diffuse, 2 ReLAX diffuse
// SH (spherical gaussian, resolved per pixel: keeps the normal maps' detail), 3 ReBLUR diffuse, 4 ReBLUR diffuse SH. Its
// history length and pre-blur radius.
KSPRT_EXPORT void KSPRT_SetGIDenoiser(int mode, int maxAccumulatedFrames, float prepassBlurRadius)
{
    static const int modes[] = { 0, Denoiser::GIRelax, Denoiser::GIRelaxSh, Denoiser::GIReblur, Denoiser::GIReblurSh };
    std::lock_guard<std::mutex> lock(g_giDenoiserMutex);
    g_giDenoiser.mode = mode >= 0 && mode < 5 ? modes[mode] : 0;
    g_giDenoiser.maxAccumulatedFrameNum = static_cast<uint32_t>(std::clamp(maxAccumulatedFrames, 1, 255));
    g_giDenoiser.prepassBlurRadius = std::clamp(prepassBlurRadius, 0.0f, 100.0f);
}

// RT reflections' denoiser: mode 0 off (raw rays), 1 ReLAX specular, 2 ReLAX specular SH (spherical gaussian, resolved
// per pixel with NRD_SG_ResolveSpecular), 3 ReBLUR specular, 4 ReBLUR specular SH. Its history length and pre-blur radius.
KSPRT_EXPORT void KSPRT_SetReflectionDenoiser(int mode, int maxAccumulatedFrames, float prepassBlurRadius)
{
    static const int modes[] = { 0, Denoiser::GIRelaxSpecular, Denoiser::GIRelaxSpecularSh, Denoiser::GIReblurSpecular, Denoiser::GIReblurSpecularSh };
    std::lock_guard<std::mutex> lock(g_giDenoiserMutex);
    g_reflectionDenoiser.mode = mode >= 0 && mode < 5 ? modes[mode] : 0;
    g_reflectionDenoiser.maxAccumulatedFrameNum = static_cast<uint32_t>(std::clamp(maxAccumulatedFrames, 1, 255));
    g_reflectionDenoiser.prepassBlurRadius = std::clamp(prepassBlurRadius, 0.0f, 100.0f);
}

// ReLAX's antilag (history reset where the input jumps away from it) for the RTGI and the reflections: NRD recommends
// starting with it off and tuning it carefully. Off by default.
KSPRT_EXPORT void KSPRT_SetRelaxAntilag(int gi, int reflections)
{
    std::lock_guard<std::mutex> lock(g_giDenoiserMutex);
    g_giDenoiser.antilag = gi != 0;
    g_reflectionDenoiser.antilag = reflections != 0;
}

// NRD's validation overlay (a 4x4 grid of debug views: view depth, motion, normals, roughness, accumulated frames...)
// drawn over a GI output: 0 off, 1 the RTGI's ReLAX, 2 the reflections'. Shown by their debug views.
KSPRT_EXPORT void KSPRT_SetNrdValidation(int mode)
{
    g_nrdValidation.store(std::clamp(mode, 0, 2));
}

// RTGI and RT reflections resolutions: render pixels per traced pixel, per axis (1 full resolution, 2 a quarter of the
// rays, 4 a sixteenth)
KSPRT_EXPORT void KSPRT_SetGIScale(int gi, int reflections)
{
    g_giScale.store(std::clamp(gi, 1, MaxGIScale));
    g_reflectionScale.store(std::clamp(reflections, 1, MaxGIScale));
}

// The RTGI and reflections as two dispatches (trace, then shade the hits) or the single pass, to compare (on by default):
// bit 0 the RTGI, bit 1 the reflections
KSPRT_EXPORT void KSPRT_SetSplitIndirect(int mask)
{
    g_splitIndirect.store(static_cast<uint32_t>(mask) & 3u);
}

// A grey (gamma space, 0 to 1) added to what the RTGI's and reflections' misses bring back: the dark of space or a
// night isn't pitch black
KSPRT_EXPORT void KSPRT_SetMissAmbient(float ambient)
{
    g_missAmbient.store(std::clamp(ambient, 0.0f, 1.0f));
}

// How the reflections' denoised SH meets each pixel's lobe (GIResolve.hlsl): 0 NRD_SG_ResolveSpecular, the SG light
// against the GGX lobe warped as an SG (1) or as an anisotropic SG (2) (ResolveSpecularSG)
KSPRT_EXPORT void KSPRT_SetSpecularResolve(int mode, float strength)
{
    g_specularResolve.store(static_cast<uint32_t>(std::clamp(mode, 0, 2)));
    g_specularStrength.store(std::clamp(strength, 0.0f, 1.0f));
}

// Checkerboard rays, denoised only: half the pixels traced each frame, NRD reconstructs the others. Bit 0 the RTGI,
// bit 1 the reflections.
KSPRT_EXPORT void KSPRT_SetGICheckerboard(int mask)
{
    g_giCheckerboard.store(static_cast<uint32_t>(mask) & 3u);
}

// Screen space trace before the ray tracing (the split trace pass) of the RTGI (kind 0) or the reflections (1): on, its
// samples, its reach in meters, the hits' thickness (fraction of the depth), the hits' emission from a short ray
KSPRT_EXPORT void KSPRT_SetScreenTrace(int kind, int enabled, int steps, float maxDistance, float thickness, int emission)
{
    std::lock_guard<std::mutex> lock(g_screenTraceMutex);
    ScreenTraceSettings& screenTrace = g_screenTrace[std::clamp(kind, 0, 1)];
    screenTrace.enabled = enabled != 0;
    screenTrace.steps = static_cast<uint32_t>(std::clamp(steps, 1, 128));
    screenTrace.maxDistance = std::max(maxDistance, 0.1f);
    screenTrace.thickness = std::max(thickness, 0.0f);
    screenTrace.emission = emission != 0;
}

// The G-buffer's albedo (GBuffer0) and specular (GBuffer1) copies of a shadow view (ARGB32, its input's size), null:
// none (the screen trace is off for the view)
KSPRT_EXPORT void KSPRT_SetScreenMaterial(int view, void* albedoTexture, void* specularTexture)
{
    if (view < 0 || view >= MaxViews) return;
    auto* albedo = static_cast<ID3D11Texture2D*>(albedoTexture);
    auto* specular = static_cast<ID3D11Texture2D*>(specularTexture);
    if (albedo) albedo->AddRef();
    if (specular) specular->AddRef();

    std::lock_guard<std::mutex> lock(g_viewMutex);
    ScreenMaterialRequest& request = g_screenMaterialRequests[view];
    if (request.albedo) request.albedo->Release();
    if (request.specular) request.specular->Release();
    request.albedo = albedo;
    request.specular = specular;
    request.pending = true;
}

// Specular highlights (sun and lights) at the GI rays' hits, on by default
KSPRT_EXPORT void KSPRT_SetGISpecular(int enabled)
{
    g_giSpecular.store(enabled != 0);
}

// EON diffuse at the GI's, reflections' and glass mirrors' hits (Lights.hlsli EonDiffuse), else Lambert; on by default
KSPRT_EXPORT void KSPRT_SetEonDiffuse(int enabled)
{
    g_eonDiffuse.store(enabled != 0);
}

// Registers a mesh (main thread): Unity's vertex buffer holding the positions (Mesh.GetNativeVertexBufferPtr of the
// position stream) and index buffer, with the layout. positionFormat: 0 = float3, 1 = half4. submeshes: index start,
// index count, base vertex per submesh. Read back and built into a BLAS on the render thread over the next frames.
// Ids are never reused.
KSPRT_EXPORT void KSPRT_RegisterMesh(int id, void* vertexBuffer, void* indexBuffer, int vertexCount, int stride, int positionOffset,
                                     int positionFormat, int index32, int submeshCount, const int* submeshes,
                                     int vertexData, void* const* attributeBuffers, const int* attributeLayouts, const float* bounds)
{
    if (!vertexBuffer || !indexBuffer || submeshCount <= 0 || !submeshes) return;

    MeshRequest request;
    request.id = id;
    request.vertexBuffer = static_cast<ID3D11Buffer*>(vertexBuffer); // ComPtr assignment: AddRef
    request.indexBuffer = static_cast<ID3D11Buffer*>(indexBuffer);
    request.vertexCount = vertexCount;
    request.stride = stride;
    request.positionOffset = positionOffset;
    request.positionFormat = positionFormat;
    request.index32 = index32 != 0;
    request.submeshes.assign(submeshes, submeshes + submeshCount * 3);
    if (bounds && IsSane(bounds, 6, 1e7f))
    {
        request.hasBounds = true;
        memcpy(request.bounds, bounds, sizeof(request.bounds));
    }

    // Vertex data (alpha testing, RTGI): per attribute (UV0, normal, color, UV1) its stream's buffer, and its stride,
    // offset and format (AttributeFormat) in attributeLayouts, 3 ints each. Each is optional (null buffer or format 0).
    request.vertexData = vertexData != 0;
    if (request.vertexData && attributeBuffers && attributeLayouts)
    {
        for (int a = 0; a < AttributeCount; a++)
        {
            const int* layout = attributeLayouts + a * 3;
            if (!attributeBuffers[a] || layout[2] <= FormatNone || layout[2] > FormatUNorm8) continue;
            MeshRequest::Attribute& attribute = request.attributes[a];
            attribute.buffer = static_cast<ID3D11Buffer*>(attributeBuffers[a]); // AddRef
            attribute.stride = layout[0];
            attribute.offset = layout[1];
            attribute.format = layout[2];
        }
    }

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_meshRequests.push_back(std::move(request));
}

// Registers a skinned mesh (main thread): bind pose positions (float3 per vertex), 4 bone indices and weights per
// vertex, and its triangle indices (all submeshes back to back, base vertex applied), with the index count of each
// submesh (one BLAS geometry each, null: one for all). Vertex data, each null when the mesh has none: normals (float3),
// UV0 and UV1 (float2), colors (float4) per vertex. Copied.
KSPRT_EXPORT void KSPRT_RegisterSkinnedMesh(int id, const float* positions, const int* boneIndices, const float* boneWeights, int vertexCount,
                                            const int* indices, int indexCount, const int* submeshIndexCounts, int submeshCount,
                                            const float* normals, const float* uv0, const float* uv1, const float* colors)
{
    if (!positions || !boneIndices || !boneWeights || !indices || vertexCount <= 0 || indexCount < 3) return;

    if (!IsSane(positions, static_cast<size_t>(vertexCount) * 3, 1e7f) || !IsSane(boneWeights, static_cast<size_t>(vertexCount) * 4, 1e3f))
    {
        Log("scene: skinned mesh " + std::to_string(id) + " has non-finite or huge positions or weights, not used");
        return;
    }

    SkinnedMeshData data;
    data.id = id;
    data.vertexCount = static_cast<uint32_t>(vertexCount);
    data.positions.assign(positions, positions + vertexCount * 3);
    data.boneIndices.assign(boneIndices, boneIndices + vertexCount * 4);
    data.boneWeights.assign(boneWeights, boneWeights + vertexCount * 4);

    // Whole triangles with valid indices only: the BLAS build reads vertices at these indices. Per submesh: its range
    // of the valid ones (empty submeshes left out, the others keep their submesh index for the material set)
    int64_t submeshTotal = 0;
    for (int s = 0; submeshIndexCounts && s < submeshCount; s++)
        submeshTotal += std::max(submeshIndexCounts[s], 0);
    const bool bySubmesh = submeshIndexCounts && submeshCount > 0 && submeshTotal == indexCount;

    data.indices.reserve(static_cast<size_t>(indexCount / 3) * 3);
    int start = 0;
    for (int s = 0; s < (bySubmesh ? submeshCount : 1); s++)
    {
        const int count = bySubmesh ? std::max(submeshIndexCounts[s], 0) : indexCount;
        const uint32_t rangeStart = static_cast<uint32_t>(data.indices.size());
        for (int t = 0; t < count / 3; t++)
        {
            const int* triangle = indices + start + t * 3;
            if (triangle[0] < 0 || triangle[1] < 0 || triangle[2] < 0 || triangle[0] >= vertexCount || triangle[1] >= vertexCount || triangle[2] >= vertexCount)
                continue;
            data.indices.insert(data.indices.end(), { static_cast<uint32_t>(triangle[0]), static_cast<uint32_t>(triangle[1]), static_cast<uint32_t>(triangle[2]) });
        }
        const uint32_t rangeCount = static_cast<uint32_t>(data.indices.size()) - rangeStart;
        if (rangeCount > 0)
            data.ranges.push_back({ rangeStart, rangeCount, 0, static_cast<uint32_t>(s) });
        start += count;
    }
    if (data.indices.empty()) return;

    // Vertex data (non-finite values become 0, as ExtractAttribute's)
    const size_t n = static_cast<size_t>(vertexCount);
    auto finite = [](float v) { return std::isfinite(v) ? v : 0.0f; };
    if (normals)
    {
        data.normals.resize(n * 3);
        for (size_t i = 0; i < n * 3; i++) data.normals[i] = finite(normals[i]);
    }
    for (int channel = 0; channel < 2; channel++)
    {
        const float* uv = channel == 0 ? uv0 : uv1;
        if (!uv) continue;
        std::vector<uint32_t>& out = channel == 0 ? data.uvs : data.uvs1;
        out.resize(n);
        for (size_t i = 0; i < n; i++)
            out[i] = FloatToHalf(finite(uv[i * 2])) | (static_cast<uint32_t>(FloatToHalf(finite(uv[i * 2 + 1]))) << 16);
    }
    if (colors)
    {
        data.colors.resize(n);
        for (size_t i = 0; i < n; i++)
            data.colors[i] = EncodeRgb565(colors[i * 4], colors[i * 4 + 1], colors[i * 4 + 2]);
    }

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_skinnedMeshRequests.push_back(std::move(data));
}

// A skinned renderer (main thread): its own posed copy of a skinned mesh, used by instances with this id once it has
// a pose. Released with KSPRT_ReleaseMesh.
KSPRT_EXPORT void KSPRT_CreateSkinnedInstance(int id, int meshId, int boneCount)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_skinnedInstanceRequests.push_back({ id, meshId, boneCount });
}

// Current bone matrices of a skinned instance (main thread, every frame): boneCount 3x4 row major matrices, bind pose
// to the renderer's space without scale
KSPRT_EXPORT void KSPRT_SetSkinnedPose(int id, const float* matrices, int boneCount)
{
    if (!matrices || boneCount <= 0) return;

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_poses[id].assign(matrices, matrices + boneCount * 12);
}

// Camera position (world, main thread, every frame): ground clutter instances are culled around it
KSPRT_EXPORT void KSPRT_SetCameraPosition(float x, float y, float z)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_cameraPosition[0] = x;
    g_cameraPosition[1] = y;
    g_cameraPosition[2] = z;
}

// Ground clutter instances farther from the camera than this are left out (meters)
KSPRT_EXPORT void KSPRT_SetClutterDistance(float distance)
{
    g_clutterDistance.store(distance);
}

// Ground clutter instances in the TLAS at most
KSPRT_EXPORT void KSPRT_SetClutterLimit(int count)
{
    g_clutterLimit.store(count);
}

// Parallax scatter instances smaller than this (mesh diameter times instance scale, meters) are left out
KSPRT_EXPORT void KSPRT_SetScatterMinSize(float size)
{
    g_scatterMinSize.store(size);
}

// A Parallax scatter group (main thread): its per quad ComputeBuffer of PositionData (GetNativeBufferPtr), instance
// count and stride, the mesh and material set its instances use, the quad's scale, and either the planet normal in the
// quad's rotated space or Parallax's source mesh buffers (vertices, triangles) for scatters aligned to the terrain. Read
// back once.
// Released with KSPRT_ReleaseMesh. Instances with this id as mesh id place the group with the quad's transform.
KSPRT_EXPORT void KSPRT_RegisterScatterGroup(int id, void* buffer, int count, int stride, int meshId, int materialSet, float scale,
                                             float normalX, float normalY, float normalZ, void* vertexBuffer, int vertexCount,
                                             void* indexBuffer, int indexCount, float cullDistance, const float* worldRotation)
{
    if (!buffer || count <= 0 || stride <= 0) return;

    ScatterGroupRequest request;
    request.id = id;
    request.buffer = static_cast<ID3D11Buffer*>(buffer);
    request.count = count;
    request.stride = stride;
    request.meshId = meshId;
    request.materialSet = materialSet;
    request.scale = scale;
    request.normal[0] = normalX;
    request.normal[1] = normalY;
    request.normal[2] = normalZ;
    request.cullDistance = cullDistance > 0.0f ? cullDistance : 0.0f;
    if (worldRotation)
    {
        request.worldAligned = true;
        std::memcpy(request.quadRotation, worldRotation, sizeof(request.quadRotation));
    }
    if (vertexBuffer && vertexCount > 0 && indexBuffer && indexCount >= 3)
    {
        // Parallax's source mesh (float3 vertices, int indices), read back with the instances
        request.vertexBuffer = static_cast<ID3D11Buffer*>(vertexBuffer);
        request.indexBuffer = static_cast<ID3D11Buffer*>(indexBuffer);
        request.vertexCount = vertexCount;
        request.indexCount = indexCount;
    }

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_scatterRequests.push_back(std::move(request));
}

// A texture used by alpha cut materials (main thread): Unity's ID3D11Texture2D, read back once (a reduced mip) into the
// alpha texture table. Released with KSPRT_ReleaseMesh.
KSPRT_EXPORT void KSPRT_RegisterTexture(int id, void* texture)
{
    if (!texture) return;

    TextureRequest request = { id, static_cast<ID3D11Texture2D*>(texture) };
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_textureRequests.push_back(std::move(request));
}

// The materials of a renderer, one entry per submesh (textureId < 0 for opaque ones), used by instances with this
// material set. Released with KSPRT_ReleaseMesh.
KSPRT_EXPORT void KSPRT_RegisterMaterialSet(int id, const MaterialEntry* entries, int count)
{
    if (!entries || count <= 0) return;

    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_materialSetRequests.emplace_back(id, std::vector<MaterialEntry>(entries, entries + count));
}

// A mesh registered again (replacement) to replace another (replaced): instances of the replacement use the replaced
// mesh until the replacement's BLAS is built, then the replaced one is released (don't release it yourself)
KSPRT_EXPORT void KSPRT_ReplaceMesh(int replacement, int replaced)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_meshFallbackRequests.emplace_back(replacement, replaced);
}

// Releases a mesh, skinned mesh or instance, texture or material set
KSPRT_EXPORT void KSPRT_ReleaseMesh(int id)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_meshReleases.push_back(id);
}

// Replaces the instance list (main thread, once per frame), used by the next TLAS build
KSPRT_EXPORT void KSPRT_SetInstances(const InstanceData* instances, int count)
{
    std::lock_guard<std::mutex> lock(g_sceneMutex);
    g_instances.assign(instances, instances + (count > 0 && instances ? count : 0));
    g_instancesGeneration++;
    g_instanceHistory.emplace_back(g_instancesGeneration, g_instances);
    while (g_instanceHistory.size() > InstanceHistory) g_instanceHistory.pop_front();
}

// Enables the D3D12 debug layer for the next KSPRT_Initialize (slow, development only)
KSPRT_EXPORT void KSPRT_SetDebugLayer(bool enabled)
{
    KSPD3D12_SetDebugLayer(enabled);
}

// Skinned BLASes refit every frame (true) or fully rebuilt every frame (false, slower, for diagnostics)
KSPRT_EXPORT void KSPRT_SetSkinnedRefit(bool enabled)
{
    g_skinnedRefit.store(enabled);
}

KSPRT_EXPORT void KSPRT_SetTime(float time)
{
    g_time.store(time);
    g_frameCount.fetch_add(1); // once per frame (KSPRaytracing.Update)
}

// For CommandBuffer.IssuePluginEvent: runs on Unity's render thread
KSPRT_EXPORT void* KSPRT_GetRenderEventFunc()
{
    return reinterpret_cast<void*>(&OnRenderEvent);
}

// Stats of the last complete frame (GPU times a few frames late). size: sizeof the caller's struct, for safety.
KSPRT_EXPORT bool KSPRT_GetStats(NativeStats* stats, int size)
{
    if (!stats || size != static_cast<int>(sizeof(NativeStats))) return false;

    std::lock_guard<std::mutex> lock(g_statsMutex);
    *stats = g_stats;
    return true;
}

// Pick tool: the index in C#'s instance list (KSPRT_SetInstances call number *generation) of a TLAS instance of the
// last TLAS build, -1 if unknown
KSPRT_EXPORT int KSPRT_GetTlasInput(int tlasIndex, int64_t* generation)
{
    std::lock_guard<std::mutex> lock(g_tlasInputsMutex);
    if (generation) *generation = static_cast<int64_t>(g_tlasInputsGeneration);
    if (tlasIndex < 0 || tlasIndex >= static_cast<int>(g_tlasInputs.size())) return -1;
    return g_tlasInputs[tlasIndex];
}

// The ocean surface of a Scatterer that doesn't give its own (OceanSurface.h): the data of its RenderEvent_OceanSurface,
// null when refused. Main thread. size: sizeof the caller's struct, for safety
KSPRT_EXPORT void* KSPRT_CommitOceanSurface(const OceanSurface::Frame* frame, int size)
{
    return OceanSurface::Commit(frame, size);
}

// For CommandBuffer.IssuePluginEventAndData: runs on Unity's render thread
KSPRT_EXPORT void* KSPRT_GetRenderEventAndDataFunc()
{
    return reinterpret_cast<void*>(&OnRenderEventAndData);
}

KSPRT_EXPORT void KSPRT_Shutdown()
{
    ReleaseAll();
    g_status = "shut down";
}
