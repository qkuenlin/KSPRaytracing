// Intel XeSS Super Resolution (libxess.dll in PluginData, loaded on first use): on any GPU with shader model 6.4, Intel's own
// version of it on theirs (the driver's, when newer). Windows SDK D3D12 headers here, never mixed with DirectX-Headers' in
// the same translation unit.
//
// XeSS wants a linear color: KSP's image is converted before, and its output back after (measured on a test scene: closer to
// the truth than the gamma space image given as it is).
//
// Its context exists as long as it's loaded, for RenderSize, but holds nothing for a size until CreateContext. Its library
// isn't thread safe, and RenderSize is asked by Unity's main thread: a lock around every use of the context.

#include "Upscaler.h"

#include <windows.h>
#include <d3d12.h>
#include <wrl/client.h>

#include <mutex>
#include <utility>
#include <vector>

#include "ComputePass.h"

#include "../../external/XeSS/inc/xess/xess.h"
#include "../../external/XeSS/inc/xess/xess_d3d12.h"

#include "RayReconstructionOutput.h"
#include "UpscaleToLinear.h"

#pragma comment(lib, "version.lib")

namespace
{
    using namespace Upscaling;
    using Microsoft::WRL::ComPtr;

    // The same for the pipelines' build and the context: Unity's reversed depth, a color within 0..1
    constexpr uint32_t InitFlags = XESS_INIT_FLAG_INVERTED_DEPTH | XESS_INIT_FLAG_LDR_INPUT_COLOR;

    std::string ResultText(xess_result_t result)
    {
        switch (result)
        {
        case XESS_RESULT_ERROR_UNSUPPORTED_DEVICE: return "needs a GPU with shader model 6.4";
        case XESS_RESULT_ERROR_UNSUPPORTED_DRIVER: return "the graphics driver is too old for XeSS";
        case XESS_RESULT_ERROR_DEVICE_OUT_OF_MEMORY: return "not enough video memory";
        default: return "XeSS error " + std::to_string(static_cast<int>(result));
        }
    }

    xess_quality_settings_t Quality(Scaling scaling)
    {
        switch (scaling)
        {
        case Scaling::NativeAA: return XESS_QUALITY_SETTING_AA;
        case Scaling::UltraQualityPlus: return XESS_QUALITY_SETTING_ULTRA_QUALITY_PLUS;
        case Scaling::UltraQuality: return XESS_QUALITY_SETTING_ULTRA_QUALITY;
        case Scaling::Balanced: return XESS_QUALITY_SETTING_BALANCED;
        case Scaling::Performance: return XESS_QUALITY_SETTING_PERFORMANCE;
        case Scaling::UltraPerformance: return XESS_QUALITY_SETTING_ULTRA_PERFORMANCE;
        default: return XESS_QUALITY_SETTING_QUALITY;
        }
    }

    std::string VersionText(const xess_version_t& version)
    {
        return std::to_string(version.major) + "." + std::to_string(version.minor) + "." + std::to_string(version.patch);
    }

    class XessUpscaler final : public Upscaler
    {
    public:
        const char* Name() const override { return "XeSS"; }
        std::string Version() const override { return m_version; }
        bool WantsUncoveredMotion() const override { return true; }

        bool Load(ID3D12Device* device) override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            if (m_context) return true;
            if (m_loadFailed) return false;
            m_loadFailed = !LoadLibraries() || !MakeContext(device, true);
            if (m_loadFailed) return false;

            xess_version_t version = {}, driver = {};
            m_getVersion(&version);
            m_version = "XeSS " + VersionText(version);
            // Intel's own version, on their GPUs
            if (m_getIntelXeFXVersion(m_context, &driver) == XESS_RESULT_SUCCESS && (driver.major || driver.minor || driver.patch))
                m_version += ", Intel XeFX " + VersionText(driver);
            if (m_isOptimalDriver(m_context) == XESS_RESULT_WARNING_OLD_DRIVER)
                m_version += " (a newer graphics driver is recommended)";
            Log("loaded, " + m_version);
            return true;
        }

        void Unload() override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            Destroy();
            m_loadFailed = false;
        }

        // The sizes it takes: the optimal one is the smallest of the mode too
        bool RenderSize(Scaling scaling, uint32_t displayW, uint32_t displayH, uint32_t& renderW, uint32_t& renderH) override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            if (!m_context) return false;
            const xess_2d_t display = { displayW, displayH };
            xess_2d_t optimal = {}, smallest = {}, largest = {};
            if (m_getOptimalInputResolution(m_context, &display, Quality(scaling), &optimal, &smallest, &largest) < 0 || !optimal.x || !optimal.y)
                return false;
            renderW = optimal.x;
            renderH = optimal.y;
            return true;
        }

        int Dispatch(ID3D12GraphicsCommandList* list, const Resources& resources, const Frame& frame) override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            const Size& size = ContextSize();
            const uint32_t frameIndex = m_frameIndex++;
            Convert(list, frameIndex, 0, m_toLinear.Get(), resources[Slot::Color], m_linearColor.Get(), size.renderW, size.renderH);
            D3D12_RESOURCE_BARRIER barrier = Transition(m_linearColor.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            list->ResourceBarrier(1, &barrier);

            m_setVelocityScale(m_context, frame.motionScaleX, frame.motionScaleY);
            xess_d3d12_execute_params_t params = {};
            params.pColorTexture = m_linearColor.Get();
            params.pVelocityTexture = resources[Slot::Motion];
            params.pDepthTexture = resources[Slot::Depth];
            params.pOutputTexture = m_linearOutput.Get();
            params.jitterOffsetX = frame.jitterX;
            params.jitterOffsetY = frame.jitterY;
            params.exposureScale = 1.0f;
            params.resetHistory = frame.reset ? 1u : 0u;
            params.inputWidth = size.renderW;
            params.inputHeight = size.renderH;
            const xess_result_t result = m_execute(m_context, list, &params);

            std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
            list->ResourceBarrier(1, &barrier);
            if (result < 0) return static_cast<int>(result);

            barrier = Transition(m_linearOutput.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            list->ResourceBarrier(1, &barrier);
            Convert(list, frameIndex, 1, m_toDisplay.Get(), m_linearOutput.Get(), resources[Slot::Output], size.displayW, size.displayH);
            std::swap(barrier.Transition.StateBefore, barrier.Transition.StateAfter);
            list->ResourceBarrier(1, &barrier);
            return 0; // above 0: a warning
        }

    protected:
        uint32_t ContextVariant(const Frame& frame) const override { return static_cast<uint32_t>(frame.scaling); }

        bool CreateContext(ID3D12Device* device, const Size& size, const Frame& frame) override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            if (!m_context && !MakeContext(device, false)) return false;
            m_device = device;
            if (!CreatePasses(device, size)) return Fail("its color passes or textures can't be created");

            xess_d3d12_init_params_t params = {};
            params.outputResolution = { size.displayW, size.displayH };
            params.qualitySetting = Quality(frame.scaling);
            params.initFlags = InitFlags;
            const xess_result_t result = m_init(m_context, &params);
            if (result < 0) return Fail("xessD3D12Init: " + ResultText(result));
            return true;
        }

        // Only destroying it gives its memory back (hundreds of MB): an empty one in its place
        void DestroyContext() override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            ComPtr<ID3D12Device> device = m_device;
            Destroy();
            if (device) MakeContext(device.Get(), false);
        }

        void ForgetContext() override
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            Destroy();
            m_loadFailed = false;
        }

    private:
        bool LoadLibraries()
        {
            if (m_createContext) return true;
            // It needs Microsoft's Visual C++ runtime, 14.40 or newer: with an older one it may crash, not fail to load
            const HMODULE runtime = LoadLibraryW(L"msvcp140.dll");
            const uint32_t runtimeVersion = runtime ? FileVersion(runtime) : 0;
            if (!runtime || (runtimeVersion != 0 && runtimeVersion < (14u << 16 | 40u)))
                return Fail("needs the Microsoft Visual C++ Redistributable (x64) 14.40 or newer" +
                            (runtime ? ", " + std::to_string(runtimeVersion >> 16) + "." + std::to_string(runtimeVersion & 0xffff) + " is installed" : std::string()));

            const std::wstring directory = PluginDirectory();
            const HMODULE library = LoadLibraryW((directory + L"libxess.dll").c_str());
            if (!library)
                return Fail("libxess.dll not found in " + Narrow(directory) + ", or not loading (error " + std::to_string(GetLastError()) + ")");
            const bool complete =
                Get(library, "xessGetVersion", m_getVersion) & Get(library, "xessGetIntelXeFXVersion", m_getIntelXeFXVersion) &
                Get(library, "xessIsOptimalDriver", m_isOptimalDriver) & Get(library, "xessGetOptimalInputResolution", m_getOptimalInputResolution) &
                Get(library, "xessSetVelocityScale", m_setVelocityScale) & Get(library, "xessSetLoggingCallback", m_setLoggingCallback) &
                Get(library, "xessDestroyContext", m_destroyContext) & Get(library, "xessD3D12BuildPipelines", m_buildPipelines) &
                Get(library, "xessD3D12Init", m_init) & Get(library, "xessD3D12Execute", m_execute) &
                Get(library, "xessD3D12CreateContext", m_createContext);
            if (complete) return true;
            m_createContext = nullptr;
            return Fail("libxess.dll is another version, functions are missing");
        }

        template <typename Function>
        static bool Get(HMODULE library, const char* name, Function& function)
        {
            function = reinterpret_cast<Function>(GetProcAddress(library, name));
            return function != nullptr;
        }

        // Major << 16 | minor, 0: unknown
        static uint32_t FileVersion(HMODULE module)
        {
            wchar_t path[MAX_PATH] = {};
            GetModuleFileNameW(module, path, MAX_PATH);
            DWORD ignored = 0;
            const DWORD size = GetFileVersionInfoSizeW(path, &ignored);
            if (!size) return 0;
            std::vector<uint8_t> data(size);
            VS_FIXEDFILEINFO* info = nullptr;
            UINT length = 0;
            if (!GetFileVersionInfoW(path, 0, size, data.data()) || !VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&info), &length) || !info)
                return 0;
            return info->dwFileVersionMS;
        }

        // The context without a size. Its shaders compiled here (a second the first time, then in the driver's cache): waited
        // for on the loading thread, in the background on the render thread
        bool MakeContext(ID3D12Device* device, bool wait)
        {
            xess_result_t result = m_createContext(device, &m_context);
            if (result < 0)
            {
                m_context = nullptr;
                return Fail(ResultText(result));
            }
            m_setLoggingCallback(m_context, XESS_LOGGING_LEVEL_WARNING, &Message);
            result = m_buildPipelines(m_context, nullptr, wait, InitFlags);
            if (result >= 0) return true;
            m_destroyContext(m_context);
            m_context = nullptr;
            return Fail("xessD3D12BuildPipelines: " + ResultText(result));
        }

        // The GPU done with it, or the device gone
        void Destroy()
        {
            if (m_context) m_destroyContext(m_context);
            m_context = nullptr;
            m_linearColor.Reset();
            m_linearOutput.Reset();
            m_toLinear.Reset();
            m_toDisplay.Reset();
            m_passes = ComputePasses();
            m_device.Reset();
        }

        bool CreatePasses(ID3D12Device* device, const Size& size)
        {
            m_passes = ComputePasses();
            return m_passes.Create(device, 2, 1, 1, 2) &&
                   m_passes.CreatePipeline(device, g_UpscaleToLinearCS, sizeof(g_UpscaleToLinearCS), m_toLinear) &&
                   m_passes.CreatePipeline(device, g_RayReconstructionOutputCS, sizeof(g_RayReconstructionOutputCS), m_toDisplay) &&
                   CreateTexture(device, size.renderW, size.renderH, m_linearColor) &&
                   CreateTexture(device, size.displayW, size.displayH, m_linearOutput);
        }

        // Between two frames: UNORDERED_ACCESS
        static bool CreateTexture(ID3D12Device* device, uint32_t width, uint32_t height, ComPtr<ID3D12Resource>& texture)
        {
            D3D12_HEAP_PROPERTIES properties = {};
            properties.Type = D3D12_HEAP_TYPE_DEFAULT;
            D3D12_RESOURCE_DESC desc = {};
            desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            desc.Width = width;
            desc.Height = height;
            desc.DepthOrArraySize = desc.MipLevels = 1;
            desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
            desc.SampleDesc.Count = 1;
            desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            return SUCCEEDED(device->CreateCommittedResource(&properties, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                                                             nullptr, IID_PPV_ARGS(texture.ReleaseAndGetAddressOf())));
        }

        void Convert(ID3D12GraphicsCommandList* list, uint32_t frameIndex, uint32_t pass, ID3D12PipelineState* pipeline,
                     ID3D12Resource* input, ID3D12Resource* output, uint32_t width, uint32_t height)
        {
            const uint32_t table = m_passes.Table(m_device.Get(), frameIndex, pass);
            m_passes.Srv(m_device.Get(), table, 0, input);
            m_passes.Uav(m_device.Get(), table, 0, output);
            const uint32_t constants[2] = { width, height };
            m_passes.Run(list, table, pipeline, constants, 2, width, height);
        }

        static void Message(const char* message, xess_logging_level_t level)
        {
            Upscaling::Log(std::string(level == XESS_LOGGING_LEVEL_ERROR ? "XeSS: error: " : "XeSS: warning: ") + (message ? message : ""));
        }

        decltype(&xessGetVersion) m_getVersion = nullptr;
        decltype(&xessGetIntelXeFXVersion) m_getIntelXeFXVersion = nullptr;
        decltype(&xessIsOptimalDriver) m_isOptimalDriver = nullptr;
        decltype(&xessGetOptimalInputResolution) m_getOptimalInputResolution = nullptr;
        decltype(&xessSetVelocityScale) m_setVelocityScale = nullptr;
        decltype(&xessSetLoggingCallback) m_setLoggingCallback = nullptr;
        decltype(&xessDestroyContext) m_destroyContext = nullptr;
        decltype(&xessD3D12CreateContext) m_createContext = nullptr;
        decltype(&xessD3D12BuildPipelines) m_buildPipelines = nullptr;
        decltype(&xessD3D12Init) m_init = nullptr;
        decltype(&xessD3D12Execute) m_execute = nullptr;

        std::mutex m_mutex;
        bool m_loadFailed = false;
        std::string m_version;
        xess_context_handle_t m_context = nullptr;
        ComPtr<ID3D12Device> m_device; // while there is a size
        ComputePasses m_passes;
        ComPtr<ID3D12PipelineState> m_toLinear, m_toDisplay;
        ComPtr<ID3D12Resource> m_linearColor, m_linearOutput;
        uint32_t m_frameIndex = 0;
    };
}

namespace Upscaling
{
    std::unique_ptr<Upscaler> CreateXessUpscaler() { return std::make_unique<XessUpscaler>(); }
}
