# 2080 Ti／雲端一次跑完的 GPU 修正對照診斷。
# 預設會設定 VZ_GPUFIX_DIAG=1，把原生 DETR 診斷寫到 stderr，再寫入記錄檔。
# 用法（Windows PowerShell 5.1，在倉庫任意工作目錄）：
#   powershell -ExecutionPolicy Bypass -File .\scripts\diag_gpufix_2080ti.ps1
# 可選參數：
#   -OutputDir <資料夾>     未指定時用 <repo>\artifacts\gpufix-diag
#   -LibTorchDir <路徑>     預設 VZ_LIBTORCH_DIR
#   -DetrModelsDir <路徑>   預設 VZ_DETR_MODELS_DIR，否則常見權重目錄
#   -SkipBuild              略過建置
#   -SkipDetr               只跑類別權重短訓練
#   -DetrTimeoutSeconds 900
param(
    [string]$OutputDir = "",
    [string]$LibTorchDir = "",
    [string]$DetrModelsDir = "",
    [switch]$SkipBuild,
    [switch]$SkipDetr,
    [int]$DetrTimeoutSeconds = 900
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. (Join-Path $PSScriptRoot "native-build-helpers.ps1")

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\gpufix-diag"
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
    if (Test-Path $torchLib) { $env:PATH = $torchLib + ";" + $env:PATH }
}

if ([string]::IsNullOrWhiteSpace($DetrModelsDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:VZ_DETR_MODELS_DIR)) { $DetrModelsDir = $env:VZ_DETR_MODELS_DIR }
    elseif (Test-Path "C:\cursor\stores\bot\vzaistudio-weights\detr\DFineN.train.torchscript.pt") {
        $DetrModelsDir = "C:\cursor\stores\bot\vzaistudio-weights\detr"
    } else {
        $DetrModelsDir = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\detr"
    }
}

$env:VZ_GPUFIX_DIAG = "1"
$nvcuda = Join-Path $env:SystemRoot "System32\nvcuda.dll"
$hasGpu = Test-Path $nvcuda
$nativeBuildDir = Join-Path $root "build\native-cpu"
if (-not [string]::IsNullOrWhiteSpace($LibTorchDir) -and (Test-Path (Join-Path $LibTorchDir "lib\torch_cuda.lib"))) {
    $nativeBuildDir = Join-Path $root "build\native-cuda"
}

function Convert-NativeOutput($output) {
    return (($output | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) { $_.ToString() } else { "$_" }
    }) -join [Environment]::NewLine)
}

function Invoke-LoggedNative([string]$name, [string]$filePath, [string[]]$argumentList) {
    $log = Join-Path $OutputDir ($name + ".log")
    Write-Host ""
    Write-Host ("==== " + $name + " ====")
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $filePath @argumentList 2>&1
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
    if ($null -eq $code) { $code = 1 }
    $text = Convert-NativeOutput $output
    [IO.File]::WriteAllText($log, $text, (New-Object System.Text.UTF8Encoding $true))
    Write-Host $text
    Write-Host ("結束碼[" + $name + "]=" + $code)
    return $code
}

function Invoke-DetrCase([string]$name, [string]$device, [string]$arch, [string]$channel) {
    $exe = Join-Path $nativeBuildDir "Release\vz_detr_self_test.exe"
    $work = Join-Path $OutputDir ("detr-" + $name)
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $json = '{"workDir":"' + ($work -replace '\\', '\\') +
            '","modelsDir":"' + ($DetrModelsDir -replace '\\', '\\') +
            '","device":"' + $device +
            '","timeoutSeconds":' + $DetrTimeoutSeconds +
            ',"onlyArchitecture":"' + $arch +
            '","onlyChannelMode":"' + $channel + '"}'
    Write-Host ("DETR JSON=" + $json)
    $run = Invoke-ProcessWithTimeout -FileName $exe -Arguments ('"' + ($json -replace '"', '\"') + '"') -TimeoutSeconds $DetrTimeoutSeconds
    $log = Join-Path $OutputDir ($name + ".log")
    $text = ("stdout:" + [Environment]::NewLine + $run.StdOut + [Environment]::NewLine + "stderr:" + [Environment]::NewLine + $run.StdErr)
    [IO.File]::WriteAllText($log, $text, (New-Object System.Text.UTF8Encoding $true))
    Write-Host $run.StdOut
    Write-Host $run.StdErr
    Write-Host ("結束碼[" + $name + "]=" + $run.ExitCode)
    return $run
}

$summary = New-Object System.Collections.Generic.List[string]
$summary.Add("HEAD=$(git rev-parse HEAD)")
$summary.Add("分支=$(git rev-parse --abbrev-ref HEAD)")
$summary.Add("LibTorch=$LibTorchDir")
$summary.Add("nvcuda=$(if ($hasGpu) { '存在' } else { '不存在' })")
$summary.Add("VZ_GPUFIX_DIAG=1")
$summary.Add("DetrModelsDir=$DetrModelsDir")
$scriptFailed = $false
$nativeSource = Join-Path $root "src\VzAiStudio.Native"
$nativeDll = Join-Path $nativeBuildDir "Release\VzAiStudio.Native.dll"
$cmakeLog = Join-Path $OutputDir "cmake-native.log"

Write-Host "======== GPU 修正對照診斷 ========"
Write-Host ("輸出=" + $OutputDir)
Write-Host "這支腳本只記錄證據，不放寬任何測試門檻。"

try {
    if (-not $SkipBuild) {
        $built = Invoke-NativeConfigureAndBuild -SourceDir $nativeSource -BuildDir $nativeBuildDir -LibTorchDir $LibTorchDir -LogPath $cmakeLog
        $summary.Add("nativeDll=$($built.Dll)")
        $summary.Add("cmakeLog=$cmakeLog")
        $cwBuild = Invoke-LoggedNative "build-classweight" "dotnet" @("build", (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj"), "-c", "Release", "--nologo")
        $summary.Add("build-classweight=$cwBuild")
        if ($cwBuild -ne 0) { $scriptFailed = $true }
        $mainBuild = Invoke-LoggedNative "build-tests" "dotnet" @("build", (Join-Path $root "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj"), "-c", "Release", "--nologo")
        $summary.Add("build-tests=$mainBuild")
        if ($mainBuild -ne 0) { $scriptFailed = $true }
        $match = Assert-NativeDllMatchesSources -SourceDir $nativeSource -DllPath $built.Dll -RepoRoot $root
        $summary.Add("dllMatch=$($match.Message)")
    } else {
        $summary.Add("建置=略過")
        $match = Assert-NativeDllMatchesSources -SourceDir $nativeSource -DllPath $nativeDll -RepoRoot $root
        $summary.Add("dllMatch=$($match.Message)")
        Write-Host "已指定 -SkipBuild。若 DLL 與目前原始碼不符，本輪結果無效。"
    }

    $cw = Invoke-LoggedNative "classweight-suite" "dotnet" @(
        "test", (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj"),
        "-c", "Release", "--nologo", "--no-build",
        "--filter", "FullyQualifiedName~ShortCpuTrain",
        "--logger", "console;verbosity=detailed"
    )
    $summary.Add("classweight-suite=$cw")
    if ($cw -ne 0) { $scriptFailed = $true }
    $cwMain = Invoke-LoggedNative "classweight-main" "dotnet" @(
        "test", (Join-Path $root "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj"),
        "-c", "Release", "--nologo", "--no-build",
        "--filter", "FullyQualifiedName~ShortCpuTrain",
        "--logger", "console;verbosity=detailed"
    )
    $summary.Add("classweight-main=$cwMain")
    if ($cwMain -ne 0) { $scriptFailed = $true }

    if (-not $SkipDetr) {
        $exe = Join-Path $nativeBuildDir "Release\vz_detr_self_test.exe"
        if (-not (Test-Path $exe)) {
            $summary.Add("detr=找不到 $exe")
        } elseif (-not (Test-Path (Join-Path $DetrModelsDir "DFineN.train.torchscript.pt"))) {
            $summary.Add("detr=找不到 DFineN 權重：$DetrModelsDir")
        } else {
            $cpu = Invoke-DetrCase "dfine-color-cpu" "cpu" "DFineN" "Color"
            $summary.Add("dfine-color-cpu=$($cpu.ExitCode)")
            if ($cpu.ExitCode -ne 0) { $scriptFailed = $true }
            if ($hasGpu) {
                $cuda = Invoke-DetrCase "dfine-color-cuda" "cuda" "DFineN" "Color"
                $summary.Add("dfine-color-cuda=$($cuda.ExitCode)")
                if ($cuda.ExitCode -ne 0) { $scriptFailed = $true }
                $rtdetr = Invoke-DetrCase "rtdetr-color-cuda" "cuda" "RtDetrR18" "Color"
                $summary.Add("rtdetr-color-cuda=$($rtdetr.ExitCode)")
                if ($rtdetr.ExitCode -ne 0) { $scriptFailed = $true }
            } else {
                $summary.Add("dfine-color-cuda=略過（沒有 nvcuda.dll）")
            }
        }
    } else {
        $summary.Add("detr=略過")
    }
} catch {
    $scriptFailed = $true
    $summary.Add("腳本例外=$($_.Exception.Message)")
    Write-Host ("腳本例外：" + $_.Exception.Message)
    if (Test-Path -LiteralPath $cmakeLog) {
        $summary.Add("cmakeLog=$cmakeLog")
        Write-Host ("完整 cmake 設定與建置輸出已寫入 " + $cmakeLog)
    } elseif (-not $SkipBuild) {
        Write-Host "建置失敗，但尚未寫出 cmake-native.log。請核對輸出資料夾。"
    }
}

$summaryPath = Join-Path $OutputDir "summary.txt"
[IO.File]::WriteAllLines($summaryPath, $summary, (New-Object System.Text.UTF8Encoding $true))
Write-Host ""
Write-Host "======== 診斷總表 ========"
$summary | ForEach-Object { Write-Host $_ }
Write-Host ("總表已寫入 " + $summaryPath)
Write-Host "判讀："
Write-Host "1. 類別權重：先對每輪 loss，再看 classIoU[2] 與推論 predCount。訓練 classIoU 已上升但推論 predCount[2]=0，是推論路徑；兩邊都是 0，是訓練沒學到少數類。"
Write-Host "2. DETR：比較 dfine-color-cpu 與 dfine-color-cuda 的每輪 loss、logits／boxes 裝置、bestIoU。門檻仍是 0.3。"
Write-Host "3. 結束碼若是 -1073740791（0xC0000409），代表行程結束時崩潰，不是測試斷言本身。"
if ($scriptFailed) { exit 1 }
exit 0
