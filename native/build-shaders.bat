@echo off
rem Compiles the native shaders and copies them to the dev install (KSPDir.props) and the modded install.
rem Works while KSP runs: then click "Reload native shaders" in the debug window.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-shaders.ps1" -Install "J:\Games\Steam\steamapps\common\Kerbal Space Program"
pause
