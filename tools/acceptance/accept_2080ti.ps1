# VzAiStudio 晚間 RTX 2080 Ti 驗收腳本
# 在 DESKTOP-VBD690S 以 PowerShell 執行。每一步失敗就停止，不會往下硬跑。
# 不會刪除任何檔案，不會改 main，不會 force push，也不會 push。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1
#   看完 backup 目錄裡的「未推commit差異.txt」後，若決定繼續：
#   powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview
#
# 可選：
#   -WeightsDir <資料夾>          把 yolo／efficientad／detr 權重放到 %LOCALAPPDATA%\VzAiStudio\models\
#   -InstallSamGpuRuntime         從 NVIDIA 官方 redist 下載 CUDA 12.8 與 cuDNN 9 的必要 DLL 到 sam-cuda
#
# -ContinueAfterReview 只表示「已人工看過未推 commit」，腳本仍不會丟棄它們。

param(
    [switch]$ContinueAfterReview,
    [string]$Repo = "D:\VzAiStudio",
    [string]$RunsRoot = "D:\VzAiStudio_runs",
    [string]$LibTorchDir = "D:\third_party\libtorch",
    [string]$NativeBuildDir = "D:\third_party\vz-native-build",
    [int]$Repeat = 30,
    [string]$NightlyBranch = "stage5-nightly",
    [string]$WeightsDir = "",
    [switch]$InstallSamGpuRuntime,
    [string]$ThreadDamageProject = "D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229",
    [string]$RedRustProject = "D:\VzAiStudio\Projects\RedRust_2Stage_20261229"
)

$ErrorActionPreference = "Stop"
$Git = "C:\Program Files\Git\cmd\git.exe"
$env:GIT_TERMINAL_PROMPT = "0"
$env:GCM_INTERACTIVE = "never"
$env:VZ_LIBTORCH_DIR = $LibTorchDir

$Stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$BackupDir = Join-Path $RunsRoot ("backup_" + $Stamp)
$AcceptDir = Join-Path $RunsRoot ("accept_" + $Stamp)
$Log = $null

function Write-Log([string]$Message) {
    $line = ("[{0}] {1}" -f (Get-Date -Format "HH:mm:ss"), $Message)
    Write-Host $line
    if ($script:Log) { Add-Content -LiteralPath $script:Log -Value $line -Encoding UTF8 }
}

function Stop-Accept([string]$Message) {
    Write-Log ("停止：" + $Message)
    throw $Message
}

function Invoke-Git {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$GitArgs)
    & $Git -C $Repo @GitArgs
    if ($LASTEXITCODE -ne 0) { Stop-Accept ("git " + ($GitArgs -join " ") + " 失敗，結束碼 " + $LASTEXITCODE) }
}

function Invoke-GitText {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$GitArgs)
    $out = & $Git -C $Repo @GitArgs 2>&1
    if ($LASTEXITCODE -ne 0) { Stop-Accept ("git " + ($GitArgs -join " ") + " 失敗，結束碼 " + $LASTEXITCODE + "：" + ($out | Out-String)) }
    return ($out | Out-String)
}

function Assert-SafePath([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path)
    $blocked = @(
        "D:\VizionVisionServer64-master",
        "D:\VizionVisionServer-master",
        "D:\" + (-join [char[]](0x41, 0x51, 0x52, 0x4F, 0x53, 0x45)) + " Training Only",  # 現場訓練資料夾（以字元碼組合，原始碼不寫出資料夾名稱）
        "D:\VzAiStudio\.venv"
    )
    foreach ($b in $blocked) {
        if ($full.StartsWith($b, [System.StringComparison]::OrdinalIgnoreCase)) {
            Stop-Accept ("拒絕存取禁止路徑：" + $full)
        }
    }
    if ($full -match '(?i)recent-projects\.json$') {
        Stop-Accept ("拒絕碰 recent-projects.json：" + $full)
    }
}

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-Sha256Sums([string]$Root) {
    $sums = Join-Path $Root "SHA256SUMS.txt"
    if (-not (Test-Path -LiteralPath $sums)) { return }
    Write-Log ("核對 SHA256SUMS：" + $sums)
    foreach ($line in Get-Content -LiteralPath $sums) {
        $trim = $line.Trim()
        if (-not $trim -or $trim.StartsWith("#")) { continue }
        $parts = $trim -split '\s+', 2
        if ($parts.Count -lt 2) { Stop-Accept ("SHA256SUMS 格式無效：" + $trim) }
        $expect = $parts[0].ToLowerInvariant()
        $name = $parts[1].Trim().TrimStart('*')
        $file = Join-Path $Root $name
        if (-not (Test-Path -LiteralPath $file)) { Stop-Accept ("SHA256SUMS 列出的檔案不存在：" + $file) }
        $actual = Get-Sha256Lower $file
        if ($actual -ne $expect) { Stop-Accept ("SHA256 不符：" + $file + " 實際 " + $actual + " 預期 " + $expect) }
    }
}

function Copy-WeightTree([string]$Source, [string]$Dest) {
    if (-not (Test-Path -LiteralPath $Source)) { return }
    Assert-SafePath $Source
    Assert-SafePath $Dest
    New-Item -ItemType Directory -Path $Dest -Force | Out-Null
    Test-Sha256Sums $Source
    Get-ChildItem -LiteralPath $Source -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $Dest $_.Name) -Force
    }
    Write-Log ("已放置權重：" + $Source + " -> " + $Dest)
}

function Install-WeightsIfRequested {
    if ([string]::IsNullOrWhiteSpace($WeightsDir)) { return }
    if (-not (Test-Path -LiteralPath $WeightsDir)) { Stop-Accept ("找不到權重目錄：" + $WeightsDir) }
    Assert-SafePath $WeightsDir
    Test-Sha256Sums $WeightsDir
    $models = Join-Path $env:LOCALAPPDATA "VzAiStudio\models"
    foreach ($name in @("yolo", "efficientad", "detr")) {
        $src = Join-Path $WeightsDir $name
        if (Test-Path -LiteralPath $src) {
            Copy-WeightTree $src (Join-Path $models $name)
        } else {
            Write-Log ("權重目錄沒有 " + $name + " 子資料夾，略過。")
        }
    }
}

function Get-RemoteJson([string]$Url) {
    Write-Log ("下載官方清單：" + $Url)
    $tmp = Join-Path $env:TEMP ("vz-redist-" + [Guid]::NewGuid().ToString("N") + ".json")
    Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing
    $text = [IO.File]::ReadAllText($tmp)
    Remove-Item -LiteralPath $tmp -Force
    return $text | ConvertFrom-Json
}

function Save-VerifiedDownload([string]$Url, [string]$Dest, [string]$Sha256, [string]$Size) {
    Assert-SafePath $Dest
    $parent = Split-Path -Parent $Dest
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    if (Test-Path -LiteralPath $Dest) {
        $actual = Get-Sha256Lower $Dest
        if ($actual -eq $Sha256.ToLowerInvariant()) {
            Write-Log ("已存在且雜湊相符，略過下載：" + $Dest)
            return
        }
        Write-Log ("既有檔案雜湊不符，重新下載：" + $Dest)
    }
    Write-Log ("下載 " + $Url + " （" + $Size + " bytes）")
    Invoke-WebRequest -Uri $Url -OutFile $Dest -UseBasicParsing
    $actual = Get-Sha256Lower $Dest
    if ($actual -ne $Sha256.ToLowerInvariant()) {
        Stop-Accept ("下載檔 SHA256 不符：" + $Dest + " 實際 " + $actual + " 預期 " + $Sha256)
    }
}

function Expand-NeededDlls([string]$ZipPath, [string]$DestDir, [string[]]$Names) {
    Assert-SafePath $DestDir
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
    $tmp = Join-Path $env:TEMP ("vz-unzip-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    try {
        Expand-Archive -LiteralPath $ZipPath -DestinationPath $tmp -Force
        foreach ($name in $Names) {
            $found = Get-ChildItem -LiteralPath $tmp -Recurse -Filter $name -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if (-not $found) {
                Write-Log ("壓縮檔裡沒有 " + $name + "，略過。")
                continue
            }
            Copy-Item -LiteralPath $found.FullName -Destination (Join-Path $DestDir $name) -Force
            Write-Log ("已解壓 " + $name)
        }
    } finally {
        if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
    }
}

function Install-SamGpuRuntimeIfRequested {
    if (-not $InstallSamGpuRuntime) { return }
    Write-Log "步驟：安裝 SAM 用 CUDA 12.8 與 cuDNN 9 執行期（只放到 sam-cuda，不改 PATH，不安裝 Toolkit）"
    $cudaJsonUrl = "https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.8.1.json"
    # 與 LibTorch 2.9.1+cu126 自帶的 cuDNN 9.10.2 對齊。同一個行程只能有一套 cuDNN，
    # 若 sam-cuda 放 9.8、LibTorch 先載入 9.10，ORT 載入 cudnn_engines_precompiled64_9.dll 會 0x8007007F 並退回 CPU。
    $cudnnJsonUrl = "https://developer.download.nvidia.com/compute/cudnn/redist/redistrib_9.10.2.json"
    $cudaBase = "https://developer.download.nvidia.com/compute/cuda/redist/"
    $cudnnBase = "https://developer.download.nvidia.com/compute/cudnn/redist/"
    $cudaJson = Get-RemoteJson $cudaJsonUrl
    $cudnnJson = Get-RemoteJson $cudnnJsonUrl

    $dest = Join-Path $env:LOCALAPPDATA "VzAiStudio\runtime\sam-cuda"
    $cache = Join-Path $RunsRoot "sam-gpu-runtime-cache"
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    Assert-SafePath $dest
    Assert-SafePath $cache

    $cudaPkgs = @(
        @{ Key = "cuda_cudart"; Dlls = @("cudart64_12.dll") },
        @{ Key = "libcublas"; Dlls = @("cublas64_12.dll", "cublasLt64_12.dll") },
        @{ Key = "libcufft"; Dlls = @("cufft64_11.dll") },
        @{ Key = "cuda_nvrtc"; Dlls = @("nvrtc64_120_0.dll", "nvrtc-builtins64_128.dll") },
        @{ Key = "libnvjitlink"; Dlls = @("nvJitLink_120_0.dll") }
    )
    foreach ($pkg in $cudaPkgs) {
        $node = $cudaJson.($pkg.Key)
        if (-not $node) { Stop-Accept ("CUDA 清單沒有 " + $pkg.Key) }
        $win = $node.'windows-x86_64'
        if (-not $win) { Stop-Accept ("CUDA 清單沒有 " + $pkg.Key + " 的 windows-x86_64") }
        $url = $cudaBase + $win.relative_path
        $zip = Join-Path $cache ([IO.Path]::GetFileName($win.relative_path))
        Save-VerifiedDownload $url $zip $win.sha256 $win.size
        Expand-NeededDlls $zip $dest $pkg.Dlls
    }

    $cudnnWin = $cudnnJson.cudnn.'windows-x86_64'.cuda12
    if (-not $cudnnWin) { Stop-Accept "cuDNN 清單沒有 windows-x86_64 cuda12" }
    $cudnnUrl = $cudnnBase + $cudnnWin.relative_path
    $cudnnZip = Join-Path $cache ([IO.Path]::GetFileName($cudnnWin.relative_path))
    Save-VerifiedDownload $cudnnUrl $cudnnZip $cudnnWin.sha256 $cudnnWin.size
    Expand-NeededDlls $cudnnZip $dest @(
        "cudnn64_9.dll",
        "cudnn_ops64_9.dll",
        "cudnn_cnn64_9.dll",
        "cudnn_adv64_9.dll",
        "cudnn_graph64_9.dll",
        "cudnn_heuristic64_9.dll",
        "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll"
    )

    $needed = @(
        "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll", "cufft64_11.dll", "nvrtc64_120_0.dll",
        "cudnn64_9.dll", "cudnn_ops64_9.dll", "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll", "cudnn_graph64_9.dll",
        "cudnn_heuristic64_9.dll", "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll"
    )
    foreach ($name in $needed) {
        $file = Join-Path $dest $name
        if (-not (Test-Path -LiteralPath $file)) { Stop-Accept ("sam-cuda 缺少必要 DLL：" + $name) }
    }
    Write-Log ("SAM CUDA 執行期已放到 " + $dest + "。沒有改系統 PATH，也沒有動 D:\third_party\libtorch。")
}

function Invoke-FlowCli([string]$FlowCli, [string[]]$CliArgs, [string]$LogFile, [int[]]$OkCodes) {
    Write-Log ("FlowCli " + ($CliArgs -join " "))
    & $FlowCli @CliArgs *>&1 | Tee-Object -FilePath $LogFile
    $code = $LASTEXITCODE
    if ($OkCodes -notcontains $code) {
        Stop-Accept ("FlowCli 失敗，結束碼 " + $code + "，見 " + $LogFile)
    }
    return $code
}

if (-not (Test-Path -LiteralPath $Git)) { throw "找不到 Git：$Git" }
if (-not (Test-Path -LiteralPath $Repo)) { throw "找不到工程目錄：$Repo" }
Assert-SafePath $Repo
Assert-SafePath $RunsRoot

New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
New-Item -ItemType Directory -Path $AcceptDir -Force | Out-Null
$Log = Join-Path $AcceptDir "accept.log"
$script:Log = $Log
Write-Log "驗收開始。備份目錄：$BackupDir"
Write-Log "輸出目錄：$AcceptDir"

# ---------- a. 備份 ----------
Write-Log "步驟 a：備份目前狀態（不刪除、不 stash 工作樹）"
$head = (Invoke-GitText rev-parse HEAD).Trim()
$branch = (Invoke-GitText rev-parse --abbrev-ref HEAD).Trim()
Set-Content -LiteralPath (Join-Path $BackupDir "HEAD.txt") -Value ("branch=" + $branch + [Environment]::NewLine + "HEAD=" + $head) -Encoding UTF8
Write-Log ("目前分支 " + $branch + "，HEAD " + $head)

$status = Invoke-GitText status --porcelain=v1 -uall
Set-Content -LiteralPath (Join-Path $BackupDir "status.txt") -Value $status -Encoding UTF8

# 未暫存與已暫存的修改各自輸出成 patch。git diff 不會改工作樹。
& $Git -C $Repo diff --binary | Set-Content -LiteralPath (Join-Path $BackupDir "unstaged.patch") -Encoding UTF8
if ($LASTEXITCODE -ne 0) { Stop-Accept "輸出未暫存 patch 失敗" }
& $Git -C $Repo diff --cached --binary | Set-Content -LiteralPath (Join-Path $BackupDir "staged.patch") -Encoding UTF8
if ($LASTEXITCODE -ne 0) { Stop-Accept "輸出已暫存 patch 失敗" }

# stash create 只建立一個備份物件，不會把工作樹改掉，也不會放進 stash 清單。
$stashObj = (& $Git -C $Repo stash create "accept-backup-$Stamp" | Out-String).Trim()
if ($LASTEXITCODE -ne 0) { Stop-Accept "git stash create 失敗" }
if ([string]::IsNullOrWhiteSpace($stashObj)) {
    Set-Content -LiteralPath (Join-Path $BackupDir "stash-create.txt") -Value "工作樹沒有可建立 stash 物件的已追蹤修改。" -Encoding UTF8
} else {
    Set-Content -LiteralPath (Join-Path $BackupDir "stash-create.txt") -Value $stashObj -Encoding UTF8
    & $Git -C $Repo branch ("backup/stash-" + $Stamp) $stashObj
    if ($LASTEXITCODE -ne 0) { Stop-Accept "建立 stash 備份分支失敗" }
}

$backupBranch = "backup/before-accept-" + $Stamp
& $Git -C $Repo branch $backupBranch $head
if ($LASTEXITCODE -ne 0) { Stop-Accept ("建立備份分支 " + $backupBranch + " 失敗") }
Write-Log ("已建立備份分支 " + $backupBranch + " 指向 " + $head)

# 複製已修改、已暫存、未追蹤的檔案。不複製 .venv，也不碰 recent-projects.json。
$filesDir = Join-Path $BackupDir "files"
New-Item -ItemType Directory -Path $filesDir -Force | Out-Null
$changed = @()
$changed += (& $Git -C $Repo diff --name-only)
$changed += (& $Git -C $Repo diff --cached --name-only)
$changed += (& $Git -C $Repo ls-files --others --exclude-standard)
$changed = $changed | Where-Object { $_ -and $_.Trim() -ne "" } | Sort-Object -Unique
$copied = 0
foreach ($rel in $changed) {
    $relNorm = $rel -replace '/', '\'
    if ($relNorm -match '(?i)(^|\\)\.venv(\\|$)' -or $relNorm -match '(?i)recent-projects\.json$') {
        Write-Log ("略過不備份的路徑：" + $relNorm)
        continue
    }
    $src = Join-Path $Repo $relNorm
    Assert-SafePath $src
    if (-not (Test-Path -LiteralPath $src)) { continue }
    $dst = Join-Path $filesDir $relNorm
    $dstParent = Split-Path -Parent $dst
    if (-not (Test-Path -LiteralPath $dstParent)) { New-Item -ItemType Directory -Path $dstParent -Force | Out-Null }
    Copy-Item -LiteralPath $src -Destination $dst -Force
    $copied++
}
Write-Log ("已複製工作樹變更檔案 " + $copied + " 個到 " + $filesDir)

# ---------- b. 取得整合分支，並列出未推 commit ----------
Write-Log ("步驟 b：fetch " + $NightlyBranch)
Invoke-Git fetch origin $NightlyBranch
$integ = (Invoke-GitText rev-parse ("origin/" + $NightlyBranch)).Trim()
Write-Log ("origin/" + $NightlyBranch + " = " + $integ)

$unpushed = Invoke-GitText log --oneline origin/main..HEAD
$report = @()
$report += "目前分支：$branch"
$report += "目前 HEAD：$head"
$report += "origin/main：$((Invoke-GitText rev-parse origin/main).Trim())"
$report += ("origin/" + $NightlyBranch + "：" + $integ)
$report += ""
$report += "本機有、origin/main 沒有的 commit（預期含 ca2f2d9、a0471b8、2e4ece9，請人工核對）："
$report += $unpushed
$report += ""
$report += ("這些 commit 相對 origin/" + $NightlyBranch + " 的檔案差異（只列出，不丟棄）：")
$report += (Invoke-GitText diff --stat ("origin/" + $NightlyBranch + "...HEAD"))
$report += ""
$report += "這些 commit 相對 origin/main 的檔案差異："
$report += (Invoke-GitText diff --stat origin/main...HEAD)
$report += ""
$report += "處理方式："
$report += "1. 這 3 個未推 commit 仍留在原本的分支與備份分支 $backupBranch，腳本不會刪除、不會 reset、不會 force。"
$report += "2. 請先看上面的差異。若其中有晚上驗收必須保留的修改，先決定要不要另外 cherry-pick 到驗收分支；腳本不會自動 cherry-pick。"
$report += "3. 確認後加上 -ContinueAfterReview 再跑一次。第二次仍會重新備份，然後才切到新的本機驗收分支。"
$reportPath = Join-Path $BackupDir "未推commit差異.txt"
Set-Content -LiteralPath $reportPath -Value $report -Encoding UTF8
Write-Log ("未推 commit 差異已寫入 " + $reportPath)

$dirty = (Invoke-GitText status --porcelain=v1).Trim()
if (-not $ContinueAfterReview) {
    Write-Log "尚未加上 -ContinueAfterReview。備份已完成，先停在這裡，請人工看未推 commit 差異。"
    Write-Host ""
    Write-Host "備份完成。請打開：$reportPath"
    Write-Host "確認那幾個未推 commit 之後，再執行："
    Write-Host "  powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview"
    exit 0
}

if ($dirty) {
    Set-Content -LiteralPath (Join-Path $AcceptDir "dirty-status.txt") -Value $dirty -Encoding UTF8
    Stop-Accept "工作樹仍有未提交修改。備份已完成，但為避免把未提交修改帶到驗收分支，這裡停止。請人工決定這些修改要留在哪裡，腳本不會 stash、不會丟棄。"
}

$acceptBranch = "accept/" + $NightlyBranch + "-" + $Stamp
& $Git -C $Repo switch -c $acceptBranch ("origin/" + $NightlyBranch)
if ($LASTEXITCODE -ne 0) { Stop-Accept "切換到驗收分支失敗。原本的分支與未推 commit 都還在。" }
Write-Log ("已切到本機驗收分支 " + $acceptBranch + "，沒有改 main。")

# ---------- c. 重編原生 DLL、建置、測試 ----------
Write-Log "步驟 c：重編 VzAiStudio.Native.dll"
if (-not (Test-Path -LiteralPath (Join-Path $LibTorchDir "include"))) {
    Stop-Accept ("找不到 LibTorch：" + $LibTorchDir)
}
$torchCuda = Join-Path $LibTorchDir "lib\torch_cuda.lib"
if (-not (Test-Path -LiteralPath $torchCuda)) {
    Write-Log "警告：沒有 torch_cuda.lib。仍繼續建置，但 GPU 路徑可能不可用。"
}

$cmake = Get-Command cmake -ErrorAction SilentlyContinue
if (-not $cmake) { Stop-Accept "找不到 cmake" }

$nativeLog = Join-Path $AcceptDir "native-build.log"
& cmake -S (Join-Path $Repo "src\VzAiStudio.Native") -B $NativeBuildDir -DVZ_WITH_LIBTORCH=ON "-DVZ_LIBTORCH_DIR=$LibTorchDir" *>&1 | Tee-Object -FilePath $nativeLog
if ($LASTEXITCODE -ne 0) { Stop-Accept "CMake 設定失敗，見 native-build.log" }
& cmake --build $NativeBuildDir --config Release *>&1 | Tee-Object -FilePath $nativeLog -Append
if ($LASTEXITCODE -ne 0) { Stop-Accept "原生 DLL 建置失敗，見 native-build.log" }

$builtDll = Join-Path $NativeBuildDir "Release\VzAiStudio.Native.dll"
if (-not (Test-Path -LiteralPath $builtDll)) {
    $found = Get-ChildItem -LiteralPath $NativeBuildDir -Recurse -Filter "VzAiStudio.Native.dll" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $builtDll = $found.FullName }
}
if (-not (Test-Path -LiteralPath $builtDll)) { Stop-Accept "建置完成但找不到 VzAiStudio.Native.dll" }
Write-Log ("原生 DLL：" + $builtDll)

Write-Log "步驟 c：dotnet build Release"
$buildLog = Join-Path $AcceptDir "dotnet-build-release.log"
& dotnet build (Join-Path $Repo "VzAiStudio.sln") -c Release *>&1 | Tee-Object -FilePath $buildLog
if ($LASTEXITCODE -ne 0) { Stop-Accept "dotnet build Release 失敗，見 dotnet-build-release.log" }

$appOut = Join-Path $Repo "src\VzAiStudio.App\bin\Release\net10.0-windows"
if (-not (Test-Path -LiteralPath $appOut)) { Stop-Accept ("找不到 App 輸出目錄：" + $appOut) }
Copy-Item -LiteralPath $builtDll -Destination (Join-Path $appOut "VzAiStudio.Native.dll") -Force
$testOut = Join-Path $Repo "tests\VzAiStudio.Tests\bin\Release\net10.0-windows"
if (Test-Path -LiteralPath $testOut) {
    Copy-Item -LiteralPath $builtDll -Destination (Join-Path $testOut "VzAiStudio.Native.dll") -Force
}
Write-Log "已把新建的 VzAiStudio.Native.dll 複製到 App 與測試輸出目錄。"

$env:PATH = (Join-Path $LibTorchDir "lib") + ";" + $env:PATH
Write-Log "步驟 c：完整測試"
$testLogDir = Join-Path $AcceptDir "tests"
New-Item -ItemType Directory -Path $testLogDir -Force | Out-Null
& dotnet test (Join-Path $Repo "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj") -c Release --no-build --logger "trx;LogFileName=full.trx" --results-directory $testLogDir *>&1 | Tee-Object -FilePath (Join-Path $AcceptDir "dotnet-test.log")
if ($LASTEXITCODE -ne 0) { Stop-Accept "完整測試有失敗，見 dotnet-test.log 與 tests\full.trx。不繼續跑一條龍。" }
Write-Log "完整測試通過。"

Install-WeightsIfRequested
Install-SamGpuRuntimeIfRequested

# ---------- c2. SAM 權重（MobileSAM ONNX，Apache-2.0） ----------
Write-Log "步驟 c2：準備 SAM 權重（MobileSAM ONNX，Apache-2.0）"
$SamDir = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\sam"
New-Item -ItemType Directory -Path $SamDir -Force | Out-Null
$samFiles = @(
    @{ File = "encoder.onnx"; Sha = "f04642fac98b9b61597adec652b3f94f5165fafdcb2d2f6cda50615dcf075c2e" },
    @{ File = "decoder.onnx"; Sha = "b2f74183732e1bd499ec8087d8338f4bcd46272dde4d927831ad6488ccd622c0" }
)
foreach ($f in $samFiles) {
    $dst = Join-Path $SamDir $f.File
    if (-not (Test-Path -LiteralPath $dst)) {
        $url = "https://huggingface.co/enzim/MobileSAM-ONNX/resolve/main/" + $f.File
        Write-Log "下載 $url"
        Invoke-WebRequest -Uri $url -OutFile $dst -UseBasicParsing
    }
    $actual = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $f.Sha) { Stop-Accept "SAM 權重 $($f.File) 的 SHA256 不符（$actual），請刪除後重跑。" }
}
$samJson = Join-Path $SamDir "sam.json"
if (-not (Test-Path -LiteralPath $samJson)) {
    Copy-Item -LiteralPath (Join-Path $Repo "docs\sam.example.json") -Destination $samJson
}
Write-Log "SAM 權重與 sam.json 已就緒：$SamDir"

# ---------- d. 兩段式一條龍（FlowCli） ----------
Write-Log "步驟 d：用 FlowCli 自動跑兩個工程"
$projects = @(
    @{ Name = "ThreadDamage"; Path = $ThreadDamageProject },
    @{ Name = "RedRust"; Path = $RedRustProject }
)
foreach ($p in $projects) {
    Assert-SafePath $p.Path
    if (-not (Test-Path -LiteralPath $p.Path)) { Stop-Accept ("找不到工程：" + $p.Path) }
}

$flowCli = Join-Path $Repo "samples\VzAiStudio.FlowCli\bin\Release\net10.0\VzAiStudio.FlowCli.exe"
if (-not (Test-Path -LiteralPath $flowCli)) {
    Stop-Accept "找不到 VzAiStudio.FlowCli.exe。請確認 Release 建置有產出 samples\VzAiStudio.FlowCli。"
}
Copy-Item -LiteralPath $builtDll -Destination (Join-Path (Split-Path -Parent $flowCli) "VzAiStudio.Native.dll") -Force
$nativeDir = Split-Path -Parent $builtDll
$exported = @{}

foreach ($p in $projects) {
    $out = Join-Path $AcceptDir $p.Name
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $imagesDir = Join-Path $p.Path "images"
    if (-not (Test-Path -LiteralPath $imagesDir)) { Stop-Accept ($p.Name + " 找不到 images 目錄：" + $imagesDir) }
    $modelPath = Join-Path $out ($p.Name + ".vzmodel")

    $exportLog = Join-Path $out "export-flow.log"
    Invoke-FlowCli $flowCli @(
        "export-flow", "--project", $p.Path, "--out", $modelPath, "--eval", "--native", $nativeDir
    ) $exportLog @(0) | Out-Null

    $compareOut = Join-Path $out "compare"
    $compareLog = Join-Path $out "compare.log"
    $compareCode = Invoke-FlowCli $flowCli @(
        "compare", "--project", $p.Path, "--images", $imagesDir, "--model", $modelPath,
        "--out", $compareOut, "--device", "cpu", "--native", $nativeDir
    ) $compareLog @(0, 3)
    if ($compareCode -eq 3) {
        Stop-Accept ($p.Name + " 的工作站推論與 SDK 結果不一致。請看 " + $compareOut + " 的 compare.csv 與 summary.json。驗收在這裡停下。")
    }

    $benchOut = Join-Path $out "bench"
    $benchLog = Join-Path $out "bench.log"
    # FlowCli 的 bench 一次會先量 CUDA、再量 CPU，各算一次。
    Invoke-FlowCli $flowCli @(
        "bench", "--model", $modelPath, "--images", $imagesDir, "--out", $benchOut,
        "--warmup", "3", "--repeat", "1", "--native", $nativeDir
    ) $benchLog @(0) | Out-Null

    $exported[$p.Name] = @{ Model = $modelPath; Images = $imagesDir; Out = $out }
}

$concDir = Join-Path $AcceptDir "concurrent"
New-Item -ItemType Directory -Path $concDir -Force | Out-Null
$image = @(Get-ChildItem -LiteralPath $exported["ThreadDamage"].Images -File | Where-Object { $_.Extension -match '(?i)\.(bmp|png|jpg|jpeg)$' } | Sort-Object Name)[0].FullName
foreach ($threads in @("auto", "8")) {
    $logFile = Join-Path $concDir ("bench_concurrent_threads_" + $threads + ".log")
    Invoke-FlowCli $flowCli @(
        "bench", "--concurrent", $exported["ThreadDamage"].Model, $exported["RedRust"].Model,
        "--threads", $threads, "--image", $image, "--repeat", "1", "--device", "cpu", "--native", $nativeDir
    ) $logFile @(0) | Out-Null
}

Write-Log "自動步驟結束。FlowCli 的 export-flow、compare、bench 結果在本目錄。"
Write-Log ("GPU 目標：整條流程 <= 50 ms。CPU 目標：整條流程 <= 150 ms。計時結果在 " + $AcceptDir)
exit 0
