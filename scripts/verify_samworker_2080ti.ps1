# 在 RTX 2080 Ti 實機驗證 SAM worker 是否真正使用 CUDA 12.8。
# 用法（先完成 Release 建置）：
#   powershell -ExecutionPolicy Bypass -File .\scripts\verify_samworker_2080ti.ps1
# 可選參數：
#   -AppOut   App 輸出目錄，預設 src\VzAiStudio.App\bin\Release\net10.0-windows
#   -Models   SAM 權重目錄，預設 %LOCALAPPDATA%\VzAiStudio\models\sam
#   -LimitMs  單次耗時上限，預設 1000

param(
    [string]$AppOut = "",
    [string]$Models = "",
    [int]$LimitMs = 1000
)

$ErrorActionPreference = "Stop"
$failed = $false

function Write-Fail([string]$Message) {
    Write-Host ("失敗：" + $Message) -ForegroundColor Red
    $script:failed = $true
}

$repo = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($AppOut)) {
    $AppOut = Join-Path $repo "src\VzAiStudio.App\bin\Release\net10.0-windows"
}
if ([string]::IsNullOrWhiteSpace($Models)) {
    $Models = Join-Path $env:LOCALAPPDATA "VzAiStudio\models\sam"
}

$workerExe = Join-Path $AppOut "sam-worker\VzAiStudio.SamWorker.exe"
if (-not (Test-Path -LiteralPath $workerExe)) {
    $workerExe = Join-Path $AppOut "VzAiStudio.SamWorker.exe"
}
if (-not (Test-Path -LiteralPath $workerExe)) {
    throw "找不到 SAM worker：$workerExe。請先以 Release 建置方案。"
}
if (-not (Test-Path -LiteralPath (Join-Path $Models "sam.json"))) {
    throw "找不到 sam.json：$Models"
}

Write-Host "Worker：$workerExe"
Write-Host "模型：$Models"

$pipeName = "VzAiStudio.SamWorker.Verify." + [guid]::NewGuid().ToString("N")
$parentPid = $PID
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $workerExe
$psi.Arguments = "--pipe $pipeName --parent-pid $parentPid"
$psi.WorkingDirectory = Split-Path -Parent $workerExe
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardError = $true
$psi.RedirectStandardOutput = $true
$proc = [System.Diagnostics.Process]::Start($psi)
if ($null -eq $proc) { throw "無法啟動 SAM worker。" }
Write-Host ("已啟動 worker，pid " + $proc.Id)

function Read-Exact([System.IO.Stream]$Stream, [int]$Length) {
    $buf = New-Object byte[] $Length
    $offset = 0
    while ($offset -lt $Length) {
        $n = $Stream.Read($buf, $offset, $Length - $offset)
        if ($n -le 0) { throw "SAM worker 管道已關閉。" }
        $offset += $n
    }
    return $buf
}

function Write-Frame([System.IO.Stream]$Stream, [uint16]$Type, [uint32]$RequestId, [byte[]]$Payload) {
    if ($null -eq $Payload) { $Payload = [byte[]]@() }
    $header = New-Object byte[] 16
    [BitConverter]::GetBytes([uint32]0x57535A56).CopyTo($header, 0)
    [BitConverter]::GetBytes([uint16]1).CopyTo($header, 4)
    [BitConverter]::GetBytes($Type).CopyTo($header, 6)
    [BitConverter]::GetBytes([int]$Payload.Length).CopyTo($header, 8)
    [BitConverter]::GetBytes($RequestId).CopyTo($header, 12)
    $Stream.Write($header, 0, 16)
    if ($Payload.Length -gt 0) { $Stream.Write($Payload, 0, $Payload.Length) }
    $Stream.Flush()
}

function Read-Frame([System.IO.Stream]$Stream) {
    $header = Read-Exact $Stream 16
    $magic = [BitConverter]::ToUInt32($header, 0)
    if ($magic -ne 0x57535A56) { throw "協定 magic 不符。" }
    $type = [BitConverter]::ToUInt16($header, 6)
    $len = [BitConverter]::ToInt32($header, 8)
    $id = [BitConverter]::ToUInt32($header, 12)
    $payload = if ($len -gt 0) { Read-Exact $Stream $len } else { [byte[]]@() }
    return @{ Type = $type; RequestId = $id; Payload = $payload }
}

function Write-Int32([System.IO.MemoryStream]$Ms, [int]$Value) {
    $Ms.Write([BitConverter]::GetBytes($Value), 0, 4)
}
function Write-String([System.IO.MemoryStream]$Ms, [string]$Value) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($(if ($null -eq $Value) { "" } else { $Value }))
    Write-Int32 $Ms $bytes.Length
    if ($bytes.Length -gt 0) { $Ms.Write($bytes, 0, $bytes.Length) }
}
function Read-Int32([byte[]]$Payload, [ref]$Offset) {
    $v = [BitConverter]::ToInt32($Payload, $Offset.Value)
    $Offset.Value += 4
    return $v
}
function Read-Byte([byte[]]$Payload, [ref]$Offset) {
    $v = $Payload[$Offset.Value]
    $Offset.Value += 1
    return $v
}
function Read-String([byte[]]$Payload, [ref]$Offset) {
    $len = Read-Int32 $Payload $Offset
    if ($len -le 0) { return "" }
    $s = [System.Text.Encoding]::UTF8.GetString($Payload, $Offset.Value, $len)
    $Offset.Value += $len
    return $s
}
function Read-Bytes([byte[]]$Payload, [ref]$Offset) {
    $len = Read-Int32 $Payload $Offset
    if ($len -le 0) { return [byte[]]@() }
    $b = New-Object byte[] $len
    [Array]::Copy($Payload, $Offset.Value, $b, 0, $len)
    $Offset.Value += $len
    return $b
}
function Read-Single([byte[]]$Payload, [ref]$Offset) {
    $v = [BitConverter]::ToSingle($Payload, $Offset.Value)
    $Offset.Value += 4
    return $v
}
function Read-Double([byte[]]$Payload, [ref]$Offset) {
    $v = [BitConverter]::ToDouble($Payload, $Offset.Value)
    $Offset.Value += 8
    return $v
}

$pipe = $null
try {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", $pipeName, [System.IO.Pipes.PipeDirection]::InOut)
    $connected = $false
    for ($i = 0; $i -lt 100; $i++) {
        if ($proc.HasExited) { throw ("worker 啟動後立即結束：" + $proc.StandardError.ReadToEnd()) }
        try { $pipe.Connect(200); $connected = $true; break } catch { Start-Sleep -Milliseconds 50 }
    }
    if (-not $connected) { throw "具名管道連線逾時。" }

    $initMs = New-Object System.IO.MemoryStream
    Write-String $initMs $Models
    Write-Int32 $initMs 1   # CUDA
    Write-Int32 $initMs 0
    Write-Int32 $initMs 0
    Write-Frame $pipe 1 1 $initMs.ToArray()
    $initFrame = Read-Frame $pipe
    if ($initFrame.Type -ne 2) { throw "初始化回應種類不符。" }
    $off = 0
    $ok = (Read-Byte $initFrame.Payload ([ref]$off)) -ne 0
    $usedCuda = (Read-Byte $initFrame.Payload ([ref]$off)) -ne 0
    $device = Read-String $initFrame.Payload ([ref]$off)
    $err = Read-String $initFrame.Payload ([ref]$off)
    $dllCount = Read-Int32 $initFrame.Payload ([ref]$off)
    $dlls = @()
    for ($i = 0; $i -lt $dllCount; $i++) { $dlls += (Read-String $initFrame.Payload ([ref]$off)) }

    Write-Host ("裝置：" + $device)
    Write-Host "已載入 DLL："
    foreach ($dll in $dlls) { Write-Host ("  " + $dll) }

    if (-not $ok) { Write-Fail ("初始化失敗：" + $err) }
    if (-not $usedCuda) { Write-Fail "worker 沒有實際使用 CUDA。" }
    $cudaDll = $dlls | Where-Object { $_ -match "cudart64_12\.dll|onnxruntime_providers_cuda\.dll|nvcuda\.dll" }
    if (-not $cudaDll) { Write-Fail "沒有印出 CUDA 相關 DLL 路徑。" }
    $libtorch = $dlls | Where-Object { $_ -match "torch_cuda\.dll|c10_cuda\.dll|torch_cpu\.dll|c10\.dll" }
    if ($libtorch) { Write-Fail "worker 載入了 LibTorch DLL。" }

    # 狀態再查一次，確認常駐行程仍回報 CUDA。
    Write-Frame $pipe 5 2 ([byte[]]@())
    $statusFrame = Read-Frame $pipe
    if ($statusFrame.Type -ne 6) { throw "狀態回應種類不符。" }

    $width = 64
    $height = 48
    $rgb = New-Object byte[] ($width * $height * 3)
    for ($i = 0; $i -lt $rgb.Length; $i++) { $rgb[$i] = 40 }
    function New-PredictPayload {
        $ms = New-Object System.IO.MemoryStream
        Write-Int32 $ms $width
        Write-Int32 $ms $height
        Write-Int32 $ms $rgb.Length
        $ms.Write($rgb, 0, $rgb.Length)
        Write-Int32 $ms 1
        Write-Int32 $ms 32
        Write-Int32 $ms 24
        $ms.WriteByte(1)
        $ms.WriteByte(0)
        return $ms.ToArray()
    }

    function Invoke-Predict([uint32]$Id) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        Write-Frame $pipe 3 $Id (New-PredictPayload)
        $frame = Read-Frame $pipe
        $sw.Stop()
        if ($frame.Type -ne 4) { throw "預測回應種類不符。" }
        $o = 0
        $pok = (Read-Byte $frame.Payload ([ref]$o)) -ne 0
        $null = Read-Int32 $frame.Payload ([ref]$o)
        $null = Read-Int32 $frame.Payload ([ref]$o)
        $mask = Read-Bytes $frame.Payload ([ref]$o)
        $null = Read-Single $frame.Payload ([ref]$o)
        $null = Read-Double $frame.Payload ([ref]$o)
        $null = Read-Double $frame.Payload ([ref]$o)
        $total = Read-Double $frame.Payload ([ref]$o)
        $perr = Read-String $frame.Payload ([ref]$o)
        if (-not $pok) { throw ("預測失敗：" + $perr) }
        if ($mask.Length -ne ($width * $height)) { throw "遮罩尺寸不符。" }
        return @{ WallMs = $sw.Elapsed.TotalMilliseconds; WorkerMs = $total }
    }

    Write-Host "預熱 3 次…"
    for ($i = 1; $i -le 3; $i++) {
        $r = Invoke-Predict ([uint32](10 + $i))
        Write-Host ("  預熱 {0}：{1:N1} ms" -f $i, $r.WallMs)
    }

    Write-Host "連跑 100 次…"
    $times = New-Object System.Collections.Generic.List[double]
    $over = 0
    for ($i = 1; $i -le 100; $i++) {
        $r = Invoke-Predict ([uint32](20 + $i))
        $times.Add($r.WallMs)
        if ($r.WallMs -gt $LimitMs) {
            $over++
            Write-Fail ("第 {0} 次耗時 {1:N1} ms，超過 {2} ms。" -f $i, $r.WallMs, $LimitMs)
        }
    }
    $avg = ($times | Measure-Object -Average).Average
    $max = ($times | Measure-Object -Maximum).Maximum
    Write-Host ("平均耗時：{0:N1} ms" -f $avg)
    Write-Host ("最大耗時：{0:N1} ms" -f $max)
    Write-Host ("超過上限次數：{0}" -f $over)

    Write-Frame $pipe 7 999 ([byte[]]@())
    try { $null = Read-Frame $pipe } catch { }
}
finally {
    if ($null -ne $pipe) { $pipe.Dispose() }
    if ($null -ne $proc) {
        if (-not $proc.HasExited) {
            try { $proc.Kill() } catch { }
        }
        $null = $proc.WaitForExit(5000)
        if (-not $proc.HasExited) {
            Write-Fail ("worker 仍在執行，pid " + $proc.Id)
        } else {
            Write-Host ("worker 已結束，pid " + $proc.Id)
        }
        $proc.Dispose()
    }
}

if ($failed) {
    Write-Host "驗證失敗。" -ForegroundColor Red
    exit 1
}
Write-Host "驗證通過。" -ForegroundColor Green
exit 0
