# Builds the release: self-contained app, portable ZIP and the installer (Cliply-Setup-<version>.exe).
# Usage:  powershell -ExecutionPolicy Bypass -File tools\build.ps1
param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'env.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem

Add-Type -AssemblyName System.IO.Compression

# ZIP with standard forward-slash entry names (ZipFile.CreateFromDirectory of .NET Framework writes "\",
# which e.g. the Stream Deck app cannot unpack).
function New-Zip([string]$SourceDir, [string]$ZipPath, [bool]$IncludeBaseDirectory) {
    if (Test-Path $ZipPath) { Remove-Item $ZipPath }
    $src = (Resolve-Path $SourceDir).Path.TrimEnd('\')
    $prefix = if ($IncludeBaseDirectory) { (Split-Path $src -Leaf) + '/' } else { '' }
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem $src -Recurse -File) {
            $name = $prefix + $f.FullName.Substring($src.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.FullName, $name, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally { $zip.Dispose() }
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$art = Join-Path $root 'artifacts'
$publish = Join-Path $art 'publish\Cliply'
$payloadDir = Join-Path $art 'payload'
Write-Host "== Cliply $version ($Configuration)" -ForegroundColor Cyan

foreach ($d in @((Join-Path $art 'publish'), $payloadDir, (Join-Path $art 'setup'))) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }
New-Item -ItemType Directory -Force $payloadDir | Out-Null

Write-Host '== 1/4 Publishing app (self-contained, ReadyToRun)'
dotnet publish (Join-Path $root 'src\Cliply.App\Cliply.App.csproj') -c $Configuration -r win-x64 --self-contained `
    -p:PublishReadyToRun=true -p:DebugType=embedded -o $publish --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
foreach ($required in 'Cliply.exe', 'Cliply.pri', 'MainWindow.xbf', 'Views\DashboardPage.xbf', 'avcodec-63.dll', 'avformat-63.dll',
    'Microsoft.WinUI.dll', 'Assets\cliply.ico', 'libvosk.dll', 'voice-models\model-en\am\final.mdl', 'voice-models\model-de\am\final.mdl') {
    if (-not (Test-Path (Join-Path $publish $required))) { throw "missing in publish output: $required" }
}

Write-Host '== Stream Deck plugin'
$sdRoot = Join-Path $art 'streamdeck'
$sdPlugin = Join-Path $sdRoot 'com.cliply.streamdeck.sdPlugin'
if (Test-Path $sdRoot) { Remove-Item -Recurse -Force $sdRoot }
New-Item -ItemType Directory -Force $sdPlugin | Out-Null
dotnet publish (Join-Path $root 'src\Cliply.StreamDeck\Cliply.StreamDeck.csproj') -c $Configuration -r win-x64 -o (Join-Path $sdRoot 'bin') --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Stream Deck plugin publish failed' }
Copy-Item (Join-Path $sdRoot 'bin\Cliply.StreamDeck.exe') $sdPlugin
Copy-Item (Join-Path $root 'src\Cliply.StreamDeck\plugin\manifest.json') $sdPlugin
Copy-Item (Join-Path $root 'src\Cliply.StreamDeck\plugin\imgs') $sdPlugin -Recurse
$expectedVersion = '"Version": "' + $version + '.0"'
if (-not (Get-Content (Join-Path $sdPlugin 'manifest.json') -Raw).Contains($expectedVersion)) { throw "Stream Deck manifest version must be $version.0" }
$sdPackage = Join-Path $art 'Cliply.streamDeckPlugin'
New-Zip $sdPlugin $sdPackage $true
New-Item -ItemType Directory -Force (Join-Path $publish 'StreamDeck') | Out-Null
Copy-Item $sdPackage (Join-Path $publish 'StreamDeck\Cliply.streamDeckPlugin')

Write-Host '== 2/4 Creating payload'
$payload = Join-Path $payloadDir 'payload.zip'
New-Zip $publish $payload $false

Write-Host '== 3/4 Building installer'
dotnet publish (Join-Path $root 'src\Cliply.Setup\Cliply.Setup.csproj') -c $Configuration -r win-x64 -o (Join-Path $art 'setup') --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'setup publish failed' }
$setup = Join-Path $art "Cliply-Setup-$version.exe"
Copy-Item (Join-Path $art 'setup\Cliply-Setup.exe') $setup -Force

Write-Host '== 4/4 Creating portable ZIP'
$portable = Join-Path $art "Cliply-$version-portable.zip"
New-Zip $publish $portable $true

# Release folder = exactly the files of a GitHub release, incl. the signed manifest for the in-app update.
# The signing key lives outside the project (never published); without it no latest.json is created.
Write-Host '== Release files and update manifest'
$release = Join-Path $art 'release'
if (Test-Path $release) { Remove-Item -Recurse -Force $release }
New-Item -ItemType Directory -Force $release | Out-Null
Copy-Item $setup, $sdPackage $release
$signingKey = Join-Path $env:APPDATA 'Cliply-Release\update-signing-key.pem'
if (Test-Path $signingKey) {
    $setupUrl = "https://github.com/Mogosrites/cliply/releases/download/v$version/Cliply-Setup-$version.exe"
    $notes = Join-Path $root "docs\release-notes\$version.txt"
    dotnet run --project (Join-Path $root 'tools\Cliply.ReleaseTool\Cliply.ReleaseTool.csproj') -c Release -v q -- `
        manifest $setup $version $setupUrl $signingKey (Join-Path $release 'latest.json') $notes
    if ($LASTEXITCODE -ne 0) { throw 'update manifest failed' }
}
else { Write-Warning "No update signing key at $signingKey - latest.json was not created (only needed to publish a release)." }

$size = { param($p) '{0:N0} MB' -f ((Get-Item $p).Length / 1MB) }
Write-Host ''
Write-Host "Installer : $setup ($(& $size $setup))" -ForegroundColor Green
Write-Host "Portable  : $portable ($(& $size $portable))" -ForegroundColor Green
Write-Host "StreamDeck: $sdPackage ($(& $size $sdPackage))" -ForegroundColor Green
Write-Host "Release   : $release ($((Get-ChildItem $release).Name -join ', '))" -ForegroundColor Green
Write-Host "App folder: $publish ($('{0:N0} MB' -f ((Get-ChildItem $publish -Recurse | Measure-Object Length -Sum).Sum / 1MB)))"
