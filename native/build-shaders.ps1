# Compiles the native shaders (native/shaders/*.hlsl) into .cso files and copies them into the repo's GameData, the KSP
# install of KSPDir.props, and any install given with -Install. Works while KSP runs: then click "Reload native shaders"
# in the debug window.
#
#   .\native\build-shaders.ps1
#   .\native\build-shaders.ps1 -Install "J:\Games\Steam\steamapps\common\Kerbal Space Program"

param([string[]]$Install = @())

$ErrorActionPreference = 'Stop'
$native = $PSScriptRoot
$cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source
if (-not $cmake) {
    $cmake = Get-ChildItem 'C:\Program Files*\Microsoft Visual Studio\*\*\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe' |
             Select-Object -First 1 -ExpandProperty FullName
}
if (-not $cmake) { throw 'cmake not found (install the Visual Studio C++ CMake tools)' }

& $cmake --build "$native\build" --config Release --target KSPRaytracingShaders
if ($LASTEXITCODE -ne 0) { throw 'Shader build failed' }

$built = Join-Path $native '..\GameData\KSPRaytracing\PluginData\Shaders'
foreach ($ksp in $Install) {
    $destination = Join-Path $ksp 'GameData\KSPRaytracing\PluginData\Shaders'
    New-Item -ItemType Directory -Force $destination | Out-Null
    Copy-Item "$built\*.cso" $destination -Force
    Write-Host "Copied to $destination"
}
Write-Host 'Done: click "Reload native shaders" in the debug window'
