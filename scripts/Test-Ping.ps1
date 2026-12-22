$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot '.tools/dotnet/dotnet.exe'
$dotnetCommand = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.tools/home'
$env:NUGET_PACKAGES = Join-Path $projectRoot '.tools/packages'
Push-Location $projectRoot
try {
    & $dotnetCommand build Ping.slnx --disable-build-servers
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $dotnetCommand run --project tests/Ping.Tests --no-build
    exit $LASTEXITCODE
} finally { Pop-Location }
