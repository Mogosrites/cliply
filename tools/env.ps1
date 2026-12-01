# Sets up the local .NET 10 SDK for this shell (installed per-user, no admin needed).
$env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (-not ($env:PATH -split ';' | Where-Object { $_ -eq $env:DOTNET_ROOT })) { $env:PATH = "$env:DOTNET_ROOT;$env:PATH" }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
