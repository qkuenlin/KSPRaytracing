// See Denoiser.h. SIGMA (shadows) and ReLAX (diffuse GI) each have their own NRD integration per view.

#include "Denoiser.h"

#include <NRI.h>
#include <Extensions/NRIHelper.h>
#include <Extensions/NRIWrapperD3D12.h>

#include <NRD.h>
#include <NRDIntegration.hpp>

#include <algorithm>
#include <cstring>
#include <memory>

namespace
{
    constexpr nrd::Identifier SigmaIdentifier = 0;
    constexpr nrd::Identifier RelaxIdentifier = 1;
    constexpr nrd::Identifier ReblurIdentifier = 2;
    constexpr int MaxViews = 8;

    struct ViewInstance
    {
        std::unique_ptr<nrd::Integration> integration;
        uint16_t width = 0, height = 0;
        int kind = 0; // ReLAX, ReBLUR: Denoiser::GIMode
    };
    ViewInstance g_views[MaxViews];   // SIGMA
    ViewInstance g_giViews[MaxViews]; // ReLAX diffuse
    ViewInstance g_specViews[MaxViews]; // ReLAX specular (reflections)

    const char* ResultName(nrd::Result result)
    {
        switch (result)
        {
        case nrd::Result::SUCCESS: return "success";
        case nrd::Result::FAILURE: return "failure";
        case nrd::Result::INVALID_ARGUMENT: return "invalid argument";
        case nrd::Result::UNSUPPORTED: return "unsupported";
        case nrd::Result::NON_UNIQUE_IDENTIFIER: return "non unique identifier";
        default: return "unknown";
        }
    }

    bool CreateInstance(ViewInstance& instance, ID3D12Device* device, ID3D12CommandQueue* queue, uint16_t width, uint16_t height,
                        const nrd::DenoiserDesc& denoiser, const char* name, std::string& error)
    {
        instance = ViewInstance();

        nrd::InstanceCreationDesc instanceDesc = {};
        instanceDesc.denoisers = &denoiser;
        instanceDesc.denoisersNum = 1;

        nrd::IntegrationCreationDesc integrationDesc = {};
        strncpy_s(integrationDesc.name, name, _TRUNCATE);
        integrationDesc.resourceWidth = width;
        integrationDesc.resourceHeight = height;
        integrationDesc.queuedFrameNum = 3;
        integrationDesc.autoWaitForIdle = true;

        // Our queue (shared with NVRHI): NRD records into our command list, nothing is submitted on its own
        nri::QueueFamilyD3D12Desc queueFamily = {};
        queueFamily.d3d12Queues = &queue;
        queueFamily.queueNum = 1;
        queueFamily.queueType = nri::QueueType::GRAPHICS;

        nri::DeviceCreationD3D12Desc deviceDesc = {};
        deviceDesc.d3d12Device = device;
        deviceDesc.queueFamilies = &queueFamily;
        deviceDesc.queueFamilyNum = 1;
        deviceDesc.disableD3D12EnhancedBarriers = true; // legacy barriers, as NVRHI uses
        deviceDesc.disableNVAPIInitialization = true;

        auto integration = std::make_unique<nrd::Integration>();
        nrd::Result result = integration->RecreateD3D12(integrationDesc, instanceDesc, deviceDesc);
        if (result != nrd::Result::SUCCESS)
        {
            error = std::string("NRD integration creation: ") + ResultName(result);
            return false;
        }

        instance.integration = std::move(integration);
        instance.width = width;
        instance.height = height;
        return true;
    }

    void SetResource(nrd::ResourceSnapshot& snapshot, nrd::ResourceType type, ID3D12Resource* resource)
    {
        nrd::Resource entry = {};
        entry.d3d12.resource = resource;
        entry.d3d12.format = 0; // typed resources
        entry.state = { nri::AccessBits::SHADER_RESOURCE_STORAGE, nri::Layout::SHADER_RESOURCE_STORAGE, nri::StageBits::COMPUTE_SHADER };
        snapshot.SetResource(type, entry);
    }

    template <typename F>
    nrd::CommonSettings CommonSettingsOf(const F& frame, bool created)
    {
        nrd::CommonSettings common = {};
        memcpy(common.viewToClipMatrix, frame.viewToClip, sizeof(common.viewToClipMatrix));
        memcpy(common.viewToClipMatrixPrev, frame.viewToClipPrev, sizeof(common.viewToClipMatrixPrev));
        memcpy(common.worldToViewMatrix, frame.worldToView, sizeof(common.worldToViewMatrix));
        memcpy(common.worldToViewMatrixPrev, frame.worldToViewPrev, sizeof(common.worldToViewMatrixPrev));
        common.motionVectorScale[0] = 1.0f;
        common.motionVectorScale[1] = 1.0f;
        common.motionVectorScale[2] = 1.0f; // z: the view depth change (Guides.hlsl)
        common.resourceSize[0] = common.resourceSizePrev[0] = common.rectSize[0] = common.rectSizePrev[0] = frame.width;
        common.resourceSize[1] = common.resourceSizePrev[1] = common.rectSize[1] = common.rectSizePrev[1] = frame.height;
        common.frameIndex = frame.frameIndex;
        common.disocclusionThreshold = frame.disocclusionThreshold;
        common.accumulationMode = frame.restart || created ? nrd::AccumulationMode::CLEAR_AND_RESTART : nrd::AccumulationMode::CONTINUE;
        return common;
    }
}

std::string Denoiser::LibraryInfo()
{
    const nrd::LibraryDesc* library = nrd::GetLibraryDesc();
    if (!library) return "NRD unavailable";

    return "NRD " + std::to_string(library->versionMajor) + "." + std::to_string(library->versionMinor) + "." +
           std::to_string(library->versionBuild) + " (normal encoding " + std::to_string(static_cast<int>(library->normalEncoding)) +
           ", roughness encoding " + std::to_string(static_cast<int>(library->roughnessEncoding)) + ")";
}

bool Denoiser::Denoise(int view, ID3D12Device* device, ID3D12CommandQueue* queue, ID3D12GraphicsCommandList* commandList,
                       const Frame& frame, std::string& error)
{
    if (view < 0 || view >= MaxViews || !frame.viewZ || !frame.normalRoughness || !frame.motion || !frame.penumbra || !frame.output)
    {
        error = "invalid denoiser inputs";
        return false;
    }

    ViewInstance& instance = g_views[view];
    bool created = false;
    if (!instance.integration || instance.width != frame.width || instance.height != frame.height)
    {
        if (instance.integration) instance.integration->Destroy(); // SIGMA only, ReLAX keeps its history
        instance = ViewInstance();
        if (!CreateInstance(instance, device, queue, frame.width, frame.height, { SigmaIdentifier, nrd::Denoiser::SIGMA_SHADOW },
                            "KSPRaytracing SIGMA", error))
            return false;
        created = true;
    }

    nrd::Integration& integration = *instance.integration;
    integration.NewFrame();

    nrd::CommonSettings common = CommonSettingsOf(frame, created);
    common.splitScreen = frame.splitScreen;

    nrd::Result result = integration.SetCommonSettings(common);
    if (result != nrd::Result::SUCCESS)
    {
        error = std::string("NRD common settings: ") + ResultName(result);
        return false;
    }

    nrd::SigmaSettings sigma = {};
    memcpy(sigma.lightDirection, frame.lightDirection, sizeof(sigma.lightDirection));
    sigma.planeDistanceSensitivity = frame.planeDistanceSensitivity;
    sigma.maxStabilizedFrameNum = std::min(frame.maxStabilizedFrameNum, nrd::SIGMA_MAX_HISTORY_FRAME_NUM);
    result = integration.SetDenoiserSettings(SigmaIdentifier, &sigma);
    if (result != nrd::Result::SUCCESS)
    {
        error = std::string("NRD SIGMA settings: ") + ResultName(result);
        return false;
    }

    nrd::ResourceSnapshot snapshot;
    snapshot.restoreInitialState = true; // every texture back to UNORDERED_ACCESS, as the caller tracks them
    SetResource(snapshot, nrd::ResourceType::IN_VIEWZ, frame.viewZ);
    SetResource(snapshot, nrd::ResourceType::IN_NORMAL_ROUGHNESS, frame.normalRoughness);
    SetResource(snapshot, nrd::ResourceType::IN_MV, frame.motion);
    SetResource(snapshot, nrd::ResourceType::IN_PENUMBRA, frame.penumbra);
    SetResource(snapshot, nrd::ResourceType::OUT_SHADOW_TRANSLUCENCY, frame.output);

    nri::CommandBufferD3D12Desc commandBuffer = {};
    commandBuffer.d3d12CommandList = reinterpret_cast<ID3D12CommandList*>(commandList);
    integration.DenoiseD3D12(&SigmaIdentifier, 1, commandBuffer, snapshot);
    return true;
}

bool Denoiser::DenoiseGI(int view, ID3D12Device* device, ID3D12CommandQueue* queue, ID3D12GraphicsCommandList* commandList,
                         const GIFrame& frame, std::string& error)
{
    const bool sh = IsSh(frame.mode);
    const bool specular = IsSpecular(frame.mode);
    const bool reblur = IsReblur(frame.mode);
    const nrd::Identifier identifier = reblur ? ReblurIdentifier : RelaxIdentifier;
    if (view < 0 || view >= MaxViews || !frame.viewZ || !frame.normalRoughness || !frame.motion || !frame.in0 || !frame.out0 ||
        (sh && (!frame.in1 || !frame.out1)))
    {
        error = "invalid GI denoiser inputs";
        return false;
    }

    ViewInstance& instance = specular ? g_specViews[view] : g_giViews[view];
    bool created = false;
    if (!instance.integration || instance.width != frame.width || instance.height != frame.height || instance.kind != frame.mode)
    {
        if (instance.integration) instance.integration->Destroy();
        instance = ViewInstance();
        const nrd::Denoiser kind = reblur
            ? (specular ? (sh ? nrd::Denoiser::REBLUR_SPECULAR_SH : nrd::Denoiser::REBLUR_SPECULAR)
                        : (sh ? nrd::Denoiser::REBLUR_DIFFUSE_SH : nrd::Denoiser::REBLUR_DIFFUSE))
            : (specular ? (sh ? nrd::Denoiser::RELAX_SPECULAR_SH : nrd::Denoiser::RELAX_SPECULAR)
                        : (sh ? nrd::Denoiser::RELAX_DIFFUSE_SH : nrd::Denoiser::RELAX_DIFFUSE));
        const nrd::DenoiserDesc denoiser = { identifier, kind };
        const std::string name = std::string("KSPRaytracing ") + (reblur ? "ReBLUR" : "ReLAX") + (specular ? " specular" : "") + (sh ? " SH" : "");
        if (!CreateInstance(instance, device, queue, frame.width, frame.height, denoiser, name.c_str(), error))
            return false;
        instance.kind = frame.mode;
        created = true;
    }

    nrd::Integration& integration = *instance.integration;
    integration.NewFrame();

    nrd::CommonSettings common = CommonSettingsOf(frame, created);
    common.enableValidation = frame.validation != nullptr;
    nrd::Result result = integration.SetCommonSettings(common);
    if (result != nrd::Result::SUCCESS)
    {
        error = std::string("NRD common settings: ") + ResultName(result);
        return false;
    }

    if (reblur)
    {
        nrd::ReblurSettings reblurSettings = {};
        reblurSettings.hitDistanceParameters.A = ReblurHitDistA;
        reblurSettings.hitDistanceParameters.B = ReblurHitDistB;
        reblurSettings.hitDistanceParameters.C = ReblurHitDistC;
        reblurSettings.maxAccumulatedFrameNum = std::min(frame.maxAccumulatedFrameNum, nrd::REBLUR_MAX_HISTORY_FRAME_NUM);
        reblurSettings.maxFastAccumulatedFrameNum = std::min(frame.maxFastAccumulatedFrameNum, reblurSettings.maxAccumulatedFrameNum);
        reblurSettings.maxStabilizedFrameNum = reblurSettings.maxAccumulatedFrameNum;
        reblurSettings.historyFixFrameNum = std::min(reblurSettings.historyFixFrameNum,
                                                     reblurSettings.maxFastAccumulatedFrameNum > 0 ? reblurSettings.maxFastAccumulatedFrameNum - 1 : 0u);
        reblurSettings.diffusePrepassBlurRadius = frame.prepassBlurRadius;
        reblurSettings.specularPrepassBlurRadius = frame.prepassBlurRadius;
        reblurSettings.enableAntiFirefly = frame.antiFirefly;
        reblurSettings.checkerboardMode = frame.checkerboard ? nrd::CheckerboardMode::BLACK : nrd::CheckerboardMode::OFF;
        result = integration.SetDenoiserSettings(ReblurIdentifier, &reblurSettings);
    }
    else
    {
        nrd::RelaxSettings relax = {};
        relax.diffuseMaxAccumulatedFrameNum = std::min(frame.maxAccumulatedFrameNum, nrd::RELAX_MAX_HISTORY_FRAME_NUM);
        relax.diffuseMaxFastAccumulatedFrameNum = std::min(frame.maxFastAccumulatedFrameNum, relax.diffuseMaxAccumulatedFrameNum);
        relax.diffusePrepassBlurRadius = frame.prepassBlurRadius;
        relax.specularMaxAccumulatedFrameNum = relax.diffuseMaxAccumulatedFrameNum;
        relax.specularMaxFastAccumulatedFrameNum = relax.diffuseMaxFastAccumulatedFrameNum;
        relax.specularPrepassBlurRadius = frame.prepassBlurRadius;
        relax.enableAntiFirefly = frame.antiFirefly;
        relax.checkerboardMode = frame.checkerboard ? nrd::CheckerboardMode::BLACK : nrd::CheckerboardMode::OFF;
        if (!frame.antilag)
        {
            relax.antilagSettings.accelerationAmount = 0.0f;
            relax.antilagSettings.resetAmount = 0.0f;
        }
        result = integration.SetDenoiserSettings(RelaxIdentifier, &relax);
    }
    if (result != nrd::Result::SUCCESS)
    {
        error = std::string(reblur ? "NRD ReBLUR settings: " : "NRD ReLAX settings: ") + ResultName(result);
        return false;
    }

    nrd::ResourceSnapshot snapshot;
    snapshot.restoreInitialState = true;
    SetResource(snapshot, nrd::ResourceType::IN_VIEWZ, frame.viewZ);
    SetResource(snapshot, nrd::ResourceType::IN_NORMAL_ROUGHNESS, frame.normalRoughness);
    SetResource(snapshot, nrd::ResourceType::IN_MV, frame.motion);
    if (specular && sh)
    {
        SetResource(snapshot, nrd::ResourceType::IN_SPEC_SH0, frame.in0);
        SetResource(snapshot, nrd::ResourceType::IN_SPEC_SH1, frame.in1);
        SetResource(snapshot, nrd::ResourceType::OUT_SPEC_SH0, frame.out0);
        SetResource(snapshot, nrd::ResourceType::OUT_SPEC_SH1, frame.out1);
    }
    else if (specular)
    {
        SetResource(snapshot, nrd::ResourceType::IN_SPEC_RADIANCE_HITDIST, frame.in0);
        SetResource(snapshot, nrd::ResourceType::OUT_SPEC_RADIANCE_HITDIST, frame.out0);
    }
    else if (sh)
    {
        SetResource(snapshot, nrd::ResourceType::IN_DIFF_SH0, frame.in0);
        SetResource(snapshot, nrd::ResourceType::IN_DIFF_SH1, frame.in1);
        SetResource(snapshot, nrd::ResourceType::OUT_DIFF_SH0, frame.out0);
        SetResource(snapshot, nrd::ResourceType::OUT_DIFF_SH1, frame.out1);
    }
    else
    {
        SetResource(snapshot, nrd::ResourceType::IN_DIFF_RADIANCE_HITDIST, frame.in0);
        SetResource(snapshot, nrd::ResourceType::OUT_DIFF_RADIANCE_HITDIST, frame.out0);
    }

    if (frame.validation) SetResource(snapshot, nrd::ResourceType::OUT_VALIDATION, frame.validation);

    nri::CommandBufferD3D12Desc commandBuffer = {};
    commandBuffer.d3d12CommandList = reinterpret_cast<ID3D12CommandList*>(commandList);
    integration.DenoiseD3D12(&identifier, 1, commandBuffer, snapshot);
    return true;
}

void Denoiser::Destroy(int view)
{
    for (int i = 0; i < MaxViews; i++)
    {
        if (view >= 0 && i != view) continue;
        if (g_views[i].integration) g_views[i].integration->Destroy();
        g_views[i] = ViewInstance();
        if (g_giViews[i].integration) g_giViews[i].integration->Destroy();
        g_giViews[i] = ViewInstance();
        if (g_specViews[i].integration) g_specViews[i].integration->Destroy();
        g_specViews[i] = ViewInstance();
    }
}
