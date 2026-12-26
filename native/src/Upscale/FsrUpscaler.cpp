// AMD FSR (FidelityFX SDK, amd_fidelityfx_loader_dx12.dll + amd_fidelityfx_upscaler_dx12.dll in PluginData, loaded on
// first use). Windows SDK D3D12 headers here (the FidelityFX DX12 header includes <d3d12.h>), never mixed with
// DirectX-Headers' in the same translation unit.

#include "Upscaler.h"

#include <windows.h>
#include <d3d12.h>

#include <vector>

#include "../../external/FidelityFX/api/include/ffx_api.h"
#include "../../external/FidelityFX/api/include/dx12/ffx_api_dx12.h"
#include "../../external/FidelityFX/upscalers/include/ffx_upscale.h"

namespace
{
    using namespace Upscaling;

    class FsrUpscaler final : public Upscaler
    {
    public:
        const char* Name() const override { return "FSR"; }
        std::string Version() const override { return m_version; }   // "FSR 4.x.x", ...
        std::string Offered() const override { return m_offered; }

        // The loader finds the upscaler DLL by name: loaded first from PluginData, the loader's lookup gets that one
        bool Load(ID3D12Device*) override
        {
            if (m_createContext) return true;
            if (m_loadFailed) return false;
            const std::wstring directory = PluginDirectory();
            const HMODULE upscalerDll = LoadLibraryW((directory + L"amd_fidelityfx_upscaler_dx12.dll").c_str());
            const HMODULE loader = LoadLibraryW((directory + L"amd_fidelityfx_loader_dx12.dll").c_str());
            if (!upscalerDll || !loader)
            {
                m_loadFailed = true;
                return Fail("amd_fidelityfx_loader_dx12.dll / amd_fidelityfx_upscaler_dx12.dll not found in " + Narrow(directory) +
                    " (error " + std::to_string(GetLastError()) + ")");
            }
            m_createContext = reinterpret_cast<PfnFfxCreateContext>(GetProcAddress(loader, "ffxCreateContext"));
            m_destroyContext = reinterpret_cast<PfnFfxDestroyContext>(GetProcAddress(loader, "ffxDestroyContext"));
            m_dispatch = reinterpret_cast<PfnFfxDispatch>(GetProcAddress(loader, "ffxDispatch"));
            m_query = reinterpret_cast<PfnFfxQuery>(GetProcAddress(loader, "ffxQuery"));
            if (!m_createContext || !m_destroyContext || !m_dispatch || !m_query)
            {
                m_createContext = nullptr;
                m_loadFailed = true;
                return Fail("the loader has no ffxCreateContext / ffxDispatch");
            }
            Log("FidelityFX SDK loaded from " + Narrow(directory));
            return true;
        }

        int Dispatch(ID3D12GraphicsCommandList* list, const Resources& resources, const Frame& frame) override
        {
            const Size& size = ContextSize();
            ffxDispatchDescUpscale dispatch = {};
            dispatch.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE;
            dispatch.commandList = list;
            dispatch.color = ffxApiGetResourceDX12(resources[Slot::Color], FFX_API_RESOURCE_STATE_COMPUTE_READ);
            dispatch.depth = ffxApiGetResourceDX12(resources[Slot::Depth], FFX_API_RESOURCE_STATE_COMPUTE_READ);
            dispatch.motionVectors = ffxApiGetResourceDX12(resources[Slot::Motion], FFX_API_RESOURCE_STATE_COMPUTE_READ);
            dispatch.output = ffxApiGetResourceDX12(resources[Slot::Output], FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
            dispatch.jitterOffset = { frame.jitterX, frame.jitterY };
            dispatch.motionVectorScale = { frame.motionScaleX, frame.motionScaleY };
            dispatch.renderSize = { size.renderW, size.renderH };
            dispatch.upscaleSize = { size.displayW, size.displayH };
            dispatch.enableSharpening = frame.sharpness > 0.0f;
            dispatch.sharpness = frame.sharpness;
            dispatch.frameTimeDelta = frame.frameTimeMs;
            dispatch.preExposure = 1.0f;
            dispatch.reset = frame.reset;
            dispatch.cameraNear = frame.cameraNear;
            dispatch.cameraFar = frame.cameraFar;
            dispatch.cameraFovAngleVertical = frame.fovY;
            dispatch.viewSpaceToMetersFactor = 1.0f;
            dispatch.flags = frame.debugView ? FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW : 0u;
            return static_cast<int>(m_dispatch(&m_context, &dispatch.header));
        }

    protected:
        // The debug view is a flag of the context's too
        uint32_t ContextVariant(const Frame& frame) const override { return frame.debugView != 0 ? 1u : 0u; }

        bool CreateContext(ID3D12Device* device, const Size& size, const Frame& frame) override
        {
            ffxCreateBackendDX12Desc backend = {};
            backend.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
            backend.device = device;

            ffxCreateContextDescUpscaleVersion version = {};
            version.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
            version.header.pNext = &backend.header;
            version.version = FFX_UPSCALER_VERSION;

            ffxCreateContextDescUpscale desc = {};
            desc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
            desc.header.pNext = &version.header;
            // Unity's depth is reversed (1 near, 0 far); the color is the camera's final image, display referred, gamma
            // space (KSP renders in gamma), clamped to 0..1 by the copy shader
            desc.flags = FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE |
                         (frame.debugView != 0 ? FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION : 0u);
            desc.maxRenderSize = { size.renderW, size.renderH };
            desc.maxUpscaleSize = { size.displayW, size.displayH };
            desc.fpMessage = &Message;

            const ffxReturnCode_t result = m_createContext(&m_context, &desc.header, nullptr);
            if (result != FFX_API_RETURN_OK)
            {
                m_context = nullptr;
                return Fail("ffxCreateContext failed (" + std::to_string(result) + ")");
            }
            QueryVersions(device);
            Log("upscaler " + m_version + " (offered: " + (m_offered.empty() ? "?" : m_offered) + ")");
            return true;
        }

        void DestroyContext() override
        {
            if (m_context) m_destroyContext(&m_context, nullptr);
            m_context = nullptr;
        }

        void ForgetContext() override { m_context = nullptr; }

    private:
        // Which upscaler the SDK picked for this device (FSR 4 on RDNA 4, else FSR 3.1), and the ones it offers
        void QueryVersions(ID3D12Device* device)
        {
            ffxQueryGetProviderVersion provider = {};
            provider.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
            m_version = m_query(&m_context, &provider.header) == FFX_API_RETURN_OK && provider.versionName
                ? provider.versionName : "unknown";
            uint64_t count = 0;
            ffxQueryDescGetVersions versions = {};
            versions.header.type = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
            versions.createDescType = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
            versions.device = device;
            versions.outputCount = &count;
            m_offered.clear();
            if (m_query(nullptr, &versions.header) != FFX_API_RETURN_OK || count == 0) return;
            std::vector<const char*> names(static_cast<size_t>(count), nullptr);
            std::vector<uint64_t> ids(static_cast<size_t>(count), 0);
            versions.versionNames = names.data();
            versions.versionIds = ids.data();
            if (m_query(nullptr, &versions.header) != FFX_API_RETURN_OK) return;
            for (uint64_t i = 0; i < count; i++)
                m_offered += std::string(m_offered.empty() ? "" : ", ") + (names[i] ? names[i] : "?");
        }

        static void Message(uint32_t type, const wchar_t* message)
        {
            Upscaling::Log(std::string(type == FFX_API_MESSAGE_TYPE_ERROR ? "FSR: error: " : "FSR: warning: ") + Narrow(message ? message : L""));
        }

        PfnFfxCreateContext m_createContext = nullptr;
        PfnFfxDestroyContext m_destroyContext = nullptr;
        PfnFfxDispatch m_dispatch = nullptr;
        PfnFfxQuery m_query = nullptr;
        bool m_loadFailed = false;
        ffxContext m_context = nullptr;
        std::string m_version, m_offered;
    };
}

namespace Upscaling
{
    std::unique_ptr<Upscaler> CreateFsrUpscaler() { return std::make_unique<FsrUpscaler>(); }
}
