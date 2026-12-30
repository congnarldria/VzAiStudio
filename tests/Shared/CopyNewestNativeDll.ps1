param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [Parameter(Mandatory = $true)][string]$Configuration,
    [Parameter(Mandatory = $true)][string]$RepoRoot
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($OutDir)) { exit 0 }

$candidates = @(
    (Join-Path $RepoRoot "build\native-cpu\Release\VzAiStudio.Native.dll"),
    "D:\third_party\vz-native-build\Release\VzAiStudio.Native.dll",
    (Join-Path $RepoRoot "src\VzAiStudio.App\bin\$Configuration\net10.0-windows\VzAiStudio.Native.dll"),
    "D:\third_party\vz-native-build\Debug\VzAiStudio.Native.dll"
)

$newest = $null
foreach ($path in $candidates) {
    if (-not (Test-Path $path)) { continue }
    $item = Get-Item $path
    if ($null -eq $newest -or $item.LastWriteTimeUtc -gt $newest.LastWriteTimeUtc) {
        $newest = $item
    }
}

if ($null -eq $newest) { exit 0 }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Copy-Item -Force $newest.FullName (Join-Path $OutDir "VzAiStudio.Native.dll")
