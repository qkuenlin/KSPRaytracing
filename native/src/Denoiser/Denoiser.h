// Shadow denoising with NVIDIA's NRD (SIGMA), through its NRI integration layer on our D3D12 device and queue.
// Kept in its own translation unit: NRI includes the Windows SDK's D3D12 headers, the rest of the plugin uses
// NVRHI's (DirectX-Headers), and the two must not meet in one file.

#pragma once

#include <stdint.h>
#include <string>

struct ID3D12Device;
struct ID3D12CommandQueue;

namespace Denoiser
{
    // NRD's version and normal encoding, for the log
    std::string LibraryInfo();

    // Creates (or recreates, for a new size) the SIGMA instance and its resources on the device. Render thread.
    // Returns false with the reason in error.
    bool Create(ID3D12Device* device, ID3D12CommandQueue* queue, uint16_t width, uint16_t height, std::string& error);

    // Releases everything NRD holds (waits for the queue), before the device goes
    void Destroy();

    bool IsCreated();
}
