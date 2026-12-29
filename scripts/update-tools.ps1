# Checks GitHub for the newest mpv.exe (shinchiro Windows build) and yt-dlp.exe (stable release)
# and updates bin\mpv.exe and bin\yt-dlp.exe. Run this BEFORE every Spektor release so the new
# package ships the newest tools (see docs\DEVELOPING.md, Release checklist).
#
# Usage (from the repo root):
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\update-tools.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\update-tools.ps1 -CheckOnly
param(
    [switch]$CheckOnly,
    [string]$SevenZipDir = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$binDir = Join-Path $root "bin"
$mpvPath = Join-Path $binDir "mpv.exe"
$ytDlpPath = Join-Path $binDir "yt-dlp.exe"
$work = Join-Path $env:TEMP "spektor-update-tools"
$headers = @{ "User-Agent" = "Spektor-release-tools"; "Accept" = "application/vnd.github+json" }
$invariant = [Globalization.CultureInfo]::InvariantCulture

# mpv.exe is a Windows GUI program, so PowerShell's & operator does not capture its output.
# Redirect stdout through .NET Process (the same way Spektor does).
function Get-ToolOutput([string]$exe) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = "--version"
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEnd()
    $stderr = $process.StandardError.ReadToEnd()
    if (-not $process.WaitForExit(10000)) {
        try { $process.Kill() } catch { }
        return ""
    }
    if ($stdout) { return $stdout }
    return $stderr
}

function Get-MpvBuildDate([string]$exe) {
    if (-not (Test-Path $exe)) { return $null }
    $output = (Get-ToolOutput $exe) -split "`r?`n"
    foreach ($line in $output) {
        if ("$line" -match 'built on\s+([A-Za-z]{3,9})\s+(\d{1,2})\s+(\d{4})') {
            return [datetime]::ParseExact("$($Matches[1]) $($Matches[2]) $($Matches[3])", "MMM d yyyy", $invariant)
        }
    }
    return $null
}

function Get-YtDlpVersion([string]$exe) {
    if (-not (Test-Path $exe)) { return $null }
    $lines = @((Get-ToolOutput $exe) -split "`r?`n" | Where-Object { "$_".Trim().Length -gt 0 })
    if ($lines.Count -eq 0) { return $null }
    return "$($lines[0])".Trim()
}

function Compare-YtDlpVersion([string]$a, [string]$b) {
    $left = $a.Split('.')
    $right = $b.Split('.')
    $count = [Math]::Max($left.Count, $right.Count)
    for ($i = 0; $i -lt $count; $i++) {
        [int]$x = 0
        [int]$y = 0
        if ($i -lt $left.Count) { [void][int]::TryParse($left[$i], [ref]$x) }
        if ($i -lt $right.Count) { [void][int]::TryParse($right[$i], [ref]$y) }
        if ($x -ne $y) { return [Math]::Sign($x - $y) }
    }
    return 0
}

function Find-SevenZip {
    $candidates = @()
    if ($SevenZipDir) { $candidates += (Join-Path $SevenZipDir "7z.exe") }
    $candidates += "C:\Program Files\7-Zip\7z.exe"
    $candidates += "C:\Program Files (x86)\7-Zip\7z.exe"
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }
    $cmd = Get-Command 7z.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$currentMpv = Get-MpvBuildDate $mpvPath
$currentYt = Get-YtDlpVersion $ytDlpPath
$currentMpvText = if ($currentMpv) { $currentMpv.ToString("yyyy-MM-dd") } else { "(missing)" }
$currentYtText = if ($currentYt) { $currentYt } else { "(missing)" }
Write-Host "Current : mpv $currentMpvText, yt-dlp $currentYtText"

$mpvRelease = Invoke-RestMethod -Uri "https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest" -Headers $headers -TimeoutSec 40
$mpvTag = "$($mpvRelease.tag_name)".Trim()
$mpvDate = [datetime]::ParseExact($mpvTag, "yyyyMMdd", $invariant)
$mpvAsset = $mpvRelease.assets | Where-Object { $_.name -match '^mpv-x86_64-\d{8}-git-[0-9a-f]+\.7z$' } | Select-Object -First 1
if (-not $mpvAsset) { throw "No mpv-x86_64 build was found in mpv release $mpvTag." }

$ytRelease = Invoke-RestMethod -Uri "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest" -Headers $headers -TimeoutSec 40
$ytTag = "$($ytRelease.tag_name)".Trim()
$ytAsset = $ytRelease.assets | Where-Object { $_.name -eq "yt-dlp.exe" } | Select-Object -First 1
if (-not $ytAsset) { throw "No yt-dlp.exe asset was found in yt-dlp release $ytTag." }

Write-Host "Newest  : mpv $($mpvDate.ToString('yyyy-MM-dd')) ($($mpvAsset.name)), yt-dlp $ytTag"

$mpvNeedsUpdate = (-not $currentMpv) -or ($mpvDate.Date -gt $currentMpv.Date)
$ytNeedsUpdate = (-not $currentYt) -or ((Compare-YtDlpVersion $ytTag $currentYt) -gt 0)

if ($CheckOnly) {
    if ($mpvNeedsUpdate) { Write-Host "mpv.exe needs an update to $($mpvAsset.name)." } else { Write-Host "mpv.exe is up to date." }
    if ($ytNeedsUpdate) { Write-Host "yt-dlp.exe needs an update to $ytTag." } else { Write-Host "yt-dlp.exe is up to date." }
    exit 0
}

if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null

try {
    if ($ytNeedsUpdate) {
        $newYt = Join-Path $work "yt-dlp.exe"
        Write-Host "Downloading yt-dlp $ytTag..."
        Invoke-WebRequest -Uri $ytAsset.browser_download_url -OutFile $newYt -UseBasicParsing -Headers @{ "User-Agent" = "Spektor-release-tools" }
        $downloadedVersion = Get-YtDlpVersion $newYt
        if ($downloadedVersion -ne $ytTag) {
            throw "The downloaded yt-dlp reports version '$downloadedVersion' instead of '$ytTag'. bin\yt-dlp.exe was not changed."
        }
        Move-Item -Force $newYt $ytDlpPath
        Write-Host "Updated bin\yt-dlp.exe to $ytTag."
    } else {
        Write-Host "bin\yt-dlp.exe is already the newest release ($currentYt)."
    }

    if ($mpvNeedsUpdate) {
        $archive = Join-Path $work "mpv.7z"
        $extractDir = Join-Path $work "mpv"
        Write-Host "Downloading $($mpvAsset.name)..."
        Invoke-WebRequest -Uri $mpvAsset.browser_download_url -OutFile $archive -UseBasicParsing -Headers @{ "User-Agent" = "Spektor-release-tools" }
        New-Item -ItemType Directory -Force $extractDir | Out-Null
        $sevenZip = Find-SevenZip
        if ($sevenZip) {
            & $sevenZip x "-o$extractDir" -y $archive "mpv.exe" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "7-Zip could not extract mpv.exe from $($mpvAsset.name)." }
        } else {
            $tar = Join-Path $env:SystemRoot "System32\tar.exe"
            if (-not (Test-Path $tar)) { throw "Neither 7-Zip nor Windows tar.exe was found to extract the mpv archive." }
            & $tar -xf $archive -C $extractDir "mpv.exe"
            if ($LASTEXITCODE -ne 0) { throw "tar.exe could not extract mpv.exe from $($mpvAsset.name)." }
        }
        $newMpv = Join-Path $extractDir "mpv.exe"
        if (-not (Test-Path $newMpv)) { throw "mpv.exe was not found inside $($mpvAsset.name)." }
        $newBuild = Get-MpvBuildDate $newMpv
        if (-not $newBuild) { throw "The downloaded mpv.exe did not report a build date. bin\mpv.exe was not changed." }
        Move-Item -Force $newMpv $mpvPath
        Write-Host "Updated bin\mpv.exe to build $($newBuild.ToString('yyyy-MM-dd')) ($($mpvAsset.name))."
    } else {
        Write-Host "bin\mpv.exe is already current ($($currentMpv.ToString('yyyy-MM-dd')))."
    }
} finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

$finalMpv = Get-MpvBuildDate $mpvPath
$finalYt = Get-YtDlpVersion $ytDlpPath
$finalMpvText = if ($finalMpv) { $finalMpv.ToString("yyyy-MM-dd") } else { "(missing)" }
Write-Host ""
Write-Host "Bundled tools now: mpv $finalMpvText, yt-dlp $finalYt"
Write-Host "Update THIRD-PARTY-NOTICES.md, the README package line and the CHANGELOG.md section with these versions."
