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

set(SHADER_OUT "${CMAKE_CURRENT_BINARY_DIR}/shaders")
set(SHADER_HEADERS)
foreach(SHADER TestPattern ShadowRays WorldDebugRays Skinning)
    set(SRC "${CMAKE_CURRENT_SOURCE_DIR}/shaders/${SHADER}.hlsl")
    set(OUT "${SHADER_OUT}/${SHADER}.h")
    add_custom_command(OUTPUT "${OUT}"
        COMMAND ${CMAKE_COMMAND} -E make_directory "${SHADER_OUT}"
        COMMAND "${DXC}" -nologo -T cs_${SHADER_MODEL} -E main -O3 -I "${CMAKE_CURRENT_SOURCE_DIR}/shaders" -Fh "${OUT}" -Vn g_${SHADER}CS -Fo "${SHADER_OUT}/${SHADER}.cso" "${SRC}"
        DEPENDS "${SRC}" "${CMAKE_CURRENT_SOURCE_DIR}/shaders/AlphaTest.hlsli"
        COMMENT "dxc ${SHADER}.hlsl")
    list(APPEND SHADER_HEADERS "${OUT}")
    list(APPEND SHADER_BINARIES "${SHADER_OUT}/${SHADER}.cso")
endforeach()

add_library(KSPRaytracingNative SHARED
    src/Plugin.cpp
    src/Bridge/Bridge.cpp
    src/Bridge/Bridge.h
    ${SHADER_HEADERS}
)

target_include_directories(KSPRaytracingNative PRIVATE "${SHADER_OUT}")
target_compile_definitions(KSPRaytracingNative PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
target_compile_options(KSPRaytracingNative PRIVATE /W4 /permissive-)
# nvrhi_d3d12 brings DirectX-Headers (<directx/d3d12.h>) and DirectX-Guids
target_link_libraries(KSPRaytracingNative PRIVATE nvrhi nvrhi_d3d12 d3d11 dxgi)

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
        COMMAND ${CMAKE_COMMAND} -E copy_if_different "$<TARGET_FILE:KSPRaytracingNative>" "${KSP_DIR}/GameData/KSPRaytracing/PluginData"
    )
endif()
