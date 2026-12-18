# Feedback gate: build + two-instance devtest. Silent on success (stable output for baseline diffs),
# prints only the failing lines otherwise. Exit 0 = everything green.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$g = "C:\Program Files (x86)\Steam\steamapps\common"

$build = & dotnet build "$repo\MSCCoop.csproj" -c Release -nologo -v q "-p:GameDir=$g\My Summer Car - Claude1" 2>&1
if ($LASTEXITCODE -ne 0) {
    $build | Where-Object { $_ -match 'error' } | Sort-Object -Unique | ForEach-Object { Write-Output "BUILD $_" }
    exit 1
}

$out = & powershell -NoProfile -ExecutionPolicy Bypass -File "$repo\tools\run-devtest.ps1" -NoBuild 2>&1
if ($LASTEXITCODE -ne 0) {
    $out | Where-Object { $_ -match '^(FAIL|\[host\] FAIL|\[client\] FAIL|  )' } | ForEach-Object { Write-Output "DEVTEST $_" }
    if (-not ($out | Where-Object { $_ -match 'FAIL' })) { Write-Output "DEVTEST failed without FAIL lines" }
    exit 1
}
exit 0
