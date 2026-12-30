# Build VzAiStudio.Native (CPU LibTorch) and the managed solution, then copy the
# single native DLL next to App / Tests / SdkSample outputs.
# Uses CMake directly so Windows PowerShell 5.1 does not need to parse UTF-8 scripts.
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Refresh-ProcessPath {
    $machine = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $user = [Environment]::GetEnvironmentVariable("Path", "User")
    $env:Path = "$machine;$user"
}

Refresh-ProcessPath
if ([string]::IsNullOrWhiteSpace($env:VZ_LIBTORCH_DIR)) {
    $machineTorch = [Environment]::GetEnvironmentVariable("VZ_LIBTORCH_DIR", "Machine")
    if (-not [string]::IsNullOrWhiteSpace($machineTorch)) {
        $env:VZ_LIBTORCH_DIR = $machineTorch
    } elseif (Test-Path "C:\third_party\libtorch-cpu\include") {
        $env:VZ_LIBTORCH_DIR = "C:\third_party\libtorch-cpu"
    }
}

if (-not [string]::IsNullOrWhiteSpace($env:VZ_LIBTORCH_DIR)) {
    $torchLib = Join-Path $env:VZ_LIBTORCH_DIR "lib"
    if ((Test-Path $torchLib) -and ($env:Path -notlike "*$torchLib*")) {
        $env:Path = "$torchLib;$env:Path"
    }
}

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) { throw "dotnet SDK is not on PATH. Run scripts\setup-windows.ps1 first." }

$cmake = Get-Command cmake -ErrorAction SilentlyContinue
if (-not $cmake) { throw "cmake is not on PATH." }

$buildDir = Join-Path $root "build\native-cpu"
$cmakeArgs = @(
    "-S", (Join-Path $root "src\VzAiStudio.Native"),
    "-B", $buildDir,
    "-G", "Visual Studio 17 2022",
    "-A", "x64",
    "-DVZ_WITH_LIBTORCH=ON"
)
if (-not [string]::IsNullOrWhiteSpace($env:VZ_LIBTORCH_DIR) -and (Test-Path (Join-Path $env:VZ_LIBTORCH_DIR "include"))) {
    $cmakeArgs += "-DVZ_LIBTORCH_DIR=$($env:VZ_LIBTORCH_DIR)"
    Write-Host "Configuring native DLL with LibTorch at $($env:VZ_LIBTORCH_DIR)"
} else {
    Write-Host "LibTorch not found; configuring honest stub (VZ_WITH_LIBTORCH=OFF)."
    $cmakeArgs = @(
        "-S", (Join-Path $root "src\VzAiStudio.Native"),
        "-B", $buildDir,
        "-G", "Visual Studio 17 2022",
        "-A", "x64",
        "-DVZ_WITH_LIBTORCH=OFF"
    )
}

& cmake @cmakeArgs
if ($LASTEXITCODE -ne 0) { throw "CMake configure failed." }
& cmake --build $buildDir --config Release
if ($LASTEXITCODE -ne 0) { throw "Native DLL build failed." }

$nativeDll = Join-Path $buildDir "Release\VzAiStudio.Native.dll"
if (-not (Test-Path $nativeDll)) {
    $nativeDll = Join-Path $buildDir "VzAiStudio.Native.dll"
}
if (-not (Test-Path $nativeDll)) { throw "VzAiStudio.Native.dll was not produced." }

Write-Host "Restoring and building VzAiStudio.sln ($Configuration)"
& dotnet restore (Join-Path $root "VzAiStudio.sln")
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed." }
& dotnet build (Join-Path $root "VzAiStudio.sln") -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

$copyTargets = @(
    "src\VzAiStudio.App\bin\$Configuration\net10.0-windows",
    "tests\VzAiStudio.Tests\bin\$Configuration\net10.0",
    "samples\VzAiStudio.SdkSample\bin\$Configuration\net10.0",
    "src\VzAiStudio.Runtime\bin\$Configuration\net10.0",
    "src\VzAiStudio.Runtime\bin\$Configuration\net472"
)
foreach ($rel in $copyTargets) {
    $destDir = Join-Path $root $rel
    if (Test-Path $destDir) {
        Copy-Item -Force $nativeDll (Join-Path $destDir "VzAiStudio.Native.dll")
        Write-Host "Copied native DLL to $rel"
    }
}

Write-Host "Windows build complete. Native DLL: $nativeDll"
