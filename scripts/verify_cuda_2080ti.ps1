# RTX 2080 Ti 一次跑完的 CUDA 診斷腳本。
# 雲端無 GPU 時仍會逐項印出狀態與結束碼；有 nvcuda 時 CUDA 項失敗即停並印定位資訊。
# 用法：
#   powershell -ExecutionPolicy Bypass -File .\scripts\verify_cuda_2080ti.ps1
# 可選參數：
#   -LibTorchDir D:\third_party\libtorch
#   -SkipFullTests
#   -SkipBuild
#   -DetrWorkDir <資料夾>  DETR 自我測試工作目錄；未指定時維持原本預設路徑
param(
    [string]$LibTorchDir = "",
    [string]$NativeBuildDir = "",
    [string]$DetrWorkDir = "",
    [switch]$SkipFullTests,
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. (Join-Path $PSScriptRoot "native-build-helpers.ps1")

function Write-Item([string]$name, [string]$text) {
    Write-Host ""
    Write-Host ("==== " + $name + " ====")
    if (-not [string]::IsNullOrWhiteSpace($text)) { Write-Host $text }
}

function Write-Exit([string]$name, $code) {
    Write-Host ("結束碼[" + $name + "]=" + $code)
}

function Invoke-NativeJson([string]$exe, [string]$json, [int]$timeoutSeconds = 150) {
    # Windows PowerShell 5.1 直接呼叫原生 exe 時會吃掉 JSON 雙引號，改由 ProcessStartInfo 保留。
    # 非同步讀取並加上逾時，避免 DETR 卡住時腳本空等。
    $args = '"' + ($json -replace '"', '\"') + '"'
    $run = Invoke-ProcessWithTimeout -FileName $exe -Arguments $args -TimeoutSeconds $timeoutSeconds
    if (-not [string]::IsNullOrWhiteSpace($run.StdOut)) { Write-Host $run.StdOut }
    if (-not [string]::IsNullOrWhiteSpace($run.StdErr)) { Write-Host $run.StdErr }
    return $run.ExitCode
}

function Get-FileStamp([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return "缺少" }
    $item = Get-Item -LiteralPath $path
    $ver = ""
    try { $ver = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion } catch { }
    return ($path + " 大小=" + $item.Length + " 版本=" + $ver + " 時間=" + $item.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"))
}

if ([string]::IsNullOrWhiteSpace($LibTorchDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:VZ_LIBTORCH_DIR)) { $LibTorchDir = $env:VZ_LIBTORCH_DIR }
    elseif (Test-Path "D:\third_party\libtorch\lib") { $LibTorchDir = "D:\third_party\libtorch" }
    elseif (Test-Path "C:\third_party\libtorch-cpu\lib") { $LibTorchDir = "C:\third_party\libtorch-cpu" }
}
if ([string]::IsNullOrWhiteSpace($NativeBuildDir)) {
    if (Test-Path (Join-Path $LibTorchDir "lib\torch_cuda.lib")) {
        $NativeBuildDir = Join-Path $root "build\native-cuda"
    } else {
        $NativeBuildDir = Join-Path $root "build\native-cpu"
    }
}

$env:VZ_LIBTORCH_DIR = $LibTorchDir
$torchLib = Join-Path $LibTorchDir "lib"
if (Test-Path $torchLib) {
    $env:PATH = $torchLib + ";" + $env:PATH
}

$nvcuda = Join-Path $env:SystemRoot "System32\nvcuda.dll"
$hasGpu = Test-Path $nvcuda
$failed = 0

Write-Item "0. 環境" @"
HEAD=$(git rev-parse HEAD)
分支=$(git rev-parse --abbrev-ref HEAD)
LibTorch=$LibTorchDir
原生建置目錄=$NativeBuildDir
nvcuda=$(if ($hasGpu) { "存在 $nvcuda" } else { "不存在（CPU-only，不得崩潰）" })
CUBLAS_WORKSPACE_CONFIG 行程值=$($env:CUBLAS_WORKSPACE_CONFIG)
"@

if (-not $SkipBuild) {
    Write-Item "1. 建置" "開始原生與方案 Release 建置。CUDA LibTorch 會建到 build\native-cuda，方案建置優先複製這裡的 DLL。找不到 cmake 或產生器不符會立刻失敗。"
    try {
        $built = Invoke-NativeConfigureAndBuild -SourceDir (Join-Path $root "src\VzAiStudio.Native") -BuildDir $NativeBuildDir -LibTorchDir $LibTorchDir
        Write-Exit "cmake-configure" 0
        Write-Exit "cmake-build" 0
        Write-Host (Get-FileStamp $built.Dll)
        Assert-NativeDllMatchesSources -SourceDir (Join-Path $root "src\VzAiStudio.Native") -DllPath $built.Dll -RepoRoot $root | Out-Null
    } catch {
        Write-Host ("失敗：" + $_.Exception.Message)
        Write-Exit "cmake-build" 1
        exit 1
    }

    $buildStarted = Get-Date
    dotnet build (Join-Path $root "VzAiStudio.sln") -c Release --nologo
    $sln = $LASTEXITCODE
    Write-Exit "dotnet-sln" $sln
    if ($sln -ne 0) { exit 1 }
    dotnet build (Join-Path $root "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj") -c Release --nologo
    Write-Exit "classweight-build" $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { exit 1 }
    $copied = Join-Path $root "src\VzAiStudio.App\bin\Release\net10.0-windows\VzAiStudio.Native.dll"
    if (Test-Path -LiteralPath $copied) {
        $copiedStamp = (Get-Item -LiteralPath $copied).LastWriteTime
        $nativeStamp = (Get-Item -LiteralPath (Join-Path $NativeBuildDir "Release\VzAiStudio.Native.dll")).LastWriteTime
        if ($copiedStamp -lt $nativeStamp.AddSeconds(-2)) {
            Write-Host "失敗：App 輸出的 VzAiStudio.Native.dll 比本次新建檔舊，測試會用到舊 DLL。"
            exit 1
        }
    }
} else {
    $dll = Join-Path $NativeBuildDir "Release\VzAiStudio.Native.dll"
    try {
        Assert-NativeDllMatchesSources -SourceDir (Join-Path $root "src\VzAiStudio.Native") -DllPath $dll -RepoRoot $root | Out-Null
    } catch {
        Write-Host ("失敗：" + $_.Exception.Message)
        Write-Host "已指定 -SkipBuild，但 DLL 與目前版本不相符，本輪結果無效。"
        exit 1
    }
}

$appOut = Join-Path $root "src\VzAiStudio.App\bin\Release\net10.0-windows"
$cliOut = Join-Path $root "samples\VzAiStudio.FlowCli\bin\Release\net10.0"
$testOut = Join-Path $root "tests\VzAiStudio.Tests\bin\Release\net10.0-windows"
Write-Item "2. 輸出 DLL" @"
App Native: $(Get-FileStamp (Join-Path $appOut "VzAiStudio.Native.dll"))
FlowCli Native: $(Get-FileStamp (Join-Path $cliOut "VzAiStudio.Native.dll"))
Tests Native: $(Get-FileStamp (Join-Path $testOut "VzAiStudio.Native.dll"))
App onnxruntime.dll: $(Get-FileStamp (Join-Path $appOut "onnxruntime.dll"))
App onnxruntime_providers_shared.dll: $(Get-FileStamp (Join-Path $appOut "onnxruntime_providers_shared.dll"))
repo native-cuda: $(Get-FileStamp (Join-Path $root "build\native-cuda\Release\VzAiStudio.Native.dll"))
repo native-cpu: $(Get-FileStamp (Join-Path $root "build\native-cpu\Release\VzAiStudio.Native.dll"))
legacy vz-native-build: $(Get-FileStamp "D:\third_party\vz-native-build\Release\VzAiStudio.Native.dll")
"@
if (-not (Test-Path (Join-Path $appOut "VzAiStudio.Native.dll"))) { Write-Host "失敗：App 輸出沒有 VzAiStudio.Native.dll"; $failed++ }
if (-not (Test-Path (Join-Path $cliOut "VzAiStudio.Native.dll"))) { Write-Host "失敗：FlowCli 輸出沒有 VzAiStudio.Native.dll"; $failed++ }
if (-not (Test-Path (Join-Path $testOut "VzAiStudio.Native.dll"))) { Write-Host "失敗：Tests 輸出沒有 VzAiStudio.Native.dll"; $failed++ }
if (-not (Test-Path (Join-Path $appOut "onnxruntime.dll"))) { Write-Host "失敗：App 輸出根目錄沒有 onnxruntime.dll"; $failed++ }

if (-not $SkipFullTests) {
    Write-Item "3. 完整測試" "無 nvcuda 時也必須跑完且不崩潰"
    $suites = @(
        "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj",
        "tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj",
        "tests\VzAiStudio.YoloTests\VzAiStudio.YoloTests.csproj",
        "tests\VzAiStudio.HeadlessTests\VzAiStudio.HeadlessTests.csproj",
        "tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj",
        "tests\VzAiStudio.CpuShare.Tests\VzAiStudio.CpuShare.Tests.csproj"
    )
    foreach ($suite in $suites) {
        dotnet test (Join-Path $root $suite) -c Release --nologo --no-build
        $code = $LASTEXITCODE
        Write-Exit $suite $code
        if ($code -ne 0) { $failed++ }
    }
}

Write-Item "4. CUBLAS 與原生探測" "呼叫 vz_prepare_cuda_runtime 與診斷 API，核對 CRT getenv 是否看得到 :4096:8"
$probeDll = Join-Path $appOut "VzAiStudio.Native.dll"
if (-not (Test-Path $probeDll)) { $probeDll = Join-Path $NativeBuildDir "Release\VzAiStudio.Native.dll" }
$diagCs = @"
using System;
using System.Runtime.InteropServices;
public static class VzCudaDiag {
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern bool SetDllDirectory(string p);
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int vz_prepare_cuda_runtime();
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int vz_release_cuda_runtime();
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int vz_cuda_runtime_diagnostics(out IntPtr json);
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int vz_probe_device(out IntPtr json);
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void vz_free_string(IntPtr p);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr getenv(string name);
    public static string Ptr(IntPtr p) { return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p); }
    // 直接結束本行程、略過 DLL 卸載。PowerShell 行程內載過 LibTorch CUDA 後，正常結束會在 ucrtbase 以 0xC0000409 中止。
    [DllImport("kernel32")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] public static extern bool TerminateProcess(IntPtr h, uint code);
}
"@
try { Add-Type -TypeDefinition $diagCs -ErrorAction Stop } catch { Write-Host "Add-Type：$($_.Exception.Message)" }
try {
    [VzCudaDiag]::SetDllDirectory($torchLib) | Out-Null
    $env:PATH = (Split-Path $probeDll) + ";" + $torchLib + ";" + $env:PATH
    [VzCudaDiag]::vz_prepare_cuda_runtime() | Out-Null
    $p = [IntPtr]::Zero
    [VzCudaDiag]::vz_cuda_runtime_diagnostics([ref]$p) | Out-Null
    $diag = [VzCudaDiag]::Ptr($p)
    if ($p -ne [IntPtr]::Zero) { [VzCudaDiag]::vz_free_string($p) }
    Write-Host "診斷JSON=$diag"
    $crt = [VzCudaDiag]::Ptr([VzCudaDiag]::getenv("CUBLAS_WORKSPACE_CONFIG"))
    Write-Host "CRT getenv CUBLAS_WORKSPACE_CONFIG=$crt"
    Write-Host "Win32 CUBLAS_WORKSPACE_CONFIG=$($env:CUBLAS_WORKSPACE_CONFIG)"
    if ($crt -ne ":4096:8") {
        Write-Host "失敗：CRT getenv 看不到 :4096:8。YOLO BN 決定性演算法會在 2080 Ti 上以 0xC0000409 結束。"
        Write-Host "請核對診斷 JSON 的 cublasWin32／cublasCrt，以及已載入 cublas 完整路徑。"
        $failed++
    }
    $q = [IntPtr]::Zero
    $prc = [VzCudaDiag]::vz_probe_device([ref]$q)
    $probeJson = [VzCudaDiag]::Ptr($q)
    if ($q -ne [IntPtr]::Zero) { [VzCudaDiag]::vz_free_string($q) }
    Write-Host "probe結束碼=$prc JSON=$probeJson"
    Write-Exit "probe" $prc
    if ($prc -ne 0) { $failed++ }
    if ($hasGpu -and ($probeJson -notmatch '"cudaAvailable":true')) {
        Write-Host "失敗：有 nvcuda 但探測不到 CUDA。請核對 torch_cuda.dll 與 cudart 完整路徑。"
        $failed++
    }
    if (-not $hasGpu) {
        Write-Host "無 nvcuda：探測應回報 CUDA 不可用，且行程不可崩潰。"
    }
} catch {
    Write-Host "失敗：原生探測例外 $($_.Exception.Message)"
    Write-Host "Native.dll=$probeDll"
    Write-Host "PATH 前段=$($env:PATH.Substring(0, [Math]::Min(240, $env:PATH.Length)))"
    $failed++
}

Write-Item "5. YOLO BN" "有 GPU 時跑 CUDA；無 GPU 時跑 CPU 對照，不得 0xC0000409"
$yoloWork = Join-Path $env:TEMP "vz-2080ti-yolo-bn"
New-Item -ItemType Directory -Force -Path $yoloWork | Out-Null
$yoloDevice = if ($hasGpu) { "cuda" } else { "cpu" }
$yoloModels = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\yolo"
if (-not [string]::IsNullOrWhiteSpace($env:VZ_YOLO_MODELS_DIR)) { $yoloModels = $env:VZ_YOLO_MODELS_DIR }
Write-Host "YOLO models=$yoloModels device=$yoloDevice"
$bnCs = @"
using System;
using System.Runtime.InteropServices;
public static class VzYoloBn {
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int vz_run_detection_self_test([MarshalAs(UnmanagedType.LPUTF8Str)] string work, out IntPtr json);
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr vz_get_last_error();
    [DllImport("VzAiStudio.Native.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void vz_free_string(IntPtr p);
}
"@
try { Add-Type -TypeDefinition $bnCs -ErrorAction SilentlyContinue } catch { }
try {
    $payload = '{"workDir":"' + ($yoloWork -replace '\\','\\') + '","device":"' + $yoloDevice + '","yolo":true,"bnEval":true}'
    $jp = [IntPtr]::Zero
    $yrc = [VzYoloBn]::vz_run_detection_self_test($payload, [ref]$jp)
    $yjson = if ($jp -eq [IntPtr]::Zero) { "" } else { [Runtime.InteropServices.Marshal]::PtrToStringAnsi($jp) }
    if ($jp -ne [IntPtr]::Zero) { [VzYoloBn]::vz_free_string($jp) }
    $yerr = [Runtime.InteropServices.Marshal]::PtrToStringAnsi([VzYoloBn]::vz_get_last_error())
    Write-Host "YOLO BN JSON=$yjson"
    Write-Host "YOLO BN last_error=$yerr"
    Write-Exit "yolo-bn" $yrc
    try { [VzCudaDiag]::vz_release_cuda_runtime() | Out-Null } catch { }
    if ($hasGpu -and $yrc -ne 0) {
        Write-Host "失敗：YOLO BN CUDA 未通過。請核對 CRT CUBLAS、已載入 cublas 路徑、以及 Native.dll 是否為本次新建。"
        try {
            $p2 = [IntPtr]::Zero
            [VzCudaDiag]::vz_cuda_runtime_diagnostics([ref]$p2) | Out-Null
            Write-Host ("失敗定位 診斷JSON=" + [VzCudaDiag]::Ptr($p2))
            if ($p2 -ne [IntPtr]::Zero) { [VzCudaDiag]::vz_free_string($p2) }
            Write-Host ("失敗定位 CRT CUBLAS=" + [VzCudaDiag]::Ptr([VzCudaDiag]::getenv("CUBLAS_WORKSPACE_CONFIG")))
        } catch { }
        $failed++
    }
} catch {
    Write-Host "YOLO BN 呼叫例外：$($_.Exception.Message)"
    if ($hasGpu) { $failed++ }
}

Write-Item "6. DETR 自我測試" "JSON 指定 device 後不得再回報未偵測到 CUDA；CUDA 推論不得出現 pos_embed 留在 CPU。非同步讀取。有 GPU 時上限 150 秒；無 GPU 的 CPU 自我測試較慢，上限 900 秒，仍不可無限等待。"
$detrExe = Join-Path $NativeBuildDir "Release\vz_detr_self_test.exe"
# 未指定時維持原本預設：有 D: 用 D:\VzAiStudio_runs\detr-cuda，否則用 TEMP。
$detrWork = $DetrWorkDir
if ([string]::IsNullOrWhiteSpace($detrWork)) {
    $detrWork = "D:\VzAiStudio_runs\detr-cuda"
    if (-not (Test-Path "D:\")) { $detrWork = Join-Path $env:TEMP "vz-2080ti-detr" }
}
New-Item -ItemType Directory -Force -Path $detrWork | Out-Null
$detrModels = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\detr"
if (-not [string]::IsNullOrWhiteSpace($env:VZ_DETR_MODELS_DIR)) { $detrModels = $env:VZ_DETR_MODELS_DIR }
$detrDevice = if ($hasGpu) { "cuda" } else { "cpu" }
$detrTimeout = if ($hasGpu) { 150 } else { 900 }
Write-Host "detrExe=$detrExe workDir=$detrWork models=$detrModels device=$detrDevice timeoutSeconds=$detrTimeout"
if (Test-Path $detrExe) {
    $jsonArg = '{"workDir":"' + ($detrWork -replace '\\','\\') + '","modelsDir":"' + ($detrModels -replace '\\','\\') + '","device":"' + $detrDevice + '","timeoutSeconds":' + $detrTimeout + '}'
    Write-Host "DETR JSON=$jsonArg"
    try {
        $drc = Invoke-NativeJson $detrExe $jsonArg $detrTimeout
        Write-Exit "detr-self-test" $drc
        if ($hasGpu -and $drc -ne 0) {
            Write-Host "失敗：DETR CUDA 自我測試未通過。請看上方 CUDA診斷 JSON 的 cudaAvailable、torch_cuda 路徑，以及錯誤是否仍含 pos_embed／裝置不一致。"
            Write-Host "失敗定位：請核對自我測試輸出裡的張量裝置（cuda:0 對 cpu）、pos_embed，以及已載入 torch_cuda.dll 完整路徑。"
            $failed++
        }
    } catch {
        Write-Host ("失敗：DETR 自我測試逾時或無法啟動：" + $_.Exception.Message)
        Write-Exit "detr-self-test" 1
        $failed++
    }
} else {
    Write-Host "找不到 $detrExe"
    if ($hasGpu) { $failed++ }
}

Write-Item "7. sam.json 巢狀格式" "讀取器必須接受 vzsam 巢狀清單"
dotnet test (Join-Path $root "tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj") -c Release --nologo --no-build --filter "FullyQualifiedName~Probe_AcceptsNestedVzsamManifestAndFlatManifest"
$src = $LASTEXITCODE
Write-Exit "sam-json" $src
if ($src -ne 0) { $failed++ }

Write-Item "8. SAM 獨立行程與同行程" @"
有 GPU 時：
  - 另開尚未載入 LibTorch 的行程做 SAM，狀態列應顯示 CUDA 12.8 與實際裝置。
  - 不可因為 SamCudaRuntime 預載 LibTorch 12.6 而退回 CPU。
  - 同一工作站行程若已跑過 LibTorch CUDA，SAM 應以繁中說明退回 CPU，結束碼 0，不可 Error 127。
無 GPU 時：SAM 必須走 CPU，不得因缺少 onnxruntime.dll 以 0xE0434352 崩潰。
App 啟動後請核對 studio.log 是否印出 Native／onnxruntime 的完整路徑、大小與版本。
sam-cuda=$([IO.Path]::Combine($env:LOCALAPPDATA, 'VzAiStudio\runtime\sam-cuda'))
sam.json=$([IO.Path]::Combine($env:LOCALAPPDATA, 'VzAiStudio\models\sam\sam.json'))
"@

Write-Item "9. 總結" ("失敗項數=" + $failed)
# 先同步 CUDA，再結束 PowerShell。否則行程卸載 Native／torch_cuda 時可能 0xC0000409，總表只看到崩潰碼。
try { [VzCudaDiag]::vz_release_cuda_runtime() | Out-Null } catch { Write-Host ("CUDA 結束同步略過：" + $_.Exception.Message) }
# 已證實（Windows 事件記錄 1000／1001）：0xC0000409 是執行本腳本的 powershell.exe 在 ucrtbase.dll 中止，
# 發生在總表寫完後、行程卸載 Native／torch_cuda 時，不是測試本身失敗。
# 因此清空輸出後直接以 TerminateProcess 傳回真正結果（0 或 1），略過會崩潰的 DLL 卸載。
$exitCode = 0
if ($failed -ne 0) { $exitCode = 1 }
try { [Console]::Out.Flush(); [Console]::Error.Flush() } catch { }
try { [VzCudaDiag]::TerminateProcess([VzCudaDiag]::GetCurrentProcess(), [uint32]$exitCode) | Out-Null } catch { Write-Host ("直接結束行程失敗，改用一般結束：" + $_.Exception.Message) }
exit $exitCode