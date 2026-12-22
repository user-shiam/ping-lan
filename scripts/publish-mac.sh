#!/bin/bash
# Builds Ping for this Mac. Run on a Mac, from anywhere: bash scripts/publish-mac.sh
# To sign, set both: PING_SIGN_KEY="Apple Development: ..."  PING_PROFILE="profile name"
set -euo pipefail
cd "$(dirname "$0")/.."
[ "$(uname)" = Darwin ] || { echo "This script only runs on a Mac."; exit 1; }
command -v dotnet >/dev/null || { echo "Install the .NET 11 SDK first: https://dotnet.microsoft.com/download"; exit 1; }
xcodebuild -version >/dev/null 2>&1 || { echo "Install Xcode, open it once, then run: sudo xcode-select -s /Applications/Xcode.app"; exit 1; }
dotnet workload list | grep -q maui-maccatalyst || { echo "Run first: sudo dotnet workload install maui-maccatalyst"; exit 1; }

[ "$(uname -m)" = arm64 ] && rid=maccatalyst-arm64 || rid=maccatalyst-x64
project=src/Ping.App/Ping.App.csproj
options=(-f net11.0-maccatalyst -c Release -r "$rid" -p:CreatePackage=false)
if [ -n "${PING_SIGN_KEY:-}" ]; then
  options+=(-p:EnableCodeSigning=true "-p:CodesignKey=$PING_SIGN_KEY" "-p:CodesignProvision=${PING_PROFILE:?Set PING_PROFILE too}" "-p:CodesignEntitlements=Platforms/MacCatalyst/Entitlements.plist")
else
  echo "Building unsigned. macOS may refuse keychain access, which Ping needs to start. See docs/BUILD-MAC.md."
fi
dotnet publish "$project" "${options[@]}"

app=$(find "src/Ping.App/bin/Release/net11.0-maccatalyst/$rid" -maxdepth 2 -name '*.app' -type d | head -1)
[ -n "$app" ] || { echo "The build finished but no .app was found."; exit 1; }
mkdir -p artifacts/Ping-mac && rm -rf artifacts/Ping-mac/Ping.app
ditto "$app" artifacts/Ping-mac/Ping.app
echo "Ready: artifacts/Ping-mac/Ping.app"
