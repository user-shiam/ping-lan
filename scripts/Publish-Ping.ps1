param([ValidateSet('Windows','Android','Mac')][string]$Platform = 'Windows')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot '.tools/dotnet/dotnet.exe'
$dotnetCommand = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.tools/home'
$env:NUGET_PACKAGES = Join-Path $projectRoot '.tools/packages'
$appProject = Join-Path $projectRoot 'src/Ping.App/Ping.App.csproj'
switch ($Platform) {
    'Windows' { & $dotnetCommand publish $appProject -f net11.0-windows10.0.19041.0 -c Release -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false --self-contained true -o (Join-Path $projectRoot 'artifacts/Ping-win-x64') }
    'Android' { & $dotnetCommand publish $appProject -f net11.0-android -c Release -p:PingBuildAndroid=true -p:AndroidPackageFormats=apk -p:PublishTrimmed=false -p:PublishReadyToRun=false -o (Join-Path $projectRoot 'artifacts/Ping-android') }
    'Mac' { & $dotnetCommand publish $appProject -f net11.0-maccatalyst -c Release -p:CreatePackage=false -p:EnableCodeSigning=false -p:PublishTrimmed=false -o (Join-Path $projectRoot 'artifacts/Ping-mac') }
}
exit $LASTEXITCODE
