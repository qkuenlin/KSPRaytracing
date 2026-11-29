// See Denoiser.h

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
    constexpr int MaxViews = 8;

    struct ViewInstance
    {
        std::unique_ptr<nrd::Integration> integration;
        uint16_t width = 0, height = 0;
    };
    ViewInstance g_views[MaxViews];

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

    bool CreateInstance(ViewInstance& instance, ID3D12Device* device, ID3D12CommandQueue* queue, uint16_t width, uint16_t height, std::string& error)
    {
        instance = ViewInstance();

        const nrd::DenoiserDesc denoisers[] = { { SigmaIdentifier, nrd::Denoiser::SIGMA_SHADOW } };

        nrd::InstanceCreationDesc instanceDesc = {};
        instanceDesc.denoisers = denoisers;
        instanceDesc.denoisersNum = 1;

        nrd::IntegrationCreationDesc integrationDesc = {};
        strncpy_s(integrationDesc.name, "KSPRaytracing SIGMA", _TRUNCATE);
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
        Destroy(view);
        if (!CreateInstance(instance, device, queue, frame.width, frame.height, error))
            return false;
        created = true;
    }

    nrd::Integration& integration = *instance.integration;
    integration.NewFrame();

    nrd::CommonSettings common = {};
    memcpy(common.viewToClipMatrix, frame.viewToClip, sizeof(common.viewToClipMatrix));
    memcpy(common.viewToClipMatrixPrev, frame.viewToClipPrev, sizeof(common.viewToClipMatrixPrev));
    memcpy(common.worldToViewMatrix, frame.worldToView, sizeof(common.worldToViewMatrix));
    memcpy(common.worldToViewMatrixPrev, frame.worldToViewPrev, sizeof(common.worldToViewMatrixPrev));
    common.motionVectorScale[0] = 1.0f;
    common.motionVectorScale[1] = 1.0f;
    common.motionVectorScale[2] = 0.0f;
    common.resourceSize[0] = common.resourceSizePrev[0] = common.rectSize[0] = common.rectSizePrev[0] = frame.width;
    common.resourceSize[1] = common.resourceSizePrev[1] = common.rectSize[1] = common.rectSizePrev[1] = frame.height;
    common.frameIndex = frame.frameIndex;
    common.disocclusionThreshold = frame.disocclusionThreshold;
    common.splitScreen = frame.splitScreen;
    common.accumulationMode = frame.restart || created ? nrd::AccumulationMode::CLEAR_AND_RESTART : nrd::AccumulationMode::CONTINUE;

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

void Denoiser::Destroy(int view)
{
    for (int i = 0; i < MaxViews; i++)
    {
        if (view >= 0 && i != view) continue;
        if (g_views[i].integration) g_views[i].integration->Destroy();
        g_views[i] = ViewInstance();
    }
}
