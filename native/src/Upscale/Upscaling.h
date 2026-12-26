// Upscaling (FSR, ...) on the bridge's D3D12 device. Unity renders the 3D cameras at the render resolution, hands over
// the color, depth and motion vectors (shared textures), the upscaler writes the display resolution image into the
// output. This is the common part; what's specific to an upscaler is behind the Upscaler class (Upscaler.h).
//
// Frame (render thread, RenderEvent_Upscale): D3D11 copies Unity's textures into the shared ones, the D3D12 queue copies
// them into the upscale's own (private, so an SDK's barriers never touch the simultaneous access shared textures), the
// upscaler dispatches, the result is copied back into the shared output and D3D11 copies it into Unity's.

#pragma once

#include "RayReconstruction.h"

#include <functional>
#include <string>

namespace Upscaling
{
    // Log sink (Plugin.cpp's log), set once
    void SetLog(std::function<void(const std::string&)> log);

    // Where the ray traced views' textures come from (Plugin.cpp), set once
    void SetGuideSource(GuideSource source);

    // Whether this ray traced view's noise is left to the upscaler's ray reconstruction (KSPRT_SetRayReconstruction)
    bool RayReconstructs(int view);

    // Render thread: starts loading the upscaler of KSPRT_PrepareUpscaler, on a thread of its own; Render does nothing with
    // an upscaler until it's loaded
    void Prepare();

    // Render thread: one upscale with the latest textures and parameters
    void Render();

    // Render thread: everything released (contexts, textures, DLLs kept), before the D3D12 device goes
    void Release();
}
