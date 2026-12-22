# Building Ping on a Mac

A Mac is required; Windows cannot produce the Mac app. These steps have not been run on a Mac yet.

## Once

1. Install Xcode from the App Store and open it once. .NET checks for a matching version: the latest .NET 11 Mac workload asks for Xcode 27.3 when this was written. See https://github.com/dotnet/macios/releases.
2. Install the .NET 11 SDK (11.0.101 or later): https://dotnet.microsoft.com/download
3. In Terminal: `sudo dotnet workload install maui-maccatalyst`

## Build

    git clone <your repository address> Ping
    cd Ping
    bash scripts/publish-mac.sh

For later updates: `git pull`, then run the script again. Chats, keys, the Windows tools and build output are listed in `.gitignore`, so they never reach the repository.

The app appears at `artifacts/Ping-mac/Ping.app`.

## Signing

macOS may also refuse notifications from an unsigned app. Messages still arrive; Ping only cannot announce them.

Ping keeps its identity key in the macOS keychain. An app without a signed keychain entitlement can be refused with `MissingEntitlement`, and Ping then shows "Ping couldn't start". If that happens, sign it:

1. Xcode, Settings, Accounts: add your Apple ID, then create an Apple Development certificate under Manage Certificates.
2. Create a Mac Catalyst development provisioning profile for the app ID `app.pinglan.ping`, with this Mac registered and Keychain Sharing on.
3. Build with both names set:

       PING_SIGN_KEY="Apple Development: Your Name (ID)" PING_PROFILE="Profile name" bash scripts/publish-mac.sh

Giving the app to other people without warnings needs a paid Apple Developer membership, a Developer ID certificate and notarization.
