# Builds the release artifacts in dist\:
#   Spektor-<version>-win-x64.zip
#   Spektor-<version>_setup.exe      (needs NSIS makensis.exe)
#   Spektor-<version>_portable.exe   (needs NSIS makensis.exe)
#
# Usage (from the repo root):
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1 -NsisDir C:\tools\nsis-3.10
param(
    [string]$Version = "1.1.5",
    [string]$NsisDir = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$publishDir = Join-Path $root "publish\package"
$distDir = Join-Path $root "dist"

# Both bundled tools must be in bin\ before packaging. Run scripts\update-tools.ps1 first so the
# release ships the newest mpv.exe and yt-dlp.exe.
foreach ($tool in @("bin\mpv.exe", "bin\yt-dlp.exe")) {
    if (-not (Test-Path $tool)) { throw "$tool is missing. Put the newest tool in bin\ first (run scripts\update-tools.ps1)." }
}

if ($Version -match '^\d+\.\d+\.\d+$') { $version4 = "$Version.0" } else { $version4 = $Version }

Write-Host "Publishing Spektor $Version (self-contained, win-x64)..."
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
New-Item -ItemType Directory -Force $publishDir | Out-Null
dotnet publish src\Spektor\Spektor.csproj -c Release -r win-x64 --self-contained true -o $publishDir -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Bundle the docs and license files with the app.
Copy-Item README.md, LICENSE, THIRD-PARTY-NOTICES.md, CHANGELOG.md $publishDir
Copy-Item -Recurse licenses (Join-Path $publishDir "licenses")
New-Item -ItemType Directory -Force (Join-Path $publishDir "docs") | Out-Null
Copy-Item docs\MANUAL.md, docs\DEVELOPING.md (Join-Path $publishDir "docs")
if (Test-Path docs\screenshots) {
    Copy-Item -Recurse docs\screenshots (Join-Path $publishDir "docs\screenshots")
}

# File list for the automatic updater: after an in-place update, files from the previous list that are
# not in the new list are removed. Written last so it covers every packaged file except itself.
$manifest = Join-Path $publishDir "install-files.txt"
if (Test-Path $manifest) { Remove-Item $manifest -Force }
$manifestLines = Get-ChildItem -LiteralPath $publishDir -Recurse -File |
    ForEach-Object { $_.FullName.Substring($publishDir.Length + 1) } |
    Sort-Object
Set-Content -LiteralPath $manifest -Value $manifestLines -Encoding UTF8

New-Item -ItemType Directory -Force $distDir | Out-Null
$zip = Join-Path $distDir "Spektor-$Version-win-x64.zip"
Write-Host "Creating $zip..."
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zip -CompressionLevel Optimal

$makensis = $null
$candidates = @()
if ($NsisDir) { $candidates += (Join-Path $NsisDir "makensis.exe") }
if ($env:NSIS_DIR) { $candidates += (Join-Path $env:NSIS_DIR "makensis.exe") }
$candidates += "C:\Program Files (x86)\NSIS\makensis.exe"
$candidates += "C:\Program Files\NSIS\makensis.exe"
foreach ($candidate in $candidates) {
    if ($candidate -and (Test-Path $candidate)) { $makensis = $candidate; break }
}
if (-not $makensis) {
    $cmd = Get-Command makensis -ErrorAction SilentlyContinue
    if ($cmd) { $makensis = $cmd.Source }
}

if ($makensis) {
    Write-Host "Using NSIS: $makensis"
    foreach ($script in @("installer\setup.nsi", "installer\portable.nsi")) {
        & $makensis "/DVERSION=$Version" "/DVERSION4=$version4" $script
        if ($LASTEXITCODE -ne 0) { throw "NSIS build failed: $script" }
    }
} else {
    Write-Warning "NSIS makensis.exe not found. Skipped _setup.exe and _portable.exe. Install NSIS or pass -NsisDir."
}

Write-Host ""
Write-Host "Release files in dist\:"
Get-ChildItem $distDir | ForEach-Object {
    "{0,-36} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)
}
