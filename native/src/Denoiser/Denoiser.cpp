// See Denoiser.h

#include "Denoiser.h"

#include <NRI.h>
#include <Extensions/NRIHelper.h>
#include <Extensions/NRIWrapperD3D12.h>

#include <NRD.h>
#include <NRDIntegration.hpp>

#include <cstring>

namespace
{
    constexpr nrd::Identifier SigmaIdentifier = 0;

    nrd::Integration* g_integration = nullptr;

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
}

std::string Denoiser::LibraryInfo()
{
    const nrd::LibraryDesc* library = nrd::GetLibraryDesc();
    if (!library) return "NRD unavailable";

    return "NRD " + std::to_string(library->versionMajor) + "." + std::to_string(library->versionMinor) + "." +
           std::to_string(library->versionBuild) + " (normal encoding " + std::to_string(static_cast<int>(library->normalEncoding)) +
           ", roughness encoding " + std::to_string(static_cast<int>(library->roughnessEncoding)) + ")";
}

bool Denoiser::Create(ID3D12Device* device, ID3D12CommandQueue* queue, uint16_t width, uint16_t height, std::string& error)
{
    Destroy();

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

    g_integration = new nrd::Integration();
    nrd::Result result = g_integration->RecreateD3D12(integrationDesc, instanceDesc, deviceDesc);
    if (result != nrd::Result::SUCCESS)
    {
        error = std::string("NRD integration creation: ") + ResultName(result);
        delete g_integration;
        g_integration = nullptr;
        return false;
    }

    return true;
}

void Denoiser::Destroy()
{
    if (!g_integration) return;

    g_integration->Destroy();
    delete g_integration;
    g_integration = nullptr;
}

bool Denoiser::IsCreated()
{
    return g_integration != nullptr;
}
