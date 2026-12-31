# 在任意 git worktree 跑 CPU 雙專案同時推論壓力測試。
# 不要在腳本裡 git checkout，也不要寫死只能從 D:\VzAiStudio 執行。
# 專案資料夾預設唯讀：只讀取，匯出與結果都寫到 -OutputDir。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\scripts\cpu_stress_2080ti.ps1 -OutputDir D:\runs\cpu-stress
# 可選：
#   -DurationMinutes 35          每一種設定、每一種隔離各跑幾分鐘（預設 35）
#   -Config All|Auto|CpuShare|Fixed4
#   -Isolation Both|InProc|Process
#   -Segment All|Auto|CpuShare|Fixed4|Report   分段執行；Report 只重產 REPORT.md
#   -ThreadProject / -RustProject  覆蓋預設專案路徑
#   -ThreadImages / -RustImages    覆蓋影像資料夾
#   -SkipBuild
#   -Warmup 3
param(
    [string]$OutputDir = "",
    [int]$DurationMinutes = 35,
    [ValidateSet("All", "Auto", "CpuShare", "Fixed4")]
    [string]$Config = "All",
    [ValidateSet("Both", "InProc", "Process")]
    [string]$Isolation = "Both",
    [ValidateSet("All", "Auto", "CpuShare", "Fixed4", "Report")]
    [string]$Segment = "All",
    [string]$ThreadProject = "D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229",
    [string]$RustProject = "D:\VzAiStudio\Projects\RedRust_2Stage_20261229",
    [string]$ThreadImages = "",
    [string]$RustImages = "",
    [string]$LibTorchDir = "",
    [switch]$SkipBuild,
    [int]$Warmup = 3
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\cpu-stress-2080ti"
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

function Find-ImageDir([string]$project, [string]$override) {
    if (-not [string]::IsNullOrWhiteSpace($override)) {
        if (-not (Test-Path $override)) { throw "找不到影像資料夾：$override" }
        return (Resolve-Path $override).Path
    }
    $candidates = @(
        (Join-Path $project "複驗影像_尺寸各異"),
        (Join-Path $project "複驗影像"),
        (Join-Path $project "images"),
        (Join-Path $project "Images"),
        (Join-Path $project "測試影像")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return (Resolve-Path $c).Path }
    }
    $hit = Get-ChildItem -Path $project -Directory -ErrorAction SilentlyContinue |
        Where-Object {
            @(Get-ChildItem $_.FullName -File -Include *.bmp, *.png, *.jpg, *.jpeg -ErrorAction SilentlyContinue).Count -gt 0
        } |
        Select-Object -First 1
    if ($null -ne $hit) { return $hit.FullName }
    throw "在工程裡找不到影像資料夾：$project 。請用 -ThreadImages / -RustImages 指定。"
}

function Find-FlowCli {
    $rel = Join-Path $root "samples\VzAiStudio.FlowCli\bin\Release\net10.0\VzAiStudio.FlowCli.exe"
    if (Test-Path $rel) { return $rel }
    $dll = Join-Path $root "samples\VzAiStudio.FlowCli\bin\Release\net10.0\VzAiStudio.FlowCli.dll"
    if (Test-Path $dll) { return $dll }
    throw "找不到 Release FlowCli。請先建置，或拿掉 -SkipBuild。"
}

function Invoke-FlowCli([string[]]$cliArgs, [string]$logFile) {
    $exe = Find-FlowCli
    Write-Host ("FlowCli " + ($cliArgs -join " "))
    # Tee-Object 會把整段輸出寫進成功管線。若直接 return，結束碼會變成「整段 log + 數字」。
    # 這裡只把畫面與 log 送出去，函式本身只回傳整數結束碼。
    if ($exe.EndsWith(".dll")) {
        & dotnet $exe @cliArgs 2>&1 | Tee-Object -FilePath $logFile | Out-Host
    } else {
        & $exe @cliArgs 2>&1 | Tee-Object -FilePath $logFile | Out-Host
    }
    $code = 0
    if ($null -ne $LASTEXITCODE) { $code = [int]$LASTEXITCODE }
    return $code
}

function Export-SharedModels([string]$cacheDir, [string]$threadProject, [string]$rustProject) {
    # 原專案唯讀：只複製一次到輸出快取，再匯出 .vzmodel 給後續各段重用。
    New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
    $pairs = @(
        @{ Name = (Split-Path -Leaf $threadProject.TrimEnd('\', '/')); Project = $threadProject },
        @{ Name = (Split-Path -Leaf $rustProject.TrimEnd('\', '/')); Project = $rustProject }
    )
    foreach ($pair in $pairs) {
        $dest = Join-Path $cacheDir ("export\" + $pair.Name + ".vzmodel")
        if (Test-Path $dest) {
            Write-Host ("重用已匯出模型：" + $dest)
            continue
        }
        $existing = Join-Path $pair.Project "流程.vzmodel"
        if (Test-Path $existing) {
            New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
            Copy-Item -Force $existing $dest
            Write-Host ("已複製現成模型：" + $dest)
            continue
        }
        $found = @(Get-ChildItem -Path $pair.Project -Filter *.vzmodel -File -ErrorAction SilentlyContinue)
        if ($found.Count -gt 0) {
            New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
            Copy-Item -Force $found[0].FullName $dest
            Write-Host ("已複製現成模型：" + $dest)
            continue
        }
        Write-Host ("首次匯出：" + $pair.Name)
    }
}

function Read-SummaryLine([string]$jsonPath, [string]$model) {
    if (-not (Test-Path $jsonPath)) { return $null }
    $obj = Get-Content -Raw -Encoding UTF8 $jsonPath | ConvertFrom-Json
    return $obj.$model
}

if ($Segment -ne "Report") {
    if (-not (Test-Path $ThreadProject)) { throw "找不到牙傷工程（唯讀來源）：$ThreadProject" }
    if (-not (Test-Path $RustProject)) { throw "找不到紅鏽工程（唯讀來源）：$RustProject" }
    $threadImg = Find-ImageDir $ThreadProject $ThreadImages
    $rustImg = Find-ImageDir $RustProject $RustImages

    if (-not $SkipBuild) {
        Write-Host "建置原生 CPU 與方案 Release…"
        $nativeBuild = Join-Path $root "build\native-cpu"
        $cmakeArgs = @(
            "-S", (Join-Path $root "src\VzAiStudio.Native"),
            "-B", $nativeBuild,
            "-DVZ_WITH_LIBTORCH=ON"
        )
        if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) {
            $cmakeArgs += "-DVZ_LIBTORCH_DIR=$LibTorchDir"
        }
        cmake @cmakeArgs
        if ($LASTEXITCODE -ne 0) { throw "原生 CMake 設定失敗。" }
        cmake --build $nativeBuild --config Release
        if ($LASTEXITCODE -ne 0) { throw "原生建置失敗。" }
        dotnet build (Join-Path $root "VzAiStudio.sln") -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "方案建置失敗。" }
        dotnet build (Join-Path $root "samples\VzAiStudio.FlowCli\VzAiStudio.FlowCli.csproj") -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "FlowCli 建置失敗。" }
    }

    $configs = @()
    if ($Config -eq "All" -or $Segment -eq "All") {
        if ($Segment -eq "All" -or $Segment -eq "Auto") { $configs += @{ Name = "auto"; Threads = "auto" } }
        if ($Segment -eq "All" -or $Segment -eq "CpuShare") { $configs += @{ Name = "cpushare"; Threads = "cpushare" } }
        if ($Segment -eq "All" -or $Segment -eq "Fixed4") { $configs += @{ Name = "fixed4"; Threads = "4" } }
    } else {
        if ($Config -eq "Auto") { $configs += @{ Name = "auto"; Threads = "auto" } }
        if ($Config -eq "CpuShare") { $configs += @{ Name = "cpushare"; Threads = "cpushare" } }
        if ($Config -eq "Fixed4") { $configs += @{ Name = "fixed4"; Threads = "4" } }
    }
    if ($Segment -eq "Auto") { $configs = @(@{ Name = "auto"; Threads = "auto" }) }
    if ($Segment -eq "CpuShare") { $configs = @(@{ Name = "cpushare"; Threads = "cpushare" }) }
    if ($Segment -eq "Fixed4") { $configs = @(@{ Name = "fixed4"; Threads = "4" }) }

    $isolations = @()
    if ($Isolation -eq "Both" -or $Isolation -eq "InProc") { $isolations += "inproc" }
    if ($Isolation -eq "Both" -or $Isolation -eq "Process") { $isolations += "process" }

    $durationSec = [Math]::Max(1, $DurationMinutes) * 60
    $modelCache = Join-Path $OutputDir "_model_cache"
    Export-SharedModels $modelCache $ThreadProject $RustProject
    $script:WorstExit = 0
    foreach ($cfg in $configs) {
        foreach ($iso in $isolations) {
            $runDir = Join-Path $OutputDir ($cfg.Name + "-" + $iso)
            New-Item -ItemType Directory -Force -Path $runDir | Out-Null
            $log = Join-Path $runDir "stress.log"
            Write-Host ""
            Write-Host ("==== " + $cfg.Name + " / " + $iso + " / " + $DurationMinutes + " 分鐘 ====")
            $code = Invoke-FlowCli @(
                "stress",
                "--project", $ThreadProject, "--images", $threadImg,
                "--project", $RustProject, "--images", $rustImg,
                "--out", $runDir,
                "--model-cache", $modelCache,
                "--device", "cpu",
                "--threads", $cfg.Threads,
                "--isolation", $iso,
                "--duration", "$durationSec",
                "--warmup", "$Warmup",
                "--compare-sample", "32"
            ) $log
            $codeText = ([int]$code).ToString()
            [IO.File]::WriteAllText((Join-Path $runDir "exitcode.txt"), $codeText, (New-Object System.Text.UTF8Encoding $false))
            Write-Host ("結束碼=" + $codeText)
            if ([int]$code -ne 0) {
                if ($script:WorstExit -eq 0 -or [int]$code -gt $script:WorstExit) {
                    $script:WorstExit = [int]$code
                }
            }
        }
    }
}

# 產生繁中總表。即使分段跑，也會掃 OutputDir 既有結果。
$report = Join-Path $OutputDir "REPORT.md"
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("# CPU 雙專案同時推論壓力測試總表")
$lines.Add("")
$lines.Add("產出時間：" + (Get-Date).ToString("yyyy-MM-dd HH:mm:ss"))
$lines.Add("倉庫：" + $root)
$lines.Add("HEAD：" + (git rev-parse HEAD))
$lines.Add("分支：" + (git rev-parse --abbrev-ref HEAD))
$lines.Add("牙傷工程（唯讀）：" + $ThreadProject)
$lines.Add("紅鏽工程（唯讀）：" + $RustProject)
$lines.Add("每段時間：" + $DurationMinutes + " 分鐘")
$lines.Add("")
$lines.Add("速度目標：CPU 單次 ≤ 150 ms。硬性規定：任何一次超過 1000 ms 都不接受，驗收看最大值。")
$lines.Add("")
$lines.Add("| 設定 | 隔離 | 模型 | 樣本 | 平均 ms | P50 | P95 | P99 | 最大 ms | 超過 150 | 超過 1000 | 結束碼 | 一致性 | 記憶體 |")
$lines.Add("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |")

Get-ChildItem $OutputDir -Directory | ForEach-Object {
    $name = $_.Name
    if ($name -notmatch "^(auto|cpushare|fixed4)-(inproc|process)$") { return }
    $jsonPath = Join-Path $_.FullName "stress.json"
    $exitPath = Join-Path $_.FullName "exitcode.txt"
    $code = ""
    if (Test-Path $exitPath) {
        $raw = (Get-Content $exitPath -Raw).Trim()
        # 舊結果可能把整段 log 寫進結束碼欄；只取最後一個整數。
        if ($raw -match '(-?\d+)\s*$') { $code = $Matches[1] } else { $code = $raw }
    }
    $compare = Join-Path $_.FullName "compare.csv"
    $mismatch = "未比對"
    if (Test-Path $compare) {
        $bad = @(Import-Csv $compare | Where-Object { $_.match -eq "0" })
        $mismatch = if ($bad.Count -eq 0) { "一致" } else { "不一致 " + $bad.Count + " 張" }
    }
    $mem = "見 resource.csv"
    $res = Join-Path $_.FullName "resource.csv"
    if (Test-Path $res) {
        $rows = @(Import-Csv $res)
        if ($rows.Count -ge 2) {
            $first = [double]$rows[0].private_mb
            $last = [double]$rows[-1].private_mb
            $mem = ("{0:N1} → {1:N1} MB" -f $first, $last)
        }
    }
    if (Test-Path $jsonPath) {
        $obj = Get-Content -Raw -Encoding UTF8 $jsonPath | ConvertFrom-Json
        foreach ($prop in $obj.PSObject.Properties) {
            $v = $prop.Value
            if ($null -eq $v) { continue }
            if (-not ($v.PSObject.Properties.Name -contains "maxMs") -and -not ($v.PSObject.Properties.Name -contains "MaxMs")) { continue }
            $max = if ($null -ne $v.maxMs) { $v.maxMs } else { $v.MaxMs }
            $mean = if ($null -ne $v.meanMs) { $v.meanMs } else { $v.MeanMs }
            $p50 = if ($null -ne $v.p50Ms) { $v.p50Ms } else { $v.P50Ms }
            $p95 = if ($null -ne $v.p95Ms) { $v.p95Ms } else { $v.P95Ms }
            $p99 = if ($null -ne $v.p99Ms) { $v.p99Ms } else { $v.P99Ms }
            $count = if ($null -ne $v.count) { $v.count } else { $v.Count }
            $o150 = if ($null -ne $v.over150Count) { $v.over150Count } else { $v.Over150Count }
            $o1000 = if ($null -ne $v.over1000Count) { $v.over1000Count } else { $v.Over1000Count }
            $lines.Add(("| {0} | {1} | {2} | {3} | {4:N2} | {5:N2} | {6:N2} | {7:N2} | {8:N2} | {9} | {10} | {11} | {12} | {13} |" -f `
                ($name.Split("-")[0]), ($name.Split("-")[1]), $prop.Name, $count, $mean, $p50, $p95, $p99, $max, $o150, $o1000, $code, $mismatch, $mem))
        }
    } else {
        $lines.Add("| $($name) |  |  |  |  |  |  |  |  |  |  | $code | $mismatch | $mem |")
    }
}

$lines.Add("")
$lines.Add("## 判讀")
$lines.Add("")
$lines.Add("- 驗收以各模型「最大 ms」為準，任何一次超過 1000 ms 即不合格。")
$lines.Add("- 超過 150 ms 的次數用來對照速度目標，不是硬性失敗條件。")
$lines.Add("- 獨立行程 + auto 時，每個行程可能各自開滿核心，容易超額訂閱；請對照 cpushare 與固定 4 執行緒。")
$lines.Add("- 一致性欄列出同時跑與單獨跑的 OK/NG、個體數、缺陷框是否相同。")
$lines.Add("- 記憶體欄是 resource.csv 的頭尾私有記憶體；若整晚持續上升，請看該檔趨勢。")
$lines.Add("")
$lines.Add("詳細 CSV 與 log 在各子資料夾：stress.csv、per-minute-max.csv、resource.csv、compare.csv、stress.log。超過 1000 ms 會另寫 spike-*.log，內含 GC 次數、暫停時間與執行緒數。")
$lines.Add("共用模型快取在 _model_cache；原專案只讀，不會被寫入。")

[IO.File]::WriteAllLines($report, $lines, (New-Object System.Text.UTF8Encoding $true))
Write-Host ("總表已寫入 " + $report)

# 報告寫完後仍須把最差結束碼交回呼叫端。先前只寫 exitcode.txt，腳本本身卻以 0 結束。
$finalExit = 0
if (Get-Variable -Name WorstExit -Scope Script -ErrorAction SilentlyContinue) {
    $finalExit = [int]$script:WorstExit
}
if ($finalExit -eq 0) {
    Get-ChildItem $OutputDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        $exitPath = Join-Path $_.FullName "exitcode.txt"
        if (-not (Test-Path $exitPath)) { return }
        $raw = (Get-Content $exitPath -Raw).Trim()
        if ($raw -match '(-?\d+)\s*$') {
            $c = [int]$Matches[1]
            if ($c -ne 0 -and ($finalExit -eq 0 -or $c -gt $finalExit)) { $finalExit = $c }
        }
    }
}
Write-Host ("腳本結束碼=" + $finalExit)
exit $finalExit
