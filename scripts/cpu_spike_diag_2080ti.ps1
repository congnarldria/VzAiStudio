# 在 8 核 Windows 機器上用短對照壓測分辨同行程 CPU 尖峰原因。
# 總時間控制在 60 分鐘內。原工程唯讀。
param(
    [string]$OutputDir = "",
    [string]$ThreadProject = "D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229",
    [string]$RustProject = "D:\VzAiStudio\Projects\RedRust_2Stage_20261229",
    [string]$ThreadImages = "",
    [string]$RustImages = "",
    [string]$LibTorchDir = "",
    [switch]$SkipBuild,
    [int]$Warmup = 3,
    [int]$DurationMinutes = 12
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\cpu-spike-diag-2080ti"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$stress = Join-Path $PSScriptRoot "cpu_stress_2080ti.ps1"
if (-not (Test-Path $stress)) { throw "找不到 $stress" }

$common = @{
    ThreadProject = $ThreadProject
    RustProject = $RustProject
    Warmup = $Warmup
    DurationMinutes = $DurationMinutes
    Isolation = "InProc"
    Segment = "Auto"
}
if (-not [string]::IsNullOrWhiteSpace($ThreadImages)) { $common.ThreadImages = $ThreadImages }
if (-not [string]::IsNullOrWhiteSpace($RustImages)) { $common.RustImages = $RustImages }
if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) { $common.LibTorchDir = $LibTorchDir }

$script:worst = 0
function Invoke-Case([string]$name, [hashtable]$extra, [hashtable]$envVars) {
    $caseDir = Join-Path $OutputDir $name
    New-Item -ItemType Directory -Force -Path $caseDir | Out-Null
    $old = @{}
    foreach ($k in $envVars.Keys) {
        $old[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
        [Environment]::SetEnvironmentVariable($k, [string]$envVars[$k], "Process")
    }
    try {
        Write-Host ""
        Write-Host ("==== 對照：" + $name + " ====")
        $params = $common.Clone()
        foreach ($k in $extra.Keys) { $params[$k] = $extra[$k] }
        $params.OutputDir = $caseDir
        # 壓測腳本以 Segment 決定實際執行的設定，必須與 Config 一致。
        $params.Segment = $params.Config
        & $stress @params
        $code = 0
        if ($null -ne $LASTEXITCODE) { $code = [int]$LASTEXITCODE }
        Write-Host ("對照 " + $name + " 結束碼=" + $code)
        if ($code -ne 0 -and ($script:worst -eq 0 -or $code -gt $script:worst)) { $script:worst = $code }
    }
    finally {
        foreach ($k in $envVars.Keys) {
            [Environment]::SetEnvironmentVariable($k, $old[$k], "Process")
        }
    }
}

$buildFlag = @{}
if ($SkipBuild) { $buildFlag.SkipBuild = $true }

Invoke-Case "01-auto-inproc" (@{ Config = "Auto" } + $buildFlag) @{}
Invoke-Case "02-cpushare-inproc" (@{ Config = "CpuShare"; SkipBuild = $true }) @{}
Invoke-Case "03-fixed4-inproc" (@{ Config = "Fixed4"; SkipBuild = $true }) @{}
Invoke-Case "04-auto-inproc-omp-active" (@{ Config = "Auto"; SkipBuild = $true }) @{
    OMP_WAIT_POLICY = "ACTIVE"
    KMP_BLOCKTIME = "200"
}

$summary = Join-Path $OutputDir "DIAG_SUMMARY.md"
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("# CPU 尖峰對照實驗摘要")
$lines.Add("")
$lines.Add("產出時間：" + (Get-Date).ToString("yyyy-MM-dd HH:mm:ss"))
$lines.Add("每段分鐘：" + $DurationMinutes)
$lines.Add("腳本結束碼：" + $script:worst)
$lines.Add("")
$lines.Add("請對各子資料夾的 REPORT.md、stress.csv 新增欄位與 spike-*.log 的 native_diag。")
$lines.Add("判讀順序：")
$lines.Add("1. 若 cacheLockWaitMs 或 stampMs 在尖峰時明顯上升，代表卡在快取鎖或權重檔戳記。")
$lines.Add("2. 若 nativeWallMs 遠大於 threadCpuMs，代表原生推論在等，而不是在算。")
$lines.Add("3. 若 atenThreads 與 ompThreads 不一致，代表 ATen 與 OpenMP 執行緒數沒有對齊。")
$lines.Add("4. 若只有 01 失敗、02／03 通過，代表 auto 與固定分配仍有差異，即使 intra 都顯示 4。")
$lines.Add("5. 若 04 明顯比 01 差，代表 OpenMP 主動自旋會造成尾部延遲。修正後預設應為 PASSIVE／KMP_BLOCKTIME=0。")
$lines.Add("6. 若 gc_pause_delta_ms 仍接近 0，就不要再把尖峰寫成 .NET GC。")
[IO.File]::WriteAllLines($summary, $lines, (New-Object System.Text.UTF8Encoding $true))
Write-Host ("摘要已寫入 " + $summary)
Write-Host ("對照腳本結束碼=" + $script:worst)
exit $script:worst
