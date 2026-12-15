# TickKart 原生插件构建（Windows x64）：MSVC 编译 simcore.dll 并复制到 Unity 插件目录
# 用法：powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1
$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$BuildDir = Join-Path $PSScriptRoot "build"
$OutDir = Join-Path $Root "TickKart\Assets\Plugins\SimCore"

# 优先用 VS 2022 自带 cmake，找不到再退回 PATH 里的 cmake
$Cmake = "C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
if (-not (Test-Path $Cmake)) {
    $Cmd = Get-Command cmake -ErrorAction SilentlyContinue
    if (-not $Cmd) { throw "cmake not found (need Visual Studio 2022 + CMake)" }
    $Cmake = $Cmd.Source
}

& $Cmake -G "Visual Studio 17 2022" -A x64 -S $PSScriptRoot -B $BuildDir
if ($LASTEXITCODE -ne 0) { throw "cmake configure failed (exit $LASTEXITCODE)" }

& $Cmake --build $BuildDir --config Release
if ($LASTEXITCODE -ne 0) { throw "cmake build failed (exit $LASTEXITCODE)" }

$Dll = Join-Path $BuildDir "Release\simcore.dll"
if (-not (Test-Path $Dll)) { throw "simcore.dll not produced: $Dll" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Copy-Item $Dll (Join-Path $OutDir "simcore.dll") -Force
Write-Host "SIMCORE_DLL_OK -> $OutDir\simcore.dll"
