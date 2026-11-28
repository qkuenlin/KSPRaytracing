cmake_minimum_required(VERSION 3.20)
project(KSPRaytracingNative LANGUAGES CXX)

# Native D3D12 side of KSPRaytracing: a D3D12 device next to Unity's D3D11 device (see docs/D3D12Interop.md)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>") # static CRT, no redistributable needed

add_library(KSPRaytracingNative SHARED
    src/Plugin.cpp
)

target_compile_definitions(KSPRaytracingNative PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
target_compile_options(KSPRaytracingNative PRIVATE /W4 /permissive-)
target_link_libraries(KSPRaytracingNative PRIVATE d3d11 d3d12 dxgi dxguid)

# Copy into the repo's GameData and, if KSPDir.props exists, into the KSP install.
# PluginData, not Plugins: KSP tries to load every .dll elsewhere in GameData as a C# assembly, which fails on a native
# DLL and breaks the game database loading.
set(REPO_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/..")
set(REPO_PLUGINS "${REPO_ROOT}/GameData/KSPRaytracing/PluginData")

if(EXISTS "${REPO_ROOT}/KSPDir.props")
    file(READ "${REPO_ROOT}/KSPDir.props" KSP_PROPS)
    string(REGEX MATCH "<KSPDir>([^<]*)</KSPDir>" _ "${KSP_PROPS}")
    set(KSP_DIR "${CMAKE_MATCH_1}")
endif()

add_custom_command(TARGET KSPRaytracingNative POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${REPO_PLUGINS}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:KSPRaytracingNative>" "${REPO_PLUGINS}"
)

if(KSP_DIR)
    add_custom_command(TARGET KSPRaytracingNative POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E make_directory "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:KSPRaytracingNative>" "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
    )
endif()
