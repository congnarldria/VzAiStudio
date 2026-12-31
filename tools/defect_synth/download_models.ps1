# 下載 Stable Diffusion 1.5 inpainting 權重到 repo 以外的外部根目錄。
# 客戶影像不會上傳。此腳本只下載公開權重。
param(
    [string]$Root = ""
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($Root)) {
    if (-not [string]::IsNullOrWhiteSpace($env:VZ_DEFECT_SYNTH_ROOT)) {
        $Root = $env:VZ_DEFECT_SYNTH_ROOT
    } else {
        $Root = "D:\Models\DefectSynth"
    }
}

$python = Join-Path $Root "venv\Scripts\python.exe"
if (-not (Test-Path $python)) { throw "找不到 $python 。請先執行 setup_venv.ps1。" }

$dest = Join-Path $Root "sd15-inpaint"
$cache = Join-Path $Root "_hf_cache"
New-Item -ItemType Directory -Force -Path $dest, $cache | Out-Null
$env:HF_HOME = $cache
$env:HUGGINGFACE_HUB_CACHE = $cache

$code = @"
from huggingface_hub import snapshot_download
snapshot_download(
    repo_id='stable-diffusion-v1-5/stable-diffusion-inpainting',
    local_dir=r'$dest',
    local_dir_use_symlinks=False,
)
print('downloaded', r'$dest')
"@
& $python -c $code
if ($LASTEXITCODE -ne 0) { throw "下載模型失敗。" }
Write-Host "模型已放到 $dest"
