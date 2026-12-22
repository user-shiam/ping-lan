# Makes one setup file from a published Windows folder. Needs nothing beyond Windows itself.
#   ./scripts/Publish-Ping.ps1 -Platform Windows
#   ./scripts/Build-Installer.ps1
param([string]$AppFolder)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $AppFolder) { $AppFolder = Join-Path $projectRoot 'artifacts/Ping-win-x64' }
$AppFolder = (Resolve-Path -LiteralPath $AppFolder).Path.TrimEnd('\')
$app = Join-Path $AppFolder 'Ping.App.exe'
if (-not (Test-Path -LiteralPath $app)) { throw "No Ping.App.exe in $AppFolder. Publish Ping for Windows first." }
$icon = Get-ChildItem (Join-Path $projectRoot 'src/Ping.App/obj/Release') -Recurse -Filter appicon.ico -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $icon) { throw 'The app icon was not found. Publish Ping for Windows first.' }
$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($app)
$version = ($info.ProductVersion -split '[+-]')[0]
$work = Join-Path ([IO.Path]::GetTempPath()) ('ping-setup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
try {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $versionFile = Join-Path $work 'Version.cs'
    "[assembly: System.Reflection.AssemblyVersion(`"$version`")]" | Out-File $versionFile -Encoding utf8
    $common = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+', '/r:System.IO.Compression.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:Microsoft.CSharp.dll',
        "/win32icon:$($icon.FullName)", "/win32manifest:$(Join-Path $projectRoot 'installer\setup.manifest')")
    $source = Join-Path $projectRoot 'installer\Setup.cs'
    $uninstaller = Join-Path $work 'Uninstall.exe'
    & $csc @common "/out:$uninstaller" $source $versionFile
    if ($LASTEXITCODE) { throw 'The uninstaller did not compile.' }

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $payload = Join-Path $work 'app.zip'
    $zip = [IO.Compression.ZipFile]::Open($payload, 'Create')
    try {
        # The web view keeps its cache beside the program once Ping has been opened. That is not part of the app.
        Get-ChildItem -LiteralPath $AppFolder -Recurse -File | Where-Object { $_.FullName -notmatch '\.WebView2\\' -and $_.Extension -ne '.pdb' } | ForEach-Object {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $_.FullName.Substring($AppFolder.Length + 1).Replace('\', '/'), 'Optimal')
        }
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $uninstaller, 'Uninstall.exe', 'Optimal')
    } finally { $zip.Dispose() }

    $setup = Join-Path $projectRoot "artifacts/Ping-$version-setup.exe"
    & $csc @common "/out:$setup" "/resource:$payload,app.zip" $source $versionFile
    if ($LASTEXITCODE) { throw 'The installer did not compile.' }
    Write-Output ('{0}  {1:N0} MB' -f $setup, ((Get-Item $setup).Length / 1MB))
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
