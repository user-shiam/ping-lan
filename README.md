# Ping

Chat with your devices. A private LAN messenger for Windows, Android and macOS, built with C# and .NET MAUI Blazor Hybrid.

Free, with no account, server or paid service. See [release status](docs/RELEASE-STATUS.md) for what 1.0 does, what was tested and what it leaves out.

## Install on Windows

Run `Ping-<version>-setup.exe`. It installs for your account without administrator rights, adds Ping to Windows search, and updates an older version. Uninstall it from Windows Settings; chats and received files are kept. To build the setup file:

```powershell
./scripts/Publish-Ping.ps1 -Platform Windows
./scripts/Build-Installer.ps1
```

## Run on Windows without installing

Open `artifacts/Ping-win-x64/Ping.App.exe` after publishing, or run:

```powershell
./scripts/Start-Ping.ps1
```

Keep the published directory together; copying only the EXE will not work. The native app uses the installed Microsoft Edge WebView2 runtime. Windows may prompt for private-network firewall access; that decision stays with you.

Anyone can download this public repository and run Ping on their own devices. Each installation keeps its own identity and data.

The optional browser interface opens on the **same computer that starts it**, at `127.0.0.1` (localhost). This address is a local control panel, not a public website. Paired Ping installations on other devices communicate separately over the LAN using authenticated TLS. This does not restrict the repository or the app to the developer's PC.

To start the browser interface on your computer:

```powershell
./scripts/Start-Ping.ps1 -Browser
# Open http://127.0.0.1:5188
```

Close another Ping instance before starting a new one on the same peer port. To test two browser-host instances, give the second a different `PING_DATA` directory, `PING_PORT`, and `PING_UI_PORT`. Never share a data directory between running instances.

## Pair and share

1. Install/open Ping on both devices on the same Wi-Fi or LAN.
2. On the first device, select **Add a device → Make an invitation**.
3. Copy that invitation to the second device using a trusted channel, then select **Use an invitation** and paste it. It expires in five minutes and can be used once. The QR code contains the same invitation, and Ping on Android can scan it.
4. Choose the paired device to send text, code, images or files. **Everyone** sends a separate copy to each paired device.

An installed Ping starts by itself: in the tray after you sign in to Windows, and in the background after an Android phone restarts and is unlocked. Turn it off in Settings. The Mac version does not do this yet.

Offline messages stay in the local queue. File transfers can pause and resume; received bytes are verified before completion. A file that does not fit on the other device is not sent; make room there, then resume it. Files are never launched automatically. Revoking a device stops future connections and cancels its pending outgoing messages.

On Android, select files or text in any app, then tap **Share → Ping** and choose the device.

## Send from Claude or Codex

On Windows, Ping includes a small MCP helper, so an AI assistant on the same computer can send for you: "send report.pdf to my phone". It can list paired devices, send text and send a file. It cannot read chats, pair devices or change settings. Ping shows you each message or file and sends it only after you click **Send**. Without an answer within 45 seconds, nothing is sent.

1. In Ping, open **Settings**, turn on **Allow AI assistants to send** and save. It is off by default.
2. Add the helper to the assistant you use. These commands are for PowerShell and an installed Ping:

```powershell
claude mcp add --scope user ping -- "$env:LOCALAPPDATA\Programs\Ping\Ping.App.exe" --mcp
```

```powershell
codex mcp add ping -- "$env:LOCALAPPDATA\Programs\Ping\Ping.App.exe" --mcp
```

3. Start a new session in the assistant. Ping must be running; the tray is enough.

Updating Ping closes the helper, so start a new assistant session afterwards. The browser host has the same helper: run it with `--mcp`.

## Without a shared network

Ping looks for the fastest way that works, in this order:

1. **The same Wi-Fi or LAN.**
2. **A phone hotspot.** Turn on the phone's hotspot and connect the computer to it. Paired devices find each other again by themselves.
3. **Bluetooth**, between an Android phone and a Windows PC within about 10 metres. The phone asks once for permission. It is slow, so it suits messages and small files. Both devices must have been online together once with Ping 1.0, which is when the phone learns the PC's Bluetooth address.

Devices that are far apart cannot reach each other. Messages wait and are sent when they are near again.

## Build and test

The repository pins .NET SDK 11.0.101. This workspace also has a private SDK in `.tools/dotnet`, which the PowerShell scripts use automatically. Standard .NET installations work too.

```powershell
dotnet build Ping.slnx
dotnet run --project tests/Ping.Tests
# Or: ./scripts/Test-Ping.ps1

dotnet workload install maui-windows
./scripts/Publish-Ping.ps1 -Platform Windows
```

The solution contains the core, shared UI, localhost host and executable integration suite. The native project is built separately so contributors can test the engine without installing mobile workloads. The test runner returns a non-zero exit code on failure and writes `TestResults/results.json`.

An optional `tests/Ping.Fixture` executable creates an explicitly labeled UI review conversation by sending messages and a file between two real local engines. It writes only a new `.ping-data/ui-fixture` directory, refuses to overwrite an existing fixture, and is never invoked by the product.

For Android, install `maui-android`, a compatible Android SDK and Java SDK, then use `./scripts/Publish-Ping.ps1 -Platform Android`. Android SDK paths can be passed as `AndroidSdkDirectory` and `JavaSdkDirectory` MSBuild properties. macOS builds require a Mac, Xcode and the `maui-maccatalyst` workload. See [building on a Mac](docs/BUILD-MAC.md). Signing and notarization require the owner's credentials.

## Project map

| Project | Purpose |
| --- | --- |
| `src/Ping.Core` | Identity, authenticated transport, discovery, durable queues, encrypted metadata, streaming transfers |
| `src/Ping.UI` | Shared responsive UI: network map, chat, sending and bundled assets |
| `src/Ping.App` | Native Windows/Android/Mac Catalyst shell and OS secure storage |
| `src/Ping.Desktop` | Optional loopback-only browser host for development and desktop use |
| `tests/Ping.Tests` | Real two-instance integration tests and protocol/storage checks |

## Privacy and storage

Normal sharing does not use a server, account, analytics, CDN or internet connection. First-time build and dependency restore do need internet access. Nearby discovery announces the device's display name, certificate fingerprint and listening port on the LAN. It does not grant trust.

History, settings, trust records and queued message metadata are stored in an AES-GCM encrypted local snapshot. Native keys use MAUI SecureStorage; Windows browser-host secrets use current-user DPAPI. **Received files are saved in your normal Downloads folder, and outgoing file copies in Ping's own folder. Both are ordinary files on disk.** Deleting a message or clearing history also deletes Ping's copy of a file you sent, but not files you received. This is ordinary deletion, not secure erasure. Use OS disk encryption for protection at rest. The optional Unix browser host uses restrictive filesystem permissions for its secret files and is not equivalent to the native OS key store.

See [security design](docs/SECURITY.md), [protocol](docs/PROTOCOL.md), and [release status](docs/RELEASE-STATUS.md). MIT licensed.
