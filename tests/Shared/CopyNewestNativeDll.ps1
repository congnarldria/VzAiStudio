param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [Parameter(Mandatory = $true)][string]$Configuration,
    [Parameter(Mandatory = $true)][string]$RepoRoot
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($OutDir)) { exit 0 }

# 只從 repo 內建置目錄挑選。舊的 D:\third_party\vz-native-build 絕不可覆蓋 repo 新建的 DLL。
$repoCandidates = @(
    (Join-Path $RepoRoot "build\native-cuda\$Configuration\VzAiStudio.Native.dll"),
    (Join-Path $RepoRoot "build\native-cuda\Release\VzAiStudio.Native.dll"),
    (Join-Path $RepoRoot "build\native-cpu\$Configuration\VzAiStudio.Native.dll"),
    (Join-Path $RepoRoot "build\native-cpu\Release\VzAiStudio.Native.dll"),
    (Join-Path $RepoRoot "build\native\$Configuration\VzAiStudio.Native.dll"),
    (Join-Path $RepoRoot "build\native\Release\VzAiStudio.Native.dll")
)

$legacyCandidates = @(
    "D:\third_party\vz-native-build\$Configuration\VzAiStudio.Native.dll",
    "D:\third_party\vz-native-build\Release\VzAiStudio.Native.dll",
    "D:\third_party\vz-native-build\Debug\VzAiStudio.Native.dll"
)

function Get-NewestExisting([string[]]$paths) {
    $newest = $null
    foreach ($path in $paths) {
        if ([string]::IsNullOrWhiteSpace($path) -or -not (Test-Path -LiteralPath $path)) { continue }
        $item = Get-Item -LiteralPath $path
        if ($null -eq $newest -or $item.LastWriteTimeUtc -gt $newest.LastWriteTimeUtc) {
            $newest = $item
        }
    }
    return $newest
}

$chosen = Get-NewestExisting $repoCandidates
$sourceKind = "repo"
if ($null -eq $chosen) {
    $outDll = Join-Path $OutDir "VzAiStudio.Native.dll"
    if (Test-Path -LiteralPath $outDll) { exit 0 }
    $chosen = Get-NewestExisting $legacyCandidates
    $sourceKind = "legacy-vz-native-build"
}

if ($null -eq $chosen) { exit 0 }

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$dest = Join-Path $OutDir "VzAiStudio.Native.dll"
if ($sourceKind -eq "legacy-vz-native-build" -and (Test-Path -LiteralPath $dest)) {
    exit 0
}
Copy-Item -Force $chosen.FullName $dest
