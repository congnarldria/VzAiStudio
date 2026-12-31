# 在 repo 以外建立缺陷圖生成的 Python 3.12 虛擬環境。
# 預設根目錄 D:\Models\DefectSynth，可用環境變數 VZ_DEFECT_SYNTH_ROOT 覆寫。
param(
    [string]$Root = "",
    [switch]$Cpu
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($Root)) {
    if (-not [string]::IsNullOrWhiteSpace($env:VZ_DEFECT_SYNTH_ROOT)) {
        $Root = $env:VZ_DEFECT_SYNTH_ROOT
    } else {
        $Root = "D:\Models\DefectSynth"
    }
}

Write-Host "外部根目錄：$Root"
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$venv = Join-Path $Root "venv"
$py = Get-Command py -ErrorAction SilentlyContinue
if ($py) {
    & py -3.12 -m venv $venv
} else {
    & python -m venv $venv
}
if ($LASTEXITCODE -ne 0) { throw "建立 venv 失敗。請確認已安裝 Python 3.12。" }

$python = Join-Path $venv "Scripts\python.exe"
& $python -m pip install --upgrade pip
if ($LASTEXITCODE -ne 0) { throw "升級 pip 失敗。" }

# 有顯卡時用 CUDA 11.8 輪子（RTX 2080 Ti 不支援 BF16）。雲端無 GPU 或指定 -Cpu 時改裝 CPU 輪子。
if ($Cpu -or -not (Get-Command nvidia-smi -ErrorAction SilentlyContinue)) {
    Write-Host "安裝 CPU 版 PyTorch。"
    & $python -m pip install torch==2.5.1 torchvision==0.20.1 --index-url https://download.pytorch.org/whl/cpu
    if ($LASTEXITCODE -ne 0) { throw "安裝 CPU 版 PyTorch 失敗。" }
} else {
    & $python -m pip install torch==2.5.1 torchvision==0.20.1 --index-url https://download.pytorch.org/whl/cu118
    if ($LASTEXITCODE -ne 0) { throw "安裝 CUDA 版 PyTorch 失敗。" }
}

$req = Join-Path $PSScriptRoot "requirements.txt"
& $python -m pip install -r $req
if ($LASTEXITCODE -ne 0) { throw "安裝 diffusers／peft 失敗。" }

Write-Host "完成。Python：$python"
