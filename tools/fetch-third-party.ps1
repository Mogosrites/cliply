# Downloads the third-party files that are not in git (too large):
#   - FFmpeg 9.1 shared GPL build (BtbN)  -> third_party\ffmpeg\bin
#   - Vosk small speech models (en, de)   -> third_party\vosk-models\model-en, model-de
# Usage: powershell -ExecutionPolicy Bypass -File tools\fetch-third-party.ps1
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$tp = Join-Path $root 'third_party'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-Download([string]$Url, [string]$Target, [string]$Sha256) {
    New-Item -ItemType Directory -Force (Split-Path $Target) | Out-Null
    if (-not (Test-Path $Target)) { Write-Host "downloading $Url"; Invoke-WebRequest $Url -OutFile $Target -UseBasicParsing }
    if ($Sha256 -and (Get-FileHash $Target -Algorithm SHA256).Hash -ne $Sha256) { Remove-Item $Target; throw "SHA-256 mismatch: $Target" }
}

# FFmpeg – the released Cliply builds use n9.1-7-gb19b76de55 (BtbN autobuild 2026-11-30); every 9.1 build has the
# same DLL names. Source code: https://ffmpeg.org/download.html (tag n9.1), build scripts: github.com/BtbN/FFmpeg-Builds
$ffZip = Join-Path $tp 'ffmpeg-download\ffmpeg-9.1-gpl-shared.zip'
Get-Download 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-latest-win64-gpl-shared-9.1.zip' $ffZip ''
$ffOut = Join-Path $tp 'ffmpeg-download\extracted'
if (Test-Path $ffOut) { Remove-Item -Recurse -Force $ffOut }
[IO.Compression.ZipFile]::ExtractToDirectory($ffZip, $ffOut)
$bin = Join-Path $tp 'ffmpeg\bin'
New-Item -ItemType Directory -Force $bin | Out-Null
Get-ChildItem $ffOut -Recurse -Filter '*.dll' | Where-Object { $_.Name -match '^(avcodec|avformat|avutil|swresample|swscale)-\d+\.dll$' } |
    Copy-Item -Destination $bin -Force
Get-ChildItem $ffOut -Recurse -Filter 'LICENSE.txt' | Select-Object -First 1 | Copy-Item -Destination (Join-Path $tp 'ffmpeg\LICENSE.txt') -Force

# Vosk speech models (Apache 2.0, Alpha Cephei)
$models = @(
    @('en', 'vosk-model-small-en-us-0.15', '30F26242C4EB449F948E42CB302DD7A686CB29A3423A8367F99FF41780942498'),
    @('de', 'vosk-model-small-de-0.15', 'B7E53C90B1F0A38456F4CD62B366ECD58803CD97CD42B06438E2C131713D5E43'))
foreach ($m in $models) {
    $zip = Join-Path $tp "vosk-download\$($m[1]).zip"
    Get-Download "https://alphacephei.com/vosk/models/$($m[1]).zip" $zip $m[2]
    $target = Join-Path $tp "vosk-models\model-$($m[0])"
    if (Test-Path (Join-Path $target 'am\final.mdl')) { continue }
    $tmp = Join-Path $tp "vosk-download\extract-$($m[0])"
    if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $tmp)
    New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    Move-Item (Join-Path $tmp $m[1]) $target
    Remove-Item -Recurse -Force $tmp
}
Write-Host 'Third-party files are ready.' -ForegroundColor Green
