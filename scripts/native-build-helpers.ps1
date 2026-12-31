# 尋找 cmake、選擇本機 Visual Studio 產生器、失敗即停、核對新建 DLL 時間戳。
# 給 verify_cuda_2080ti.ps1、verify_nightly2_2080ti.ps1、build-native-cpu.ps1 共用。

function Get-VsWherePath {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"),
        (Join-Path $env:ProgramFiles "Microsoft Visual Studio\Installer\vswhere.exe")
    )
    foreach ($p in $candidates) {
        if ($p -and (Test-Path -LiteralPath $p)) { return $p }
    }
    return $null
}

function Find-CMakeExecutable {
    $cmd = Get-Command cmake -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source)) {
        return $cmd.Source
    }
    $vswhere = Get-VsWherePath
    if ($vswhere) {
        $installs = & $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        foreach ($root in @($installs)) {
            if ([string]::IsNullOrWhiteSpace($root)) { continue }
            $bundled = Join-Path $root "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
            if (Test-Path -LiteralPath $bundled) { return $bundled }
        }
    }
    $fallbacks = @(
        "C:\Program Files\CMake\bin\cmake.exe",
        "C:\Program Files (x86)\CMake\bin\cmake.exe"
    )
    foreach ($p in $fallbacks) {
        if (Test-Path -LiteralPath $p) { return $p }
    }
    throw "找不到 cmake。PATH 沒有 cmake，也無法用 vswhere 找到 Visual Studio 內附的 cmake。請安裝 CMake 或 VS C++ CMake 工具。"
}

function Get-CMakeHelpText([string]$cmakeExe) {
    $text = & $cmakeExe --help 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -and [string]::IsNullOrWhiteSpace($text)) {
        throw "無法執行 cmake --help：$cmakeExe"
    }
    return $text
}

function Get-VisualStudioCMakeGenerator([string]$cmakeExe) {
    $help = Get-CMakeHelpText $cmakeExe
    $vswhere = Get-VsWherePath
    $majors = New-Object System.Collections.Generic.List[int]
    if ($vswhere) {
        $versions = & $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion
        foreach ($ver in @($versions)) {
            if ([string]::IsNullOrWhiteSpace($ver)) { continue }
            $major = 0
            if ([int]::TryParse(($ver.Split(".")[0]), [ref]$major) -and $major -gt 0) {
                if (-not $majors.Contains($major)) { $majors.Add($major) }
            }
        }
    }
    $ordered = $majors | Sort-Object -Descending
    foreach ($major in $ordered) {
        $name = $null
        if ($major -ge 18) { $name = "Visual Studio 18 2026" }
        elseif ($major -eq 17) { $name = "Visual Studio 17 2022" }
        elseif ($major -eq 16) { $name = "Visual Studio 16 2019" }
        if ($name -and $help -match [regex]::Escape($name)) {
            return $name
        }
    }
    foreach ($name in @("Visual Studio 18 2026", "Visual Studio 17 2022", "Visual Studio 16 2019")) {
        if ($help -match [regex]::Escape($name)) { return $name }
    }
    throw "找不到可用的 Visual Studio CMake 產生器。本機 cmake 支援清單裡沒有 Visual Studio 18 2026／17 2022／16 2019。"
}

function Assert-NativeExit([string]$step, $code) {
    if ($null -eq $code -or $code -ne 0) {
        throw ($step + " 失敗，結束碼=" + $code)
    }
}

function Invoke-NativeConfigureAndBuild {
    param(
        [string]$SourceDir,
        [string]$BuildDir,
        [string]$LibTorchDir
    )
    $cmake = Find-CMakeExecutable
    $generator = Get-VisualStudioCMakeGenerator $cmake
    Write-Host ("cmake=" + $cmake)
    Write-Host ("產生器=" + $generator)
    $cache = Join-Path $BuildDir "CMakeCache.txt"
    if (Test-Path -LiteralPath $cache) {
        $cacheText = [IO.File]::ReadAllText($cache)
        if ($cacheText -notmatch [regex]::Escape("CMAKE_GENERATOR:INTERNAL=" + $generator)) {
            Write-Host "既有 CMake 快取的產生器與本機不符，清除後重設。"
            Remove-Item -LiteralPath $cache -Force
            $cmakeFiles = Join-Path $BuildDir "CMakeFiles"
            if (Test-Path -LiteralPath $cmakeFiles) {
                Remove-Item -LiteralPath $cmakeFiles -Recurse -Force
            }
        }
    }
    $started = Get-Date
    $cfgArgs = @("-S", $SourceDir, "-B", $BuildDir, "-G", $generator, "-A", "x64")
    if (-not [string]::IsNullOrWhiteSpace($LibTorchDir)) {
        $cfgArgs += "-DVZ_LIBTORCH_DIR=$LibTorchDir"
    }
    & $cmake @cfgArgs
    Assert-NativeExit "cmake-configure" $LASTEXITCODE
    & $cmake --build $BuildDir --config Release
    Assert-NativeExit "cmake-build" $LASTEXITCODE
    $dll = Join-Path $BuildDir "Release\VzAiStudio.Native.dll"
    if (-not (Test-Path -LiteralPath $dll)) {
        throw "建置後找不到 $dll"
    }
    $stamp = (Get-Item -LiteralPath $dll).LastWriteTime
    if ($stamp -lt $started.AddSeconds(-2)) {
        # 增量建置若判定已是最新，DLL 不會被重寫。只要沒有比 DLL 更新的原生原始碼，仍算本次建置有效。
        $newer = Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Include *.cpp,*.h,*.hpp,CMakeLists.txt -ErrorAction SilentlyContinue |
            Where-Object { $_.LastWriteTime -gt $stamp.AddSeconds(2) } |
            Select-Object -First 1
        if ($newer) {
            throw ("建置後 DLL 時間戳不是剛產生的：{0} 時間={1} 建置開始={2} 較新原始碼={3}" -f $dll, $stamp.ToString("yyyy-MM-dd HH:mm:ss"), $started.ToString("yyyy-MM-dd HH:mm:ss"), $newer.FullName)
        }
        Write-Host ("DLL 未重寫，但沒有比它更新的原生原始碼，視為本次建置有效：" + $stamp.ToString("yyyy-MM-dd HH:mm:ss"))
    }
    Write-Host ("新建 DLL=" + $dll + " 時間=" + $stamp.ToString("yyyy-MM-dd HH:mm:ss") + " 大小=" + (Get-Item -LiteralPath $dll).Length)
    return @{ CMake = $cmake; Generator = $generator; Dll = $dll; Started = $started }
}

function Invoke-ProcessWithTimeout {
    param(
        [string]$FileName,
        [string]$Arguments,
        [int]$TimeoutSeconds = 150
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FileName
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        # 非同步讀 stdout／stderr，避免同步 ReadToEnd 在緩衝塞滿或行程卡住時無限等待。
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
            try { $proc.Kill() } catch { }
            try { $proc.WaitForExit(5000) | Out-Null } catch { }
            throw ("行程超過 " + $TimeoutSeconds + " 秒仍未結束，已強制停止：" + $FileName)
        }
        if (-not $outTask.Wait(5000)) { throw "讀取標準輸出逾時。" }
        if (-not $errTask.Wait(5000)) { throw "讀取標準錯誤逾時。" }
        return @{
            ExitCode = $proc.ExitCode
            StdOut = $outTask.Result
            StdErr = $errTask.Result
        }
    }
    finally {
        if ($proc) { $proc.Dispose() }
    }
}
