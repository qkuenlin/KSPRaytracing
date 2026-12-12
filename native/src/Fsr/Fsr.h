// AMD FSR upscaling (FidelityFX SDK, amd_fidelityfx_loader_dx12.dll + amd_fidelityfx_upscaler_dx12.dll in PluginData,
// loaded on first use) on the bridge's D3D12 device. Unity renders the 3D cameras at the render resolution, hands over
// the color, depth and motion vectors (shared textures), FSR writes the display resolution image into the output.
//
// Frame (render thread, RenderEvent_Fsr): D3D11 copies Unity's textures into the shared ones, the D3D12 queue copies
// them into FSR's own (private, so FSR's barriers never touch the simultaneous access shared textures), FSR dispatches,
// the result is copied back into the shared output and D3D11 copies it into Unity's.

#pragma once

#include <functional>
#include <string>

namespace Fsr
{
    // Log sink (Plugin.cpp's log), set once
    void SetLog(std::function<void(const std::string&)> log);

    // Render thread: one upscale with the latest textures and parameters
    void Render();

    // Render thread: everything released (context, textures, DLLs kept), before the D3D12 device goes
    void Release();
}
