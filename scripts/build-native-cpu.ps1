# 在無顯卡或無 NVIDIA 驅動的 Windows 環境建置／檢查 VzAiStudio.Native.dll。
# 只產出單一原生 DLL，不啟用 CUDA 語言，不編譯 .cu。
param(
    [string]$LibTorchDir = $env:VZ_LIBTORCH_DIR,
    [string]$BuildDir = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($BuildDir)) {
    $BuildDir = Join-Path $root "build\native-cpu"
}

Write-Host "VzAiStudio 第 14 階段：CPU-only 原生建置檢查"
Write-Host "CPU 是一等公民。沒有顯卡也要能跑。"

$nvcuda = Join-Path $env:SystemRoot "System32\nvcuda.dll"
if (Test-Path $nvcuda) {
    Write-Host "已找到 nvcuda.dll。本腳本仍可用 CPU-only LibTorch 建置。"
} else {
    Write-Host "未偵測到 nvcuda.dll（沒有 NVIDIA 驅動）。請使用 CPU-only LibTorch，裝置模式選 Auto 或 CPU。"
}

if ([string]::IsNullOrWhiteSpace($LibTorchDir)) {
    if (Test-Path "D:\third_party\libtorch-cpu\include") {
        $LibTorchDir = "D:\third_party\libtorch-cpu"
    } elseif (Test-Path "D:\third_party\libtorch\include") {
        $LibTorchDir = "D:\third_party\libtorch"
        Write-Host "警告：目前指向的 LibTorch 可能是 CUDA 版。無顯卡電腦建議改用 CPU-only 套件。"
    }
}

$cmakeArgs = @(
    "-S", (Join-Path $root "src\VzAiStudio.Native"),
    "-B", $BuildDir,
    "-DVZ_WITH_LIBTORCH=ON"
)
if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) {
    $cmakeArgs += "-DVZ_LIBTORCH_DIR=$LibTorchDir"
    $cudaLib = Join-Path $LibTorchDir "lib\torch_cuda.lib"
    if (Test-Path $cudaLib) {
        Write-Host "此 LibTorch 含 torch_cuda.lib。MSVC 會 delay-load torch_cuda.dll；這是延遲載入，不是錯誤。"
        Write-Host "無顯卡部署仍建議改用 CPU-only LibTorch，避免啟動期解析 CUDA 相依 DLL。"
    } else {
        Write-Host "未找到 torch_cuda.lib，將以 CPU-only 路徑建置。"
    }
} else {
    Write-Host "找不到 LibTorch。將建置誠實 stub（hasLibTorch=false），訓練／推理會失敗，不會假裝成功。"
    $cmakeArgs = @(
        "-S", (Join-Path $root "src\VzAiStudio.Native"),
        "-B", $BuildDir,
        "-DVZ_WITH_LIBTORCH=OFF"
    )
}

cmake @cmakeArgs
if ($LASTEXITCODE -ne 0) { throw "CMake 設定失敗。" }
cmake --build $BuildDir --config Release
if ($LASTEXITCODE -ne 0) { throw "原生 DLL 建置失敗。" }

Write-Host "完成。請確認輸出只有 VzAiStudio.Native.dll，沒有第二顆原生 DLL。"
