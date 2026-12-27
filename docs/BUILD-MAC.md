# Building Ping on a Mac

A Mac build machine is required for the native app. You can use your own Mac or the included GitHub Actions workflow. There is currently no verified Mac binary in this repository; source/build configuration is not the same as a tested download.

## Build on GitHub Actions

Once `.github/workflows/mac.yml` is published to the repository, open **Actions → Build Ping for Mac → Run workflow**. Choose `maccatalyst-arm64` for Apple Silicon (M1/M2/M3 and later) or `maccatalyst-x64` for an Intel Mac. A successful run uploads an architecture-specific ZIP and a build report. It does not publish a release or submit anything to Apple.

The workflow builds an **unsigned validation artifact**, not a daily-use release: macOS may refuse its keychain access or launching it. For your own signed build, follow the signing section below on a Mac with your Apple certificate/profile installed. Never commit signing keys or provisioning profiles to the public repository. Test pairing, file transfer, camera scanning, menu-bar reopening and receiving with the window closed on a real Mac before calling it a daily-use release.

## Once

1. Install Xcode from the App Store and open it once. Use the Xcode version required by the installed .NET Mac workload; check the build error and [the .NET Apple releases](https://github.com/dotnet/macios/releases) rather than assuming a fixed version.
2. Install the .NET 11 SDK (11.0.101 or later): https://dotnet.microsoft.com/download
3. In Terminal: `sudo dotnet workload install maui-maccatalyst`

## Build

    git clone https://github.com/user-shiam/ping-lan.git Ping
    cd Ping
    bash scripts/publish-mac.sh

For later updates: `git pull`, then run the script again. Chats, keys, the Windows tools and build output are listed in `.gitignore`, so they never reach the repository.

The app appears at `artifacts/Ping-mac/Ping.app`.
The script also creates `artifacts/Ping-mac-maccatalyst-arm64.zip` or `artifacts/Ping-mac-maccatalyst-x64.zip`. Set `PING_MAC_RID` to one of these runtime identifiers to build for a different architecture on the same Mac.

## Signing

macOS may also refuse notifications from an unsigned app. Messages still arrive; Ping only cannot announce them.

Ping keeps its identity key in the macOS keychain. An app without a signed keychain entitlement can be refused with `MissingEntitlement`, and Ping then shows "Ping couldn't start". If that happens, sign it:

1. Xcode, Settings, Accounts: add your Apple ID, then create an Apple Development certificate under Manage Certificates.
2. Create a Mac Catalyst development provisioning profile for the app ID `app.pinglan.ping`, with this Mac registered and Keychain Sharing on.
3. Build with both names set:

       PING_SIGN_KEY="Apple Development: Your Name (ID)" PING_PROFILE="Profile name" bash scripts/publish-mac.sh

Giving the app to other people without warnings needs a paid Apple Developer membership, a Developer ID certificate and notarization.
