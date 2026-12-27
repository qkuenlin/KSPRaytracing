// NVIDIA DLSS Super Resolution and Ray Reconstruction through Streamline (sl.interposer.dll, sl.common.dll, sl.dlss.dll and
// nvngx_dlss.dll in PluginData, for Ray Reconstruction sl.dlss_d.dll and nvngx_dlssd.dll too, loaded on first use). Windows
// SDK D3D12 headers here, never mixed with DirectX-Headers' in the same translation unit.
//
// Ray Reconstruction (Resources::guides given) replaces Super Resolution: it denoises and upscales in one, at the same
// scaling modes. Each is an instance of its own (a viewport, Streamline's word), made when first used: a frame without
// guides (the map view) is upscaled by Super Resolution without a hitch, Ray Reconstruction's kept meanwhile, until it's
// turned off.
//
// Streamline in its manual hooking mode, on the plugin's own D3D12 device: nothing of KSP's or Unity's is hooked, and no
// swap chain is Streamline's (KSP presents with D3D11). But it frees what it queued for destruction
// (slFreeResources' too, about 45 MB a time at 720p) on presents, and its guide asks for one a frame: a tiny off-screen
// swap chain on the D3D12 device, given to slUpgradeInterface as the guide says, is presented once an upscale, and a few
// times right after a DLSS instance is freed. The textures are given with the evaluation itself, without copies.

#include "Upscaler.h"

#include <windows.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>

#include "../../external/Streamline/include/sl.h"
#include "../../external/Streamline/include/sl_dlss.h"
#include "../../external/Streamline/include/sl_dlss_d.h"
#include "../../external/Streamline/include/sl_security.h"

#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "wintrust.lib")
#pragma comment(lib, "crypt32.lib")

namespace
{
    using namespace Upscaling;

    // KSPRaytracing's own id for NGX (any GUID, kept the same)
    const char* const ProjectId = "1b60ba83-c24b-413b-87d3-c87ff14f85ba";
    const char* const EngineVersion = "2019.4.18f1"; // KSP 1.12's Unity

    std::string ResultText(sl::Result result)
    {
        switch (result)
        {
        case sl::Result::eErrorDriverOutOfDate: return "the NVIDIA driver is too old for DLSS";
        case sl::Result::eErrorOSOutOfDate: return "Windows is too old for DLSS";
        case sl::Result::eErrorNoSupportedAdapterFound:
        case sl::Result::eErrorAdapterNotSupported: return "needs an NVIDIA RTX GPU";
        case sl::Result::eErrorNoPlugins:
        case sl::Result::eErrorFeatureMissing:
        case sl::Result::eErrorFeatureFailedToLoad: return "sl.common.dll, sl.dlss.dll or nvngx_dlss.dll missing or not loading";
        default: return "Streamline error " + std::to_string(static_cast<int>(result));
        }
    }

    class DlssUpscaler final : public Upscaler
    {
    public:
        const char* Name() const override { return "DLSS"; }
        std::string Version() const override { return m_version; }
        bool WantsUncoveredMotion() const override { return true; }
        std::string RayReconstructionError() const override { return m_rayReconstructionError; }

        bool Load(ID3D12Device* device) override
        {
            if (m_started) return true;
            if (m_loadFailed) return false;
            m_loadFailed = !Start(device);
            return !m_loadFailed;
        }

        void Unload() override
        {
            if (m_initialized)
            {
                WaitIdle();
                Shutdown();
            }
            m_started = m_loadFailed = false;
        }

        int Dispatch(ID3D12GraphicsCommandList* list, const Resources& resources, const Frame& frame) override
        {
            Present();
            const Guides* guides = resources.guides;
            if (guides && !m_rayReconstructionError.empty()) return static_cast<int>(sl::Result::eErrorFeatureNotSupported);
            if (!frame.rayReconstruction) FreeRayReconstruction(); // turned off

            const Size& size = ContextSize();
            const sl::ViewportHandle& viewport = guides ? m_rayReconstructionViewport : m_viewport;
            sl::FrameToken* token = nullptr;
            sl::Result result = m_getNewFrameToken(token, nullptr);
            if (result != sl::Result::eOk) return static_cast<int>(result);

            sl::Constants constants = MakeConstants(frame, size);
            // The other one ran since: its history is of another image
            if (m_rayReconstructed != (guides != nullptr)) constants.reset = sl::Boolean::eTrue;
            m_rayReconstructed = guides != nullptr;
            if (guides) constants.cameraViewToClip = Matrix(guides->viewToClip);
            result = m_setConstants(constants, *token, viewport);
            if (result != sl::Result::eOk) return static_cast<int>(result);

            sl::Resource color(sl::ResourceType::eTex2d, resources[Slot::Color], D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            sl::Resource depth(sl::ResourceType::eTex2d, resources[Slot::Depth], D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            sl::Resource motion(sl::ResourceType::eTex2d, resources[Slot::Motion], D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            sl::Resource output(sl::ResourceType::eTex2d, resources[Slot::Output], D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            const sl::Extent render = { 0, 0, size.renderW, size.renderH };
            const sl::Extent display = { 0, 0, size.displayW, size.displayH };
            const sl::ResourceLifecycle lifecycle = sl::ResourceLifecycle::eValidUntilEvaluate;
            sl::ResourceTag colorTag(&color, sl::kBufferTypeScalingInputColor, lifecycle, &render);
            sl::ResourceTag depthTag(&depth, sl::kBufferTypeDepth, lifecycle, &render);
            sl::ResourceTag motionTag(&motion, sl::kBufferTypeMotionVectors, lifecycle, &render);
            sl::ResourceTag outputTag(&output, sl::kBufferTypeScalingOutputColor, lifecycle, &display);

            if (guides)
            {
                // Another model: another instance, the previous one's memory given back first
                const sl::DLSSDPreset model = RayReconstructionModel(frame.rayReconstructionModel);
                if (model != m_rayReconstructionModel) FreeRayReconstruction();
                m_rayReconstructionModel = model;
                result = m_setRayReconstructionOptions(viewport, MakeRayReconstructionOptions(frame, size, *guides));
                if (result != sl::Result::eOk) return static_cast<int>(result);
                m_hasRayReconstruction = true;

                auto input = [](ID3D12Resource* resource) { return sl::Resource(sl::ResourceType::eTex2d, resource, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE); };
                sl::Resource linearDepth = input(guides->linearDepth), diffuseAlbedo = input(guides->diffuseAlbedo),
                             specularAlbedo = input(guides->specularAlbedo), normalRoughness = input(guides->normalRoughness),
                             hitDistance = input(guides->specularHitDistance);
                sl::ResourceTag linearDepthTag(&linearDepth, sl::kBufferTypeLinearDepth, lifecycle, &render);
                sl::ResourceTag diffuseAlbedoTag(&diffuseAlbedo, sl::kBufferTypeAlbedo, lifecycle, &render);
                sl::ResourceTag specularAlbedoTag(&specularAlbedo, sl::kBufferTypeSpecularAlbedo, lifecycle, &render);
                sl::ResourceTag normalRoughnessTag(&normalRoughness, sl::kBufferTypeNormalRoughness, lifecycle, &render);
                sl::ResourceTag hitDistanceTag(&hitDistance, sl::kBufferTypeSpecularHitDistance, lifecycle, &render);
                // NVIDIA's guide, 3.4.11: transparent objects have none of the guides, this tells them from the surface's noise
                sl::Resource beforeLayers = input(guides->beforeLayers);
                sl::ResourceTag beforeLayersTag(&beforeLayers, sl::kBufferTypeColorBeforeTransparency, lifecycle, &render);
                const sl::BaseStructure* inputs[] = { &viewport, &colorTag, &linearDepthTag, &motionTag, &outputTag, &diffuseAlbedoTag,
                                                      &specularAlbedoTag, &normalRoughnessTag, &hitDistanceTag, &beforeLayersTag };
                const uint32_t count = static_cast<uint32_t>(std::size(inputs)) - (guides->beforeLayers ? 0 : 1);
                result = m_evaluateFeature(sl::kFeatureDLSS_RR, *token, inputs, count, list);
            }
            else
            {
                const sl::BaseStructure* inputs[] = { &viewport, &colorTag, &depthTag, &motionTag, &outputTag };
                result = m_evaluateFeature(sl::kFeatureDLSS, *token, inputs, static_cast<uint32_t>(std::size(inputs)), list);
                m_hasSuperResolution = true;
            }
            // Upscaled, with the video memory over its budget
            return result == sl::Result::eWarnOutOfVRAM ? 0 : static_cast<int>(result);
        }

    protected:
        uint32_t ContextVariant(const Frame& frame) const override { return static_cast<uint32_t>(frame.scaling) | static_cast<uint32_t>(Model(frame.model)) << 8; }

        // The instance itself is made by the first evaluation, with these options
        bool CreateContext(ID3D12Device*, const Size& size, const Frame& frame) override
        {
            sl::DLSSOptions options;
            options.mode = Mode(frame.scaling);
            options.outputWidth = size.displayW;
            options.outputHeight = size.displayH;
            options.colorBuffersHDR = sl::Boolean::eFalse; // display referred, gamma space, 0..1
            options.dlaaPreset = options.qualityPreset = options.balancedPreset = options.performancePreset =
                options.ultraPerformancePreset = Model(frame.model); // one for all: only the current mode's is used
            const sl::Result result = m_setOptions(m_viewport, options);
            if (result != sl::Result::eOk) return Fail("slDLSSSetOptions: " + ResultText(result));
            return true;
        }

        void DestroyContext() override
        {
            // The GPU is done with it (Release waited): freed now, not in the next frames. The queue holds things for a few
            // presents, and what they free may queue more
            if (m_hasSuperResolution) m_freeResources(sl::kFeatureDLSS, m_viewport);
            if (m_hasRayReconstruction) m_freeResources(sl::kFeatureDLSS_RR, m_rayReconstructionViewport);
            m_hasSuperResolution = m_hasRayReconstruction = false;
            for (int i = 0; i < 12; i++) Present();
        }

        // The device lost with Streamline still on it: started again on the next one
        void ForgetContext() override
        {
            if (m_initialized) Shutdown();
            m_started = m_loadFailed = false;
        }

    private:
        void FreeRayReconstruction()
        {
            if (!m_hasRayReconstruction) return;
            WaitIdle();
            m_freeResources(sl::kFeatureDLSS_RR, m_rayReconstructionViewport);
            m_hasRayReconstruction = false;
            for (int i = 0; i < 12; i++) Present();
        }

        static sl::float4x4 Matrix(const float (&m)[16])
        {
            sl::float4x4 result;
            for (uint32_t row = 0; row < 4; row++)
                result.setRow(row, sl::float4(m[row * 4], m[row * 4 + 1], m[row * 4 + 2], m[row * 4 + 3]));
            return result;
        }

        // The C# side's DlssRayReconstructionModel, the same values as Streamline's; the others are gone
        static sl::DLSSDPreset RayReconstructionModel(int model)
        {
            const auto preset = static_cast<sl::DLSSDPreset>(model);
            return preset >= sl::DLSSDPreset::ePresetD && preset <= sl::DLSSDPreset::ePresetF ? preset : sl::DLSSDPreset::eDefault;
        }

        // Set every frame: the camera is in them
        static sl::DLSSDOptions MakeRayReconstructionOptions(const Frame& frame, const Size& size, const Guides& guides)
        {
            sl::DLSSDOptions options;
            options.mode = Mode(frame.scaling);
            options.outputWidth = size.displayW;
            options.outputHeight = size.displayH;
            options.colorBuffersHDR = sl::Boolean::eTrue; // linear, the only input it takes
            options.normalRoughnessMode = sl::DLSSDNormalRoughnessMode::ePacked;
            options.dlaaPreset = options.qualityPreset = options.balancedPreset = options.performancePreset =
                options.ultraPerformancePreset = RayReconstructionModel(frame.rayReconstructionModel); // only the current mode's is used
            options.worldToCameraView = Matrix(guides.worldToView);
            // Its inverse: a rotation R and a translation t (row vectors) give R^T and -t R^T
            const float (&m)[16] = guides.worldToView;
            float inverse[16] = {};
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 3; column++)
                {
                    inverse[row * 4 + column] = m[column * 4 + row];
                    inverse[12 + column] -= m[12 + row] * m[column * 4 + row];
                }
            inverse[15] = 1.0f;
            options.cameraViewToWorld = Matrix(inverse);
            return options;
        }

        static sl::DLSSMode Mode(Scaling scaling)
        {
            switch (scaling)
            {
            case Scaling::NativeAA: return sl::DLSSMode::eDLAA;
            case Scaling::Balanced: return sl::DLSSMode::eBalanced;
            case Scaling::Performance: return sl::DLSSMode::eMaxPerformance;
            case Scaling::UltraPerformance: return sl::DLSSMode::eUltraPerformance;
            default: return sl::DLSSMode::eMaxQuality;
            }
        }

        // The C# side's DlssModel, the same values as Streamline's; the others are deprecated or gone
        static sl::DLSSPreset Model(int model)
        {
            const auto preset = static_cast<sl::DLSSPreset>(model);
            return preset >= sl::DLSSPreset::ePresetJ && preset <= sl::DLSSPreset::ePresetM ? preset : sl::DLSSPreset::eDefault;
        }

        // DLSS itself reads the jitter, the motion vectors' scale and the flags (Ray Reconstruction the camera to clip matrix
        // too, given there); the matrices are for Streamline's other features, but must be given
        static sl::Constants MakeConstants(const Frame& frame, const Size& size)
        {
            sl::float4x4 identity;
            identity.setRow(0, sl::float4(1.0f, 0.0f, 0.0f, 0.0f));
            identity.setRow(1, sl::float4(0.0f, 1.0f, 0.0f, 0.0f));
            identity.setRow(2, sl::float4(0.0f, 0.0f, 1.0f, 0.0f));
            identity.setRow(3, sl::float4(0.0f, 0.0f, 0.0f, 1.0f));

            sl::Constants constants;
            constants.cameraViewToClip = constants.clipToCameraView = constants.clipToLensClip = identity;
            constants.clipToPrevClip = constants.prevClipToClip = identity;
            constants.jitterOffset = sl::float2(frame.jitterX, frame.jitterY);
            // To -1..1 of the image (Streamline scales by the render size itself)
            constants.mvecScale = sl::float2(frame.motionScaleX / size.renderW, frame.motionScaleY / size.renderH);
            constants.cameraPinholeOffset = sl::float2(0.0f, 0.0f);
            constants.cameraPos = sl::float3(0.0f, 0.0f, 0.0f);
            constants.cameraUp = sl::float3(0.0f, 1.0f, 0.0f);
            constants.cameraRight = sl::float3(1.0f, 0.0f, 0.0f);
            constants.cameraFwd = sl::float3(0.0f, 0.0f, 1.0f);
            constants.cameraNear = frame.cameraNear;
            constants.cameraFar = frame.cameraFar;
            constants.cameraFOV = frame.fovY;
            constants.cameraAspectRatio = static_cast<float>(size.displayW) / size.displayH;
            constants.motionVectorsInvalidValue = 0.0f;
            constants.depthInverted = sl::Boolean::eTrue;
            constants.cameraMotionIncluded = sl::Boolean::eTrue;
            constants.motionVectors3D = sl::Boolean::eFalse;
            constants.reset = frame.reset ? sl::Boolean::eTrue : sl::Boolean::eFalse;
            return constants;
        }

        // A present Streamline sees; never shown, never waited for
        void Present()
        {
            m_swapChain->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
        }

        // The swap chain of these presents, of a queue of its own: no window, the smallest size
        bool CreateSwapChain(ID3D12Device* device)
        {
            using Microsoft::WRL::ComPtr;
            const D3D12_COMMAND_QUEUE_DESC queueDesc = {};
            ComPtr<IDXGIFactory2> factory;
            ComPtr<IDXGISwapChain1> swapChain;
            DXGI_SWAP_CHAIN_DESC1 desc = {};
            desc.Width = desc.Height = 8;
            desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            desc.BufferCount = 2;
            desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            if (FAILED(device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&m_queue))) ||
                FAILED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory))) ||
                FAILED(factory->CreateSwapChainForComposition(m_queue.Get(), &desc, nullptr, &swapChain)))
                return false;
            void* upgraded = static_cast<IDXGISwapChain*>(swapChain.Get());
            if (m_upgradeInterface(&upgraded) != sl::Result::eOk) return false;
            m_swapChain.Attach(static_cast<IDXGISwapChain*>(upgraded)); // Streamline's, with its own reference to ours
            return true;
        }

        // Before the device goes
        void Shutdown()
        {
            m_swapChain.Reset();
            m_queue.Reset();
            m_shutdown();
            m_initialized = false;
        }

        template <typename T>
        bool Import(T*& function, const char* name)
        {
            function = reinterpret_cast<T*>(GetProcAddress(m_interposer, name));
            return function != nullptr;
        }

        bool LoadInterposer(const std::wstring& directory)
        {
            if (m_interposer) return true;
            const std::wstring path = directory + L"sl.interposer.dll";
            if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES)
                return Fail("sl.interposer.dll not found in " + Narrow(directory));
            // NVIDIA's signature, as Streamline asks of its hosts (it checks its own plugins')
            if (!sl::security::verifyEmbeddedSignature(path.c_str()))
                return Fail("sl.interposer.dll isn't signed by NVIDIA, not loaded");
            m_interposer = LoadLibraryW(path.c_str());
            if (!m_interposer) return Fail("sl.interposer.dll not loading (error " + std::to_string(GetLastError()) + ")");
            if (!Import(m_init, "slInit") || !Import(m_shutdown, "slShutdown") || !Import(m_setD3DDevice, "slSetD3DDevice") ||
                !Import(m_isFeatureSupported, "slIsFeatureSupported") || !Import(m_getFeatureFunction, "slGetFeatureFunction") ||
                !Import(m_getFeatureVersion, "slGetFeatureVersion") || !Import(m_getNewFrameToken, "slGetNewFrameToken") ||
                !Import(m_setConstants, "slSetConstants") || !Import(m_evaluateFeature, "slEvaluateFeature") ||
                !Import(m_freeResources, "slFreeResources") || !Import(m_upgradeInterface, "slUpgradeInterface"))
            {
                FreeLibrary(m_interposer);
                m_interposer = nullptr;
                return Fail("sl.interposer.dll lacks a function, another version of Streamline?");
            }
            return true;
        }

        bool Start(ID3D12Device* device)
        {
            const std::wstring directory = PluginDirectory();
            if (!LoadInterposer(directory)) return false;

            const wchar_t* paths[] = { directory.c_str() };
            // Ray Reconstruction only with its DLLs, DLSS runs without them
            const bool rayReconstruction = GetFileAttributesW((directory + L"sl.dlss_d.dll").c_str()) != INVALID_FILE_ATTRIBUTES &&
                                           GetFileAttributesW((directory + L"nvngx_dlssd.dll").c_str()) != INVALID_FILE_ATTRIBUTES;
            const sl::Feature features[] = { sl::kFeatureDLSS, sl::kFeatureDLSS_RR };
            sl::Preferences preferences;
            preferences.pathsToPlugins = paths;
            preferences.numPathsToPlugins = 1;
            preferences.logMessageCallback = &Message;
            // Not eAllowOTA (the default): no downloads of newer versions behind the player's back
            preferences.flags = sl::PreferenceFlags::eDisableCLStateTracking | sl::PreferenceFlags::eUseManualHooking |
                                sl::PreferenceFlags::eUseFrameBasedResourceTagging;
            preferences.featuresToLoad = features;
            preferences.numFeaturesToLoad = rayReconstruction ? 2 : 1;
            preferences.engine = sl::EngineType::eUnity;
            preferences.engineVersion = EngineVersion;
            preferences.projectId = ProjectId;
            preferences.renderAPI = sl::RenderAPI::eD3D12;
            sl::Result result = m_init(preferences, sl::kSDKVersion);
            if (result != sl::Result::eOk) return Fail("slInit: " + ResultText(result));
            m_initialized = true;

            LUID luid = device->GetAdapterLuid();
            sl::AdapterInfo adapter;
            adapter.deviceLUID = reinterpret_cast<uint8_t*>(&luid);
            adapter.deviceLUIDSizeInBytes = sizeof(luid);
            result = m_isFeatureSupported(sl::kFeatureDLSS, adapter);
            if (result != sl::Result::eOk) return Stop(ResultText(result));
            result = m_setD3DDevice(device);
            if (result != sl::Result::eOk) return Stop("slSetD3DDevice: " + ResultText(result));
            void* setOptions = nullptr;
            result = m_getFeatureFunction(sl::kFeatureDLSS, "slDLSSSetOptions", setOptions);
            if (result != sl::Result::eOk || !setOptions) return Stop("slDLSSSetOptions: " + ResultText(result));
            m_setOptions = reinterpret_cast<PFun_slDLSSSetOptions*>(setOptions);

            m_rayReconstructionError = rayReconstruction ? StartRayReconstruction(adapter) : "sl.dlss_d.dll or nvngx_dlssd.dll missing";
            if (!m_rayReconstructionError.empty()) Log("no Ray Reconstruction: " + m_rayReconstructionError);

            if (!CreateSwapChain(device)) return Stop("no swap chain for Streamline");

            sl::FeatureVersion version;
            m_version = m_getFeatureVersion(sl::kFeatureDLSS, version) == sl::Result::eOk
                ? "DLSS " + version.versionNGX.toStr() + ", Streamline " + version.versionSL.toStr() : "unknown";
            Log(m_version + " loaded from " + Narrow(directory));
            m_started = true;
            return true;
        }

        // Why it can't, empty when it can
        std::string StartRayReconstruction(const sl::AdapterInfo& adapter)
        {
            sl::Result result = m_isFeatureSupported(sl::kFeatureDLSS_RR, adapter);
            if (result == sl::Result::eErrorFeatureMissing || result == sl::Result::eErrorFeatureFailedToLoad) return "sl.dlss_d.dll or nvngx_dlssd.dll not loading";
            if (result != sl::Result::eOk) return ResultText(result);
            void* setOptions = nullptr;
            result = m_getFeatureFunction(sl::kFeatureDLSS_RR, "slDLSSDSetOptions", setOptions);
            if (result != sl::Result::eOk || !setOptions) return "slDLSSDSetOptions: " + ResultText(result);
            m_setRayReconstructionOptions = reinterpret_cast<PFun_slDLSSDSetOptions*>(setOptions);
            return "";
        }

        bool Stop(const std::string& error)
        {
            Shutdown();
            return Fail(error);
        }

        // Streamline's warnings and errors (its information messages aren't for KSP.log)
        static void Message(sl::LogType type, const char* message)
        {
            if (type == sl::LogType::eInfo || !message) return;
            std::string text(message);
            while (!text.empty() && (text.back() == '\n' || text.back() == '\r')) text.pop_back();
            Upscaling::Log((type == sl::LogType::eError ? "DLSS: error: " : "DLSS: warning: ") + text);
        }

        HMODULE m_interposer = nullptr; // stays loaded
        PFun_slInit* m_init = nullptr;
        PFun_slShutdown* m_shutdown = nullptr;
        PFun_slSetD3DDevice* m_setD3DDevice = nullptr;
        PFun_slIsFeatureSupported* m_isFeatureSupported = nullptr;
        PFun_slGetFeatureFunction* m_getFeatureFunction = nullptr;
        PFun_slGetFeatureVersion* m_getFeatureVersion = nullptr;
        PFun_slGetNewFrameToken* m_getNewFrameToken = nullptr;
        PFun_slSetConstants* m_setConstants = nullptr;
        PFun_slEvaluateFeature* m_evaluateFeature = nullptr;
        PFun_slFreeResources* m_freeResources = nullptr;
        PFun_slDLSSSetOptions* m_setOptions = nullptr;
        PFun_slDLSSDSetOptions* m_setRayReconstructionOptions = nullptr;
        PFun_slUpgradeInterface* m_upgradeInterface = nullptr;

        Microsoft::WRL::ComPtr<ID3D12CommandQueue> m_queue;
        Microsoft::WRL::ComPtr<IDXGISwapChain> m_swapChain;

        const sl::ViewportHandle m_viewport { 0u };
        const sl::ViewportHandle m_rayReconstructionViewport { 1u };
        bool m_hasSuperResolution = false, m_hasRayReconstruction = false; // their instances
        bool m_rayReconstructed = false; // the last frame
        sl::DLSSDPreset m_rayReconstructionModel = sl::DLSSDPreset::eDefault; // its instance's
        std::string m_rayReconstructionError = "not loaded yet";
        bool m_initialized = false; // slInit done, slShutdown due
        bool m_started = false;     // and running on the device
        bool m_loadFailed = false;
        std::string m_version;
    };
}

namespace Upscaling
{
    std::unique_ptr<Upscaler> CreateDlssUpscaler() { return std::make_unique<DlssUpscaler>(); }
}
