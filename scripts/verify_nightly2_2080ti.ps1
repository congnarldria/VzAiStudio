# stage5-nightly2 在 RTX 2080 Ti 依序跑 CUDA、測試與 SAM worker 複驗。
# Windows PowerShell 5.1 下，子程序寫 stderr 不可中斷腳本；失敗仍須寫入 summary.txt。
# stage5-nightly3 請改跑 scripts/verify_nightly3_2080ti.ps1；本腳本仍可用。
# 可在任意路徑的 git worktree 執行。不要在腳本裡 git checkout。
# 用法（在倉庫任意工作目錄）：
#   powershell -ExecutionPolicy Bypass -File .\scripts\verify_nightly2_2080ti.ps1
# 可選參數：
#   -OutputDir <資料夾>     每段輸出寫入此資料夾；未指定時用 <repo>\artifacts\nightly2-2080ti
#   -LibTorchDir <路徑>     預設 VZ_LIBTORCH_DIR，否則找常見 LibTorch 目錄
#   -SkipBuild              略過建置
#   -SkipFullTests          傳給 verify_cuda_2080ti.ps1，略過完整測試
#   -Segment All|Cuda|Tests|SamWorker
#                           預設 All。整段超過 40 分鐘時可分段跑。
#   -TimeoutMinutes 40      超過時在總表註記，不中斷已開始的段落
#   -DetrWorkDir <資料夾>  轉傳給 verify_cuda_2080ti.ps1；未指定時該腳本維持原本預設
param(
    [string]$OutputDir = "",
    [string]$LibTorchDir = "",
    [string]$DetrWorkDir = "",
    [switch]$SkipBuild,
    [switch]$SkipFullTests,
    [ValidateSet("All", "Cuda", "Tests", "SamWorker")]
    [string]$Segment = "All",
    [int]$TimeoutMinutes = 40
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. (Join-Path $PSScriptRoot "native-build-helpers.ps1")

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\nightly2-2080ti"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

if ([string]::IsNullOrWhiteSpace($LibTorchDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:VZ_LIBTORCH_DIR)) { $LibTorchDir = $env:VZ_LIBTORCH_DIR }
    elseif (Test-Path "D:\third_party\libtorch\lib") { $LibTorchDir = "D:\third_party\libtorch" }
    elseif (Test-Path "C:\third_party\libtorch-cpu\lib") { $LibTorchDir = "C:\third_party\libtorch-cpu" }
    elseif (Test-Path "C:\third_party\libtorch\lib") { $LibTorchDir = "C:\third_party\libtorch" }
}

if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) {
    $env:VZ_LIBTORCH_DIR = $LibTorchDir
    $torchLib = Join-Path $LibTorchDir "lib"
    if (Test-Path $torchLib) {
        $env:PATH = $torchLib + ";" + $env:PATH
    }
}

$nvcuda = Join-Path $env:SystemRoot "System32\nvcuda.dll"
$hasGpu = Test-Path $nvcuda
$started = Get-Date
$rows = New-Object System.Collections.Generic.List[object]

function Add-Row([string]$name, [string]$status, [string]$reason) {
    $script:rows.Add([pscustomobject]@{ 項目 = $name; 結果 = $status; 原因 = $reason }) | Out-Null
}

function Write-Summary {
    Write-Host ""
    Write-Host "======== nightly2 總表 ========"
    Write-Host ("HEAD=" + (git rev-parse HEAD))
    Write-Host ("分支=" + (git rev-parse --abbrev-ref HEAD))
    Write-Host ("輸出資料夾=" + $OutputDir)
    Write-Host ("經過時間={0:N1} 分鐘" -f ((Get-Date) - $started).TotalMinutes)
    $rows | Format-Table -AutoSize | Out-String | Write-Host
    $summaryPath = Join-Path $OutputDir "summary.txt"
    $lines = @()
    $lines += "HEAD=$(git rev-parse HEAD)"
    $lines += "分支=$(git rev-parse --abbrev-ref HEAD)"
    $lines += ("經過時間={0:N1} 分鐘" -f ((Get-Date) - $started).TotalMinutes)
    foreach ($row in $rows) {
        $lines += ("{0}`t{1}`t{2}" -f $row.項目, $row.結果, $row.原因)
    }
    [IO.File]::WriteAllLines($summaryPath, $lines, (New-Object System.Text.UTF8Encoding $true))
    Write-Host ("總表已寫入 " + $summaryPath)
}

function Convert-NativeOutput($output) {
    # Windows PowerShell 5.1 把原生 stderr 包成 ErrorRecord。一律轉成文字，避免 Stop 模式中斷。
    return (($output | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
    }) -join [Environment]::NewLine)
}

function Invoke-NativeLogged([string]$filePath, [string[]]$argumentList) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $filePath @argumentList 2>&1
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
    if ($null -eq $code) { $code = 1 }
    return @{ Code = $code; Text = (Convert-NativeOutput $output) }
}

function Invoke-LoggedScript([string]$name, [string]$scriptPath, [string[]]$scriptArgs) {
    $log = Join-Path $OutputDir ($name + ".log")
    Write-Host ""
    Write-Host ("==== " + $name + " ====")
    Write-Host ("腳本=" + $scriptPath)
    Write-Host ("記錄=" + $log)
    $argList = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $scriptPath) + $scriptArgs
    $run = Invoke-NativeLogged "powershell" $argList
    $code = $run.Code
    $text = $run.Text
    [IO.File]::WriteAllText($log, $text, (New-Object System.Text.UTF8Encoding $true))
    Write-Host $text
    Write-Host ("結束碼[" + $name + "]=" + $code)
    return $code
}

$scriptFailed = $false
try {
Write-Host "======== stage5-nightly2 2080 Ti 複驗 ========"
Write-Host ("repo=" + $root)
Write-Host ("HEAD=" + (git rev-parse HEAD))
Write-Host ("分支=" + (git rev-parse --abbrev-ref HEAD))
Write-Host ("LibTorch=" + $LibTorchDir)
Write-Host ("nvcuda=" + $(if ($hasGpu) { "存在 $nvcuda" } else { "不存在（CPU-only，不得崩潰）" }))
Write-Host ("Segment=" + $Segment)
Write-Host ("OutputDir=" + $OutputDir)

$nativeBuildDir = Join-Path $root "build\native-cpu"
if (-not [string]::IsNullOrWhiteSpace($LibTorchDir) -and (Test-Path (Join-Path $LibTorchDir "lib\torch_cuda.lib"))) {
    $nativeBuildDir = Join-Path $root "build\native-cuda"
}

if (-not $SkipBuild -and $Segment -eq "All") {
    $buildLog = Join-Path $OutputDir "build.log"
    $cmakeLog = Join-Path $OutputDir "cmake-native.log"
    Write-Host ""
    Write-Host "==== 建置（只做一次） ===="
    $buildText = New-Object System.Text.StringBuilder
    try {
        $built = Invoke-NativeConfigureAndBuild -SourceDir (Join-Path $root "src\VzAiStudio.Native") -BuildDir $nativeBuildDir -LibTorchDir $LibTorchDir -LogPath $cmakeLog
        [void]$buildText.AppendLine("cmake=" + $built.CMake)
        [void]$buildText.AppendLine("generator=" + $built.Generator)
        [void]$buildText.AppendLine("dll=" + $built.Dll)
        if (Test-Path -LiteralPath $cmakeLog) {
            [void]$buildText.AppendLine([IO.File]::ReadAllText($cmakeLog))
        }
        $cmakeCfg = 0
        $cmakeBuild = 0
        $match = Assert-NativeDllMatchesSources -SourceDir (Join-Path $root "src\VzAiStudio.Native") -DllPath $built.Dll -RepoRoot $root
        [void]$buildText.AppendLine($match.Message)
    } catch {
        $cmakeCfg = 1
        $cmakeBuild = 1
        [void]$buildText.AppendLine("失敗：" + $_.Exception.Message)
        if (Test-Path -LiteralPath $cmakeLog) {
            [void]$buildText.AppendLine([IO.File]::ReadAllText($cmakeLog))
        }
        Write-Host ("失敗：" + $_.Exception.Message)
        [IO.File]::WriteAllText($buildLog, $buildText.ToString(), (New-Object System.Text.UTF8Encoding $true))
        Add-Row "建置" "失敗" $_.Exception.Message
        Write-Summary
        exit 1
    }
    $slnRun = Invoke-NativeLogged "dotnet" @("build", (Join-Path $root "VzAiStudio.sln"), "-c", "Release", "--nologo")
    $sln = $slnRun.Code
    foreach ($line in ($slnRun.Text -split [Environment]::NewLine)) {
        [void]$buildText.AppendLine($line)
        Write-Host $line
    }
    if ($null -eq $sln -or $sln -ne 0) {
        [IO.File]::WriteAllText($buildLog, $buildText.ToString(), (New-Object System.Text.UTF8Encoding $true))
        Add-Row "建置" "失敗" ("dotnet-sln=" + $sln)
        Write-Summary
        exit 1
    }
    $cwRun = Invoke-NativeLogged "dotnet" @("build", (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj"), "-c", "Release", "--nologo")
    $cw = $cwRun.Code
    foreach ($line in ($cwRun.Text -split [Environment]::NewLine)) {
        [void]$buildText.AppendLine($line)
        Write-Host $line
    }
    [IO.File]::WriteAllText($buildLog, $buildText.ToString(), (New-Object System.Text.UTF8Encoding $true))
    if ($cmakeCfg -eq 0 -and $cmakeBuild -eq 0 -and $sln -eq 0 -and $cw -eq 0) {
        Add-Row "建置" "通過" "原生與方案 Release 建置結束碼 0，且 DLL 時間戳為本次新建"
    } else {
        Add-Row "建置" "失敗" ("cmake-configure=$cmakeCfg cmake-build=$cmakeBuild sln=$sln classweight=$cw")
        Write-Summary
        exit 1
    }
    $SkipBuild = $true
} elseif ($SkipBuild) {
    $dll = Join-Path $nativeBuildDir "Release\VzAiStudio.Native.dll"
    try {
        $match = Assert-NativeDllMatchesSources -SourceDir (Join-Path $root "src\VzAiStudio.Native") -DllPath $dll -RepoRoot $root
        Add-Row "建置" "略過" ("指定 -SkipBuild。" + $match.Message)
    } catch {
        Add-Row "建置" "失敗" $_.Exception.Message
        Write-Summary
        exit 1
    }
} elseif ($Segment -ne "All") {
    Add-Row "建置" "略過" "分段執行時由第一段或呼叫端先建置；本段不重複建置"
    $SkipBuild = $true
}

$runCuda = $Segment -eq "All" -or $Segment -eq "Cuda"
$runTests = $Segment -eq "All" -or $Segment -eq "Tests"
$runWorker = $Segment -eq "All" -or $Segment -eq "SamWorker"

if ($runCuda) {
    $cudaScript = Join-Path $root "scripts\verify_cuda_2080ti.ps1"
    $cudaArgs = @()
    if ($SkipBuild) { $cudaArgs += "-SkipBuild" }
    if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) { $cudaArgs += @("-LibTorchDir", $LibTorchDir) }
    if ($SkipFullTests) { $cudaArgs += "-SkipFullTests" }
    if (-not [string]::IsNullOrWhiteSpace($DetrWorkDir)) { $cudaArgs += @("-DetrWorkDir", $DetrWorkDir) }
    $cudaCode = Invoke-LoggedScript "cuda" $cudaScript $cudaArgs
    if ($cudaCode -eq 0) {
        Add-Row "verify_cuda_2080ti" "通過" "結束碼 0"
    } else {
        Add-Row "verify_cuda_2080ti" "失敗" ("結束碼 " + $cudaCode + "，詳見 cuda.log")
    }
} else {
    Add-Row "verify_cuda_2080ti" "略過" ("Segment=" + $Segment)
}

if ($runTests) {
    $testsScript = Join-Path $root "scripts\verify_tests_2080ti.ps1"
    $testsCode = Invoke-LoggedScript "tests" $testsScript @("-SkipBuild", "-Configuration", "Release")
    if ($testsCode -eq 0) {
        Add-Row "verify_tests_2080ti" "通過" "結束碼 0"
    } else {
        Add-Row "verify_tests_2080ti" "失敗" ("結束碼 " + $testsCode + "，詳見 tests.log")
    }
} else {
    Add-Row "verify_tests_2080ti" "略過" ("Segment=" + $Segment)
}

if ($runWorker) {
    if (-not $hasGpu) {
        Add-Row "verify_samworker_2080ti" "略過" "沒有 nvcuda.dll，SAM worker CUDA 驗證只能在 2080 Ti 跑"
        $skipLog = Join-Path $OutputDir "samworker.log"
        [IO.File]::WriteAllText($skipLog, "略過：沒有 nvcuda.dll，SAM worker CUDA 驗證只能在 2080 Ti 跑。", (New-Object System.Text.UTF8Encoding $true))
    } else {
        $models = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\sam"
        if (-not (Test-Path (Join-Path $models "sam.json"))) {
            Add-Row "verify_samworker_2080ti" "略過" ("找不到 sam.json：" + $models)
        } else {
            $workerScript = Join-Path $root "scripts\verify_samworker_2080ti.ps1"
            $workerCode = Invoke-LoggedScript "samworker" $workerScript @()
            if ($workerCode -eq 0) {
                Add-Row "verify_samworker_2080ti" "通過" "結束碼 0"
            } else {
                Add-Row "verify_samworker_2080ti" "失敗" ("結束碼 " + $workerCode + "，詳見 samworker.log")
            }
        }
    }
} else {
    Add-Row "verify_samworker_2080ti" "略過" ("Segment=" + $Segment)
}

$elapsedMin = ((Get-Date) - $started).TotalMinutes
if ($elapsedMin -gt $TimeoutMinutes) {
    Add-Row "時間" "失敗" ("經過 {0:N1} 分鐘，超過 {1} 分鐘。請改用 -Segment Cuda / Tests / SamWorker 分段跑。" -f $elapsedMin, $TimeoutMinutes)
} else {
    Add-Row "時間" "通過" ("經過 {0:N1} 分鐘，上限 {1} 分鐘" -f $elapsedMin, $TimeoutMinutes)
}
} catch {
    Add-Row "腳本例外" "失敗" $_.Exception.Message
    Write-Host ("腳本例外：" + $_.Exception.Message)
    $scriptFailed = $true
}

try {
    Write-Summary
} catch {
    Write-Host ("寫入總表失敗：" + $_.Exception.Message)
    $scriptFailed = $true
}
$failed = @($rows | Where-Object { $_.結果 -eq "失敗" }).Count
if ($failed -ne 0 -or $scriptFailed) { exit 1 }
exit 0
