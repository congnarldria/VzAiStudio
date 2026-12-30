# 在 RTX 2080 Ti 實機重跑灰階兩段式比對與類別權重短訓練，並印出原生 DLL、LibTorch、裝置與訓練曲線。
# 用法（在倉庫根目錄）：
#   powershell -ExecutionPolicy Bypass -File scripts\verify_tests_2080ti.ps1
# 可選：
#   -Configuration Release
#   -SkipBuild
param(
    [string]$Configuration = "Release",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Write-Section([string]$title) {
    Write-Host ""
    Write-Host "======== $title ========"
}

function Show-NativeCandidate([string]$label, [string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    if (Test-Path $path) {
        $item = Get-Item $path
        Write-Host ("{0}: {1}  大小 {2} bytes  時間 {3}" -f $label, $item.FullName, $item.Length, $item.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"))
    } else {
        Write-Host ("{0}: 找不到 {1}" -f $label, $path)
    }
}

Write-Section "環境"
Write-Host ("電腦：{0}" -f $env:COMPUTERNAME)
Write-Host ("OS：{0}" -f [System.Environment]::OSVersion.VersionString)
Write-Host ("處理器數：{0}" -f $env:NUMBER_OF_PROCESSORS)
Write-Host ("VZ_LIBTORCH_DIR：{0}" -f $env:VZ_LIBTORCH_DIR)
$nvcuda = Join-Path $env:SystemRoot "System32\nvcuda.dll"
if (Test-Path $nvcuda) {
    Write-Host "nvcuda.dll：有（本機看得到 NVIDIA 驅動）"
} else {
    Write-Host "nvcuda.dll：沒有。CUDA 比對測試應標示略過並說明原因，不可以假裝通過。"
}

Write-Section "原生 DLL 候選"
Show-NativeCandidate "build\native-cpu\Release" (Join-Path $root "build\native-cpu\Release\VzAiStudio.Native.dll")
Show-NativeCandidate "D:\third_party\vz-native-build\Release" "D:\third_party\vz-native-build\Release\VzAiStudio.Native.dll"
Show-NativeCandidate "D:\third_party\vz-native-build\Debug" "D:\third_party\vz-native-build\Debug\VzAiStudio.Native.dll"
Show-NativeCandidate "App bin" (Join-Path $root "src\VzAiStudio.App\bin\$Configuration\net10.0-windows\VzAiStudio.Native.dll")

if (-not $SkipBuild) {
    Write-Section "建置 $Configuration"
    dotnet build (Join-Path $root "VzAiStudio.sln") -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw "方案建置失敗，結束碼 $LASTEXITCODE" }
    dotnet build (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj") -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw "ClassWeight.Tests 建置失敗，結束碼 $LASTEXITCODE" }
}

Write-Section "測試輸出目錄的原生 DLL"
$outs = @(
    (Join-Path $root "tests\VzAiStudio.HeadlessTests\bin\$Configuration\net10.0\VzAiStudio.Native.dll"),
    (Join-Path $root "tests\VzAiStudio.Tests\bin\$Configuration\net10.0-windows\VzAiStudio.Native.dll"),
    (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\bin\$Configuration\net10.0\VzAiStudio.Native.dll")
)
foreach ($dll in $outs) { Show-NativeCandidate "測試輸出" $dll }

$logger = "console;verbosity=detailed"
$failed = 0
$noBuild = @()
if ($SkipBuild) { $noBuild = @("--no-build") }

Write-Section "HeadlessTests 工作站與 SDK 比對（CPU 固定裝置）"
dotnet test (Join-Path $root "tests\VzAiStudio.HeadlessTests\VzAiStudio.HeadlessTests.csproj") -c $Configuration --nologo @noBuild --filter "FullyQualifiedName~WorkstationSdkParityTests.工作站與SDK結果一致&FullyQualifiedName!~CUDA" --logger $logger
if ($LASTEXITCODE -ne 0) { $failed++ }

Write-Section "HeadlessTests 工作站與 SDK 比對（CUDA；沒有 GPU 時應略過）"
dotnet test (Join-Path $root "tests\VzAiStudio.HeadlessTests\VzAiStudio.HeadlessTests.csproj") -c $Configuration --nologo --no-build --filter "FullyQualifiedName~工作站與SDK結果一致_CUDA" --logger $logger
if ($LASTEXITCODE -ne 0) { $failed++ }

Write-Section "VzAiStudio.Tests 類別權重短訓練"
dotnet test (Join-Path $root "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj") -c $Configuration --nologo --no-build --filter "FullyQualifiedName~ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted" --logger $logger
if ($LASTEXITCODE -ne 0) { $failed++ }

Write-Section "ClassWeight.Tests 類別權重短訓練"
dotnet test (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj") -c $Configuration --nologo --no-build --filter "FullyQualifiedName~ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted" --logger $logger
if ($LASTEXITCODE -ne 0) { $failed++ }

Write-Section "結果"
if ($failed -eq 0) {
    Write-Host "兩組測試都完成。請核對輸出裡的原生 DLL 路徑與大小、LibTorch 版本與後端、resolvedDevice、每個 epoch 的 loss。"
    exit 0
}

Write-Host ("有 {0} 組測試失敗。請用上面的診斷列定位：舊 DLL、CUDA LibTorch 的 CPU 後端、或 resolvedDevice 不是 cpu。" -f $failed)
exit 1
