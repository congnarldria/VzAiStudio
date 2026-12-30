# Idempotent Windows toolchain setup for VzAiStudio cloud / CI machines.
# Installs .NET 10 SDK, VS 2022 Build Tools (MSVC + Windows SDK), .NET Framework 4.8.1
# Developer Pack (for net472 Runtime), and CPU LibTorch 2.9.1.
# Does not change product target frameworks. CPU LibTorch is intentional: this VM has no NVIDIA GPU.
param(
    [string]$LogPath = "",
    [switch]$SkipElevate
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$DotNetSdkVersion = "10.0.405"
$DotNetSdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.exe"
$DotNetSdkSha512 = "ec357d38b3fdc215d7742902d40253b4927384c765abe0e3e066d42e0641b7bd7aa05f0b76bf1e8887e7fcb2d8796abea447c87d245c7b801262f4a354af8be3"
$VsBuildToolsVersion = "17.14.47"
$NetFxDevPackVersion = "4.8.1"
$LibTorchVersion = "2.9.1"
$LibTorchUrl = "https://download.pytorch.org/libtorch/cpu/libtorch-win-shared-with-deps-2.9.1%2Bcpu.zip"
$LibTorchRoot = "C:\third_party\libtorch-cpu"
$WorkDir = "C:\third_party\setup-cache"

function Write-SetupLog {
    param([string]$Message)
    $line = "[{0}] {1}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $Message
    Write-Host $line
    if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
        Add-Content -Path $LogPath -Value $line -Encoding UTF8
    }
}

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Invoke-Download {
    param(
        [string]$Url,
        [string]$OutFile
    )
    Write-SetupLog "Downloading $Url"
    $tmp = "$OutFile.partial"
    if (Test-Path $tmp) { Remove-Item -Force $tmp }
    & curl.exe -L --fail --retry 4 --retry-delay 4 --retry-all-errors -o $tmp $Url
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $Url (exit $LASTEXITCODE)" }
    Move-Item -Force $tmp $OutFile
}

function Assert-Sha512 {
    param(
        [string]$Path,
        [string]$Expected
    )
    $actual = (Get-FileHash -Path $Path -Algorithm SHA512).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        throw "SHA512 mismatch for $Path. Expected $Expected got $actual"
    }
}

function Get-MachinePath {
    return [Environment]::GetEnvironmentVariable("Path", "Machine")
}

function Add-MachinePathEntry {
    param([string]$Entry)
    if ([string]::IsNullOrWhiteSpace($Entry)) { return }
    $current = Get-MachinePath
    $parts = @()
    if (-not [string]::IsNullOrWhiteSpace($current)) {
        $parts = $current.Split(";", [System.StringSplitOptions]::RemoveEmptyEntries)
    }
    $exists = $false
    foreach ($part in $parts) {
        if ([string]::Equals($part.TrimEnd("\"), $Entry.TrimEnd("\"), [System.StringComparison]::OrdinalIgnoreCase)) {
            $exists = $true
            break
        }
    }
    if (-not $exists) {
        $newPath = if ([string]::IsNullOrWhiteSpace($current)) { $Entry } else { "$current;$Entry" }
        [Environment]::SetEnvironmentVariable("Path", $newPath, "Machine")
        Write-SetupLog "Added machine PATH entry: $Entry"
    }
}

function Refresh-ProcessPath {
    $machine = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $user = [Environment]::GetEnvironmentVariable("Path", "User")
    $env:Path = "$machine;$user"
}

function Test-DotNetSdk {
    Refresh-ProcessPath
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { return $false }
    $sdks = & dotnet --list-sdks
    foreach ($line in $sdks) {
        if ($line -like "$DotNetSdkVersion *") { return $true }
    }
    return $false
}

function Test-VsCppTools {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) { return $false }
    $installPath = & $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    return -not [string]::IsNullOrWhiteSpace($installPath)
}

function Test-NetFx472Pack {
    $ref = Join-Path ${env:ProgramFiles(x86)} "Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2\mscorlib.dll"
    if (Test-Path $ref) { return $true }
    $ref48 = Join-Path ${env:ProgramFiles(x86)} "Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\mscorlib.dll"
    return (Test-Path $ref48)
}

function Test-LibTorchCpu {
    $header = Join-Path $LibTorchRoot "include\torch\csrc\api\include\torch\torch.h"
    $torchLib = Join-Path $LibTorchRoot "lib\torch.lib"
    $cpuLib = Join-Path $LibTorchRoot "lib\torch_cpu.lib"
    $c10 = Join-Path $LibTorchRoot "lib\c10.lib"
    return (Test-Path $header) -and (Test-Path $torchLib) -and (Test-Path $cpuLib) -and (Test-Path $c10)
}

if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
    $logDir = Split-Path -Parent $LogPath
    if (-not [string]::IsNullOrWhiteSpace($logDir) -and -not (Test-Path $logDir)) {
        New-Item -ItemType Directory -Path $logDir | Out-Null
    }
    if (Test-Path $LogPath) { Remove-Item -Force $LogPath }
}

if (-not (Test-IsAdministrator)) {
    if ($SkipElevate) {
        throw "Administrator rights are required to install machine-wide toolchains."
    }
    Write-SetupLog "Not elevated; relaunching with RunAs."
    $argList = @(
        "-NoProfile",
        "-ExecutionPolicy", "Bypass",
        "-File", $PSCommandPath,
        "-SkipElevate"
    )
    if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
        $argList += @("-LogPath", $LogPath)
    }
    $proc = Start-Process -FilePath "powershell.exe" -Verb RunAs -Wait -PassThru -ArgumentList $argList
    if ($null -eq $proc) { throw "Elevation failed to start." }
    if ($proc.ExitCode -ne 0) { throw "Elevated setup failed with exit code $($proc.ExitCode)." }
    if (-not [string]::IsNullOrWhiteSpace($LogPath) -and (Test-Path $LogPath)) {
        Get-Content -Path $LogPath | ForEach-Object { Write-Host $_ }
    }
    exit 0
}

Write-SetupLog "VzAiStudio Windows setup starting."
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
New-Item -ItemType Directory -Force -Path "C:\third_party" | Out-Null

# --- .NET 10 SDK ---
if (Test-DotNetSdk) {
    Write-SetupLog ".NET SDK $DotNetSdkVersion already installed."
} else {
    $sdkInstaller = Join-Path $WorkDir "dotnet-sdk-$DotNetSdkVersion-win-x64.exe"
    if (-not (Test-Path $sdkInstaller)) {
        Invoke-Download -Url $DotNetSdkUrl -OutFile $sdkInstaller
    }
    Assert-Sha512 -Path $sdkInstaller -Expected $DotNetSdkSha512
    Write-SetupLog "Installing .NET SDK $DotNetSdkVersion"
    $sdk = Start-Process -FilePath $sdkInstaller -ArgumentList @("/install", "/quiet", "/norestart") -Wait -PassThru
    if ($sdk.ExitCode -ne 0 -and $sdk.ExitCode -ne 3010) {
        throw ".NET SDK installer failed with exit code $($sdk.ExitCode)."
    }
    Refresh-ProcessPath
    if (-not (Test-DotNetSdk)) { throw ".NET SDK $DotNetSdkVersion was not found after install." }
}

# --- Visual Studio 2022 Build Tools (MSVC, Windows SDK, CMake tools) ---
if (Test-VsCppTools) {
    Write-SetupLog "Visual Studio C++ tools already installed."
} else {
    Write-SetupLog "Installing Visual Studio 2022 Build Tools $VsBuildToolsVersion"
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if (-not $winget) { throw "winget is required to install Visual Studio Build Tools." }
    $override = "--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended --add Microsoft.VisualStudio.Component.VC.CMake.Project --add Microsoft.Net.Component.4.7.2.TargetingPack --add Microsoft.Net.Component.4.8.TargetingPack"
    & winget install --id Microsoft.VisualStudio.2022.BuildTools --exact --version $VsBuildToolsVersion --accept-package-agreements --accept-source-agreements --disable-interactivity --override $override
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010 -and $LASTEXITCODE -ne -1978335189) {
        # -1978335189 = 0x8A15002B already installed
        throw "winget Visual Studio Build Tools failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-VsCppTools)) { throw "MSVC x64 tools were not found after Visual Studio Build Tools install." }
}

# --- .NET Framework 4.8.1 Developer Pack (net472 Runtime target) ---
if (Test-NetFx472Pack) {
    Write-SetupLog ".NET Framework targeting pack already present."
} else {
    Write-SetupLog "Installing .NET Framework Developer Pack $NetFxDevPackVersion"
    & winget install --id Microsoft.DotNet.Framework.DeveloperPack_4 --exact --version $NetFxDevPackVersion --accept-package-agreements --accept-source-agreements --disable-interactivity
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010 -and $LASTEXITCODE -ne -1978335189) {
        throw "winget .NET Framework Developer Pack failed with exit code $LASTEXITCODE."
    }
}

# --- CPU LibTorch 2.9.1 ---
if (Test-LibTorchCpu) {
    Write-SetupLog "CPU LibTorch already present at $LibTorchRoot"
} else {
    $zipPath = Join-Path $WorkDir "libtorch-win-shared-with-deps-$LibTorchVersion-cpu.zip"
    if (-not (Test-Path $zipPath)) {
        Invoke-Download -Url $LibTorchUrl -OutFile $zipPath
    }
    $extractRoot = "C:\third_party\libtorch-cpu-extract"
    if (Test-Path $extractRoot) { Remove-Item -Recurse -Force $extractRoot }
    New-Item -ItemType Directory -Force -Path $extractRoot | Out-Null
    Write-SetupLog "Extracting LibTorch"
    & tar.exe -xf $zipPath -C $extractRoot
    if ($LASTEXITCODE -ne 0) { throw "LibTorch extract failed with exit code $LASTEXITCODE." }
    $extracted = Join-Path $extractRoot "libtorch"
    if (-not (Test-Path $extracted)) { throw "LibTorch extract did not produce a libtorch folder." }
    if (Test-Path $LibTorchRoot) { Remove-Item -Recurse -Force $LibTorchRoot }
    Move-Item -Path $extracted -Destination $LibTorchRoot
    Remove-Item -Recurse -Force $extractRoot
    if (-not (Test-LibTorchCpu)) { throw "CPU LibTorch files missing after extract." }
}

# --- Machine environment ---
[Environment]::SetEnvironmentVariable("VZ_LIBTORCH_DIR", $LibTorchRoot, "Machine")
$env:VZ_LIBTORCH_DIR = $LibTorchRoot
Add-MachinePathEntry "C:\Program Files\dotnet"
Add-MachinePathEntry (Join-Path $LibTorchRoot "lib")
$cmakeBin = "C:\Program Files\CMake\bin"
if (Test-Path (Join-Path $cmakeBin "cmake.exe")) {
    Add-MachinePathEntry $cmakeBin
}
Refresh-ProcessPath

Write-SetupLog "dotnet: $((Get-Command dotnet).Source)"
& dotnet --list-sdks
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    & $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
}
Write-SetupLog "VZ_LIBTORCH_DIR=$LibTorchRoot"
Write-SetupLog "VzAiStudio Windows setup finished."
exit 0
