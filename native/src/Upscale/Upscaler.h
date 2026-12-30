// The base of the upscalers (FSR, DLSS, XeSS): what differs between them, behind the common part (Upscaling.cpp: Unity's
// textures shared with D3D12, the command list, the timings, the frame's parameters). An upscaler only has its SDK to
// load, a context for a render and display size to create and destroy, and an upscale to record.
//
// To add one: a class deriving from Upscaler, its Create function below, its Type (the same value as the C# side's
// UpscalerType) and its line in Upscaling.cpp's Create.

#pragma once

#include <stdint.h>

#include <memory>
#include <string>

struct ID3D12Device;
struct ID3D12GraphicsCommandList;
struct ID3D12Resource;

namespace Upscaling
{
    enum class Type : int
    {
        None = 0,
        Fsr = 1,
        Dlss = 2,
        Xess = 3,
    };
    constexpr int TypeCount = 4;

    // The C# side's UpscalerScaling
    enum class Scaling : int
    {
        NativeAA = 0,
        Quality,
        Balanced,
        Performance,
        UltraPerformance,
        // XeSS's only, between NativeAA and Quality
        UltraQualityPlus,
        UltraQuality,
    };

    struct Size
    {
        uint32_t renderW = 0, renderH = 0, displayW = 0, displayH = 0;
        bool operator==(const Size& other) const
        {
            return renderW == other.renderW && renderH == other.renderH && displayW == other.displayW && displayH == other.displayH;
        }
    };

    // One frame's parameters (KSPRT_SetUpscaleFrame)
    struct Frame
    {
        Type type = Type::None;
        Scaling scaling = Scaling::Quality;
        int model = 0;                                   // the upscaler's own model number, 0: its choice
        float jitterX = 0.0f, jitterY = 0.0f;            // pixels
        float motionScaleX = 0.0f, motionScaleY = 0.0f;  // UV motion -> pixel motion (current to previous)
        float cameraNear = 0.1f, cameraFar = 1000.0f;
        float fovY = 1.0f;                               // radians
        float frameTimeMs = 16.0f;
        float sharpness = 0.0f;                          // 0: none
        bool reset = false;
        int debugView = 0;
        bool rayReconstruction = false;                  // wanted (the C# side's), in the upscaler's place when there are guides
        int rayReconstructionModel = 0;                  // as model, the ray reconstruction's
        int mainView = -1, ivaView = -1;                 // the ray traced views (Plugin.cpp's) its guides come from, -1: none
        float glowFalloff = 0.0f;                        // KSP's glow over its output (Slot::Glow), 0: none this frame
        bool layers = false;                             // Slot::BeforeLayers and AfterLayers are this frame's
        bool distortion = false;                         // Slot::Distortion is
        bool waterReflections = false;                   // Slot::WaterReflections is
        bool raw = false;                                // a ray reconstruction before the main camera's image effects: color and output HDR
    };

    // The textures an upscale reads and writes, in the C# side's order (Upscaling.TextureSlot). The first four are always
    // there; more inputs go before Count: optional ones, null when not given
    enum class Slot : int
    {
        Color = 0, // render resolution, display referred, gamma space, 0..1
        Depth,     // render resolution, Unity's depth: reversed (1 near, 0 far)
        Motion,    // render resolution, UV space, current minus previous
        Output,    // display resolution
        Glow,      // optional, render resolution: the highlighted parts' rim color, over a ray reconstruction (HighlightGlow.hlsl)
        GlowDepth, // with it: those parts' own depth, as Depth
        BeforeLayers, // optional, render resolution, for a ray reconstruction: the main camera's image (HDR, before its image
        AfterLayers,  // effects) before and after its transparent objects (clouds, plumes, particles...)
        Distortion,   // optional, render resolution: heat haze, the UV each pixel shows instead of its own (negative: its own)
        WaterReflections, // optional, render resolution, for a ray reconstruction: what the water's reflections added to BeforeLayers
        Count,
    };
    constexpr int SlotCount = static_cast<int>(Slot::Count);

    // What a ray reconstruction (DLSS RR) reads besides (RayReconstruction.cpp makes it): textures at the render
    // resolution, in NON_PIXEL_SHADER_RESOURCE, and the camera
    struct Guides
    {
        ID3D12Resource* diffuseAlbedo = nullptr;       // linear
        ID3D12Resource* specularAlbedo = nullptr;      // linear, the environment BRDF's
        ID3D12Resource* normalRoughness = nullptr;     // world normal, w = linear roughness
        ID3D12Resource* linearDepth = nullptr;         // view depth
        ID3D12Resource* specularHitDistance = nullptr; // world distance, 0: none
        ID3D12Resource* beforeLayers = nullptr;        // the color without the transparent objects over it; null: not given
        // Row major, row vectors (v * M), without the jitter; the view's z forward, the clip space's y down the rows
        float worldToView[16] = {}, viewToClip[16] = {};
    };

    // On the D3D12 device: the inputs in NON_PIXEL_SHADER_RESOURCE, the output in UNORDERED_ACCESS, and left so.
    // With guides: ray reconstruct instead, the color (noisy) and the output linear
    struct Resources
    {
        ID3D12Resource* textures[SlotCount] = {};
        const Guides* guides = nullptr;

        ID3D12Resource* operator[](Slot slot) const { return textures[static_cast<int>(slot)]; }
    };

    class Upscaler
    {
    public:
        virtual ~Upscaler() = default; // no GPU work: Release before, on the render thread

        virtual const char* Name() const = 0;
        // Its DLLs loaded and its SDK started on the device, once (a failure is remembered); false when it can't run
        // here, Error() says why. On a loading thread (Upscaling.cpp, Prepare), alone with this upscaler until it returns
        virtual bool Load(ID3D12Device* device) = 0;
        // Its SDK stopped, before the device goes (after Release)
        virtual void Unload() {}
        // Records the upscale; the SDK's result (0: OK)
        virtual int Dispatch(ID3D12GraphicsCommandList* list, const Resources& resources, const Frame& frame) = 0;

        // The active version, and the versions offered (empty: only that one)
        virtual std::string Version() const { return ""; }
        virtual std::string Offered() const { return ""; }
        // The render size it wants for a display size, once loaded; false: the C# side's ratios. From any thread
        virtual bool RenderSize(Scaling, uint32_t /*displayW*/, uint32_t /*displayH*/, uint32_t& /*renderW*/, uint32_t& /*renderH*/) { return false; }
        // The pixels just uncovered given a motion without a history (UncoveredMotion.h): it ghosts there otherwise
        virtual bool WantsUncoveredMotion() const { return false; }
        // Why it can't ray reconstruct (Resources::guides), empty when it can; once loaded
        virtual std::string RayReconstructionError() const { return "not a feature of this upscaler"; }
        // Why Load or EnsureContext failed, for the settings window
        const std::string& Error() const { return m_error; }

        // The context for this size, made again when it (or the frame's variant) changes (created: just now)
        bool EnsureContext(ID3D12Device* device, const Size& size, const Frame& frame, bool& created);
        bool HasContext() const { return m_hasContext; }
        // Destroys the context, once the GPU is done with it
        void Release();
        // The context's device is gone, and the context with it
        void DeviceLost();

    protected:
        virtual bool CreateContext(ID3D12Device* device, const Size& size, const Frame& frame) = 0;
        virtual void DestroyContext() = 0;
        virtual void ForgetContext() = 0;
        // Anything of the frame's parameters the context is made for, besides the size
        virtual uint32_t ContextVariant(const Frame&) const { return 0; }

        const Size& ContextSize() const { return m_size; }
        void Log(const std::string& text) const;
        bool Fail(const std::string& error); // logs it and keeps it for Error(); returns false

        static std::wstring PluginDirectory(); // with its trailing separator
        static std::string Narrow(const std::wstring& text);

    private:
        bool m_hasContext = false;
        Size m_size;
        uint32_t m_variant = 0;
        std::string m_error;
    };

    std::unique_ptr<Upscaler> CreateFsrUpscaler();
    std::unique_ptr<Upscaler> CreateDlssUpscaler();
    std::unique_ptr<Upscaler> CreateXessUpscaler();

    // Upscaling.cpp, for the upscalers
    void Log(const std::string& text);
    void WaitIdle(); // the D3D12 queue's work so far done
}
