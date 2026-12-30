cmake_minimum_required(VERSION 3.20)
project(KSPRaytracingNative LANGUAGES CXX)

# Native D3D12 side of KSPRaytracing: a D3D12 device next to Unity's D3D11 device (see docs/D3D12Interop.md),
# with NVRHI on top for the D3D12 boilerplate (command lists, barriers, descriptors, acceleration structures).

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# Static CRT for us and NVRHI: no Visual C++ redistributable needed by players
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

# NVRHI: D3D12 backend only (fetches Microsoft's DirectX-Headers at configure time)
set(NVRHI_WITH_DX12 ON CACHE BOOL "" FORCE)
set(NVRHI_WITH_VULKAN OFF CACHE BOOL "" FORCE)
set(NVRHI_WITH_VALIDATION OFF CACHE BOOL "" FORCE)
set(NVRHI_WITH_RTXMU OFF CACHE BOOL "" FORCE)
set(NVRHI_INSTALL OFF CACHE BOOL "" FORCE)
set(NVRHI_BUILD_SHARED OFF CACHE BOOL "" FORCE)
add_subdirectory(external/nvrhi EXCLUDE_FROM_ALL)

# Shaders: compiled with dxc into headers embedded in the DLL
set(SHADER_MODEL 6_5) # inline RayQuery
# Windows SDK dxc (newest SDK first)
file(GLOB SDK_DXC_DIRS LIST_DIRECTORIES true "C:/Program Files (x86)/Windows Kits/10/bin/10.*/x64")
list(SORT SDK_DXC_DIRS COMPARE NATURAL ORDER DESCENDING)
find_program(DXC dxc HINTS ${SDK_DXC_DIRS} REQUIRED)
message(STATUS "dxc: ${DXC}")

# NRD (NVIDIA Real-time Denoisers, SIGMA for the shadows) on NRI, its render interface: static libraries, D3D12 only.
# NRD and NRI download small dependencies at configure time (ShaderMake, MathLib, D3D12MemoryAllocator).
set(NRI_STATIC_LIBRARY ON CACHE BOOL "" FORCE)
foreach(OPTION NRI_ENABLE_D3D11_SUPPORT NRI_ENABLE_VK_SUPPORT NRI_ENABLE_NONE_SUPPORT NRI_ENABLE_VALIDATION_SUPPORT
               NRI_ENABLE_NVTX_SUPPORT NRI_ENABLE_AMDAGS NRI_ENABLE_NVAPI NRI_ENABLE_AGILITY_SDK_SUPPORT NRI_ENABLE_WGPU_SUPPORT
               NRI_ENABLE_IMGUI_EXTENSION)
    set(${OPTION} OFF CACHE BOOL "" FORCE)
endforeach()
set(NRI_ENABLE_D3D12_SUPPORT ON CACHE BOOL "" FORCE)
add_subdirectory(external/NRI EXCLUDE_FROM_ALL)
# Windows SDK 10.0.26100 has the opacity micromap structs but not this constant, which NRI checks before defining its
# own placeholder structs (redefinition otherwise). Same value as NRI's.
target_compile_definitions(NRI_D3D12 PRIVATE D3D12_RAYTRACING_OPACITY_MICROMAP_ARRAY_BYTE_ALIGNMENT=128)

set(NRD_STATIC_LIBRARY ON CACHE BOOL "" FORCE)
set(NRD_NRI OFF CACHE BOOL "" FORCE) # NRI above
set(NRD_EMBEDS_DXIL_SHADERS ON CACHE BOOL "" FORCE)
set(NRD_EMBEDS_SPIRV_SHADERS OFF CACHE BOOL "" FORCE)
set(NRD_EMBEDS_DXBC_SHADERS OFF CACHE BOOL "" FORCE)
set(SHADERMAKE_DXC_PATH "${DXC}" CACHE FILEPATH "" FORCE)
add_subdirectory(external/NRD EXCLUDE_FROM_ALL)

set(SHADER_OUT "${CMAKE_CURRENT_BINARY_DIR}/shaders")
set(SHADER_HEADERS)
file(GLOB SHADER_INCLUDES CONFIGURE_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/shaders/*.hlsli")
# Each entry: the compiled shader's name (its .cso and g_<name>CS), its source, its defines (comma separated, none: -)
set(SHADERS
    "ShadowRays:ShadowRays:-" "WorldDebugRays:WorldDebugRays:-" "Skinning:Skinning:-"
    "Guides:Guides:-" "SigmaResolve:SigmaResolve:-" "GIDownsample:GIDownsample:-" "GIUpsample:GIUpsample:-"
    "NrdValidation:NrdValidation:-"
    "RayReconstructionInputs:RayReconstructionInputs:-" "RayReconstructionOutput:RayReconstructionOutput:-"
    "UpscaleToLinear:UpscaleToLinear:-" "UpscaleUncovered:UpscaleUncovered:-"
    "UpscaleInputsView:UpscaleInputsView:-" "HighlightGlow:HighlightGlow:-"
    # The RTGI (DIFFUSE) and the RT reflections (SPECULAR), with their GI debug views (DEBUG)
    "IndirectRaysDiffuse:IndirectRays:DIFFUSE" "IndirectRaysDiffuseDebug:IndirectRays:DIFFUSE,DEBUG=1"
    "IndirectRaysSpecular:IndirectRays:SPECULAR" "IndirectRaysSpecularDebug:IndirectRays:SPECULAR,DEBUG=1"
    "IndirectRaysMirror:IndirectRays:MIRROR" # glass mirror reflections
    # The same rays split in two dispatches (the trace, then the lighting of its hits), RaytracingCamera.SplitIndirect
    "IndirectTraceDiffuse:IndirectRays:DIFFUSE,PASS_TRACE=1" "IndirectShadeDiffuse:IndirectRays:DIFFUSE,PASS_SHADE=1"
    "IndirectTraceSpecular:IndirectRays:SPECULAR,PASS_TRACE=1" "IndirectShadeSpecular:IndirectRays:SPECULAR,PASS_SHADE=1"
    # The screen space trace before them (queues the rays it can't settle) and the trace pass's indirect arguments
    "IndirectScreenDiffuse:IndirectRays:DIFFUSE,PASS_SCREEN=1" "IndirectScreenSpecular:IndirectRays:SPECULAR,PASS_SCREEN=1"
    "IndirectArgs:IndirectRays:DIFFUSE,PASS_ARGS=1"
    "GIResolveDiffuse:GIResolve:DIFFUSE" "GIResolveSpecular:GIResolve:SPECULAR")
foreach(ENTRY ${SHADERS})
    string(REPLACE ":" ";" PARTS "${ENTRY}")
    list(GET PARTS 0 SHADER)
    list(GET PARTS 1 SOURCE)
    list(GET PARTS 2 DEFINES)
    set(DEFINE_ARGS)
    if(NOT DEFINES STREQUAL "-")
        string(REPLACE "," ";" DEFINES "${DEFINES}")
        foreach(DEFINE ${DEFINES})
            list(APPEND DEFINE_ARGS -D "${DEFINE}")
        endforeach()
    endif()
    set(SRC "${CMAKE_CURRENT_SOURCE_DIR}/shaders/${SOURCE}.hlsl")
    set(OUT "${SHADER_OUT}/${SHADER}.h")
    add_custom_command(OUTPUT "${OUT}"
        COMMAND ${CMAKE_COMMAND} -E make_directory "${SHADER_OUT}"
        COMMAND "${DXC}" -nologo -T cs_${SHADER_MODEL} -E main -O3 ${DEFINE_ARGS} -I "${CMAKE_CURRENT_SOURCE_DIR}/shaders" -I "${CMAKE_CURRENT_SOURCE_DIR}/external/NRD/Shaders" -Fh "${OUT}" -Vn g_${SHADER}CS -Fo "${SHADER_OUT}/${SHADER}.cso" "${SRC}"
        DEPENDS "${SRC}" ${SHADER_INCLUDES} "${CMAKE_CURRENT_SOURCE_DIR}/external/NRD/Shaders/NRD.hlsli"
        COMMENT "dxc ${SHADER}.hlsl (${SOURCE}.hlsl)")
    list(APPEND SHADER_HEADERS "${OUT}")
    list(APPEND SHADER_BINARIES "${SHADER_OUT}/${SHADER}.cso")
endforeach()

# The D3D11 shaders (OceanSurface.cpp, on Unity's device): fxc, dxc doesn't make their bytecode. Not among the .cso files
find_program(FXC fxc HINTS ${SDK_DXC_DIRS} REQUIRED)
foreach(SHADER OceanSurface OceanShade)
    add_custom_command(OUTPUT "${SHADER_OUT}/${SHADER}_cs.h"
        COMMAND ${CMAKE_COMMAND} -E make_directory "${SHADER_OUT}"
        COMMAND "${FXC}" /nologo /T cs_5_0 /E main /O3 /Vn g_${SHADER}CS /Fh "${SHADER_OUT}/${SHADER}_cs.h" "${CMAKE_CURRENT_SOURCE_DIR}/shaders/${SHADER}.hlsl"
        DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/shaders/${SHADER}.hlsl"
        COMMENT "fxc ${SHADER}.hlsl")
endforeach()

add_library(KSPRaytracingNative SHARED
    "${SHADER_OUT}/OceanSurface_cs.h"
    "${SHADER_OUT}/OceanShade_cs.h"
    src/OceanSurface.cpp
    src/OceanSurface.h
    src/Plugin.cpp
    src/Bridge/Bridge.cpp
    src/Bridge/Bridge.h
    src/BlueNoise.cpp
    src/BlueNoise.h
    src/Denoiser/Denoiser.cpp
    src/Denoiser/Denoiser.h
    src/Upscale/Upscaling.cpp
    src/Upscale/Upscaling.h
    src/Upscale/Upscaler.cpp
    src/Upscale/Upscaler.h
    src/Upscale/RayReconstruction.cpp
    src/Upscale/RayReconstruction.h
    src/Upscale/InputsView.cpp
    src/Upscale/InputsView.h
    src/Upscale/UncoveredMotion.cpp
    src/Upscale/UncoveredMotion.h
    src/Upscale/ComputePass.h
    src/Upscale/FsrUpscaler.cpp
    src/Upscale/DlssUpscaler.cpp
    src/Upscale/XessUpscaler.cpp
    ${SHADER_HEADERS}
)

target_include_directories(KSPRaytracingNative PRIVATE "${SHADER_OUT}")
target_compile_definitions(KSPRaytracingNative PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
target_compile_options(KSPRaytracingNative PRIVATE /W4 /permissive-)
# nvrhi_d3d12 brings DirectX-Headers (<directx/d3d12.h>) and DirectX-Guids
target_link_libraries(KSPRaytracingNative PRIVATE nvrhi nvrhi_d3d12 d3d11 dxgi NRD NRDIntegration NRI)
add_dependencies(KSPRaytracingNative NRDShaders)
# Map file (build dir only): function addresses for symbolizing crash dumps of release builds
target_link_options(KSPRaytracingNative PRIVATE "/MAP:$<TARGET_FILE_DIR:KSPRaytracingNative>/KSPRaytracingNative.map")

# Copy into the repo's GameData and, if KSPDir.props exists, into the KSP install.
# PluginData, not Plugins: KSP tries to load every .dll elsewhere in GameData as a C# assembly, which fails on a native
# DLL and breaks the game database loading.
set(REPO_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/..")
set(REPO_PLUGINS "${REPO_ROOT}/GameData/KSPRaytracing/PluginData")

option(KSP_DEPLOY "Copy the build into the KSP install of KSPDir.props" ON)
if(KSP_DEPLOY AND EXISTS "${REPO_ROOT}/KSPDir.props")
    file(READ "${REPO_ROOT}/KSPDir.props" KSP_PROPS)
    string(REGEX MATCH "<KSPDir>([^<]*)</KSPDir>" _ "${KSP_PROPS}")
    set(KSP_DIR "${CMAKE_MATCH_1}")
endif()

# AMD's signed FidelityFX DLLs (FSR), loaded at run time from PluginData next to the plugin (FsrUpscaler.cpp)
set(FFX_DLLS
    "${CMAKE_CURRENT_SOURCE_DIR}/external/FidelityFX/signedbin/amd_fidelityfx_loader_dx12.dll"
    "${CMAKE_CURRENT_SOURCE_DIR}/external/FidelityFX/signedbin/amd_fidelityfx_upscaler_dx12.dll")

# NVIDIA's signed Streamline and DLSS DLLs (not in the repository, see the README), loaded the same way
# (DlssUpscaler.cpp). Optional: without them the build has no DLSS, without the last two no Ray Reconstruction
set(SL_DLLS)
foreach(DLL sl.interposer sl.common sl.dlss nvngx_dlss sl.dlss_d nvngx_dlssd)
    if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/external/Streamline/bin/${DLL}.dll")
        list(APPEND SL_DLLS "${CMAKE_CURRENT_SOURCE_DIR}/external/Streamline/bin/${DLL}.dll")
    else()
        message(STATUS "${DLL}.dll not in external/Streamline/bin: no DLSS or Ray Reconstruction")
    endif()
endforeach()

# Intel's signed XeSS DLL (not in the repository either), loaded the same way (XessUpscaler.cpp). Optional too
set(XESS_DLL "${CMAKE_CURRENT_SOURCE_DIR}/external/XeSS/bin/libxess.dll")
if(NOT EXISTS "${XESS_DLL}")
    message(STATUS "libxess.dll not in external/XeSS/bin: no XeSS")
    set(XESS_DLL)
endif()

add_custom_command(TARGET KSPRaytracingNative POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${REPO_PLUGINS}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:KSPRaytracingNative>" "${REPO_PLUGINS}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different ${FFX_DLLS} ${SL_DLLS} ${XESS_DLL} "${REPO_PLUGINS}"
)

# Shaders also as .cso files in PluginData/Shaders: the plugin prefers them over its embedded copy, and reloads them
# from the debug window ("Reload native shaders"). The KSPRaytracingShaders target compiles and copies only them, so it
# works while KSP runs (the DLL is locked then).
set(SHADER_DESTINATIONS "${REPO_PLUGINS}/Shaders")
if(KSP_DIR)
    list(APPEND SHADER_DESTINATIONS "${KSP_DIR}/GameData/KSPRaytracing/PluginData/Shaders")
endif()
set(SHADER_COPY_COMMANDS)
foreach(DESTINATION ${SHADER_DESTINATIONS})
    list(APPEND SHADER_COPY_COMMANDS
        COMMAND ${CMAKE_COMMAND} -E make_directory "${DESTINATION}"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different ${SHADER_BINARIES} "${DESTINATION}")
endforeach()
add_custom_target(KSPRaytracingShaders ALL ${SHADER_COPY_COMMANDS} DEPENDS ${SHADER_HEADERS} COMMENT "Copying shader binaries")

if(KSP_DIR)
    add_custom_command(TARGET KSPRaytracingNative POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E make_directory "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different ${FFX_DLLS} ${SL_DLLS} ${XESS_DLL} "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:KSPRaytracingNative>" "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
    )
endif()
