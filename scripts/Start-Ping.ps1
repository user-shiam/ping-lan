param([switch]$Browser, [int]$PeerPort = 47821, [int]$UiPort = 5188)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$nativeApp = Join-Path $projectRoot 'artifacts/Ping-win-x64/Ping.App.exe'
if (-not $Browser -and (Test-Path -LiteralPath $nativeApp)) {
    Start-Process -FilePath $nativeApp -WorkingDirectory (Split-Path -Parent $nativeApp)
    exit
}
$localDotnet = Join-Path $projectRoot '.tools/dotnet/dotnet.exe'
$dotnetCommand = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.tools/home'
$env:NUGET_PACKAGES = Join-Path $projectRoot '.tools/packages'
$env:PING_PORT = "$PeerPort"
$env:PING_UI_PORT = "$UiPort"
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Write-Host "Open http://127.0.0.1:$UiPort after Ping starts. Keep this terminal open."
& $dotnetCommand run --project (Join-Path $projectRoot 'src/Ping.Desktop')
exit $LASTEXITCODE
