# Ping 0.2 preview status

The original conversation describes a broad 1.0 product and later features. This implementation supplies a working engine and shared native UI. It is not a claim that every blueprint item is finished.

## Implemented

- Network page: a map and table of paired devices with status, address and queued messages. Solid links are online, dashed are offline, dotted are nearby but unpaired.
- One sending path: type in a chat, or drop, paste or pick files. Files dropped on a device go straight to it. Dropped elsewhere, they open Send, where one click on a device sends them. With a single paired device they go directly.
- Code is recognised automatically (or with ``` fences) and shown with line numbers. There is no code mode to switch.
- Two-pane desktop layout, single-pane mobile layout, light/dark/system appearance, reduced-motion support and optional synthesised sounds.
- Persistent unread markers, separate drafts per chat, large emoji, clickable http/https links and automatic return to the newest message.
- Windows tray icon with unread badge, close-to-tray, single running copy, global Ctrl+Shift+Space Quick Ping and notifications while Ping is not focused.
- Android camera scanning of pairing invitations. Compiled only; not yet run on a device.
- Recovery when a paired device changes IP address, using discovery as a hint and the pinned certificate as proof.
- First-run device naming, trusted-device list, online indicators, display aliases and revocation.
- Expiring single-use invitation pairing, QR invitation generation and pasted invitation entry.
- Automatic nearby-device hints over UDP, with manual address selection in invitations and network diagnostics.
- Individual chat, send to all paired devices, persisted text/code, timestamps and acknowledgement-based delivery states.
- Offline queue with automatic retry, duplicate-delivery handling, local deletion tombstones, replies, pinning, forwarding and search.
- Multi-file selection, desktop drag/drop and screenshot paste, outgoing disk staging, streamed transfer, progress/speed/ETA, pause/resume/cancel and checksum verification.
- Raster image previews, received-file library, native file opening and folder opening, configurable download location and duplicate filename isolation.
- Send dialog on Ctrl+Shift+Space; native clipboard copy; in-app arrival notifications with optional previews.
- Encrypted local metadata, native secure storage, bounded framing and connection concurrency, loopback-only development host.
- Build/publish scripts, integration runner and a Windows CI artifact workflow. The CI definition is supplied; it has not been run on a remote repository.

## Remaining before 1.0

- Physical Android and Mac interoperability, long-running foreground/background behavior and lifecycle recovery tests.
- Android system Share target and a user-controlled foreground connection service. Android does not keep connections alive in the background yet.
- Windows startup registration and Explorer context menu; macOS menu bar, global shortcut and Share integration.
- Clickable notifications, Android and macOS notifications, read receipts, editing sent messages, Markdown rendering and syntax-colored code blocks.
- Directory transfer, video/PDF previews, file/storage cleanup controls and per-peer quotas.
- mDNS/DNS-SD, IPv6 discovery and more thorough compatibility negotiation.
- SQLite/SQLCipher persistence from the original proposal. This preview uses an AES-GCM encrypted JSON snapshot; history operations currently rewrite the snapshot and are unsuitable for unbounded history sizes.
- Local biometric/app lock, certificate rotation, optional encrypted attachments, release signing, installers, Mac notarization and store submission.
- Accessibility/contrast audit, automated browser/component coverage, high-volume and multi-device performance testing.

## Validation

The executable integration suite runs two independent engines over real loopback TLS connections. It covers framing/version validation, filename handling, encrypted history and missing keys, stable identities, invitation validation and reuse, mutual trust, text/code acknowledgements, duplicate handling, binary/empty files, pause/resume, interrupted-file recovery, unknown-device denial, restart reconciliation, settings, local deletion and revocation.

Browser inspection exercised setup, navigation, settings and pairing controls. A UI binding problem discovered during that inspection was fixed. Desktop CSS geometry was checked at 1180 × 820 and the narrow layout was visually inspected. The browser's full desktop screenshot capture was unreliable, so it is not evidence of a complete visual audit. Native Windows startup was observed as a running Ping window/process with the listener active; full native UI automation stalled and is not counted as passed.

Use the latest `TestResults/results.json` and generated build output as the authoritative local results. Android APK packaging and Windows portable output are provided when their builds complete. No Mac binary can be built or validated from this Windows machine.

## 0.2.3 changes

- Smaller apps: the Android APK went from 110 MB to 18 MB and the Windows folder from 313 MB to 128 MB. Unused library code is removed, the APK is for real phones only (arm64), and unused Windows AI, search and widget parts are left out.
- Saved chats and network messages use build-time generated serialization, so removing unused code cannot affect them.
- Android can send again: the name used for connections contained a space, which Android rejects.
- The chat stays visible when the phone keyboard opens.
- Checks: 20/20 integration tests. The Windows build was driven through pairing, text and files both ways. An x64 copy of the Android build was driven on an Android 16 emulator through pairing, text both ways and receiving a file. Not tested: a real phone, sending a file from Android, scanning a real QR code, and the Android 17 permission prompt.
- For an emulator build, add `-p:PingAndroidCpu=x64`.

## 0.2.2 changes

- Android 17 asks for local network access. Without it the system blocks every connection to nearby devices.
- Discovery and the listener recover by themselves after a network drop, instead of stopping until a restart.
- Android suggests the phone's model as its name instead of "localhost".
- Mac build script, entitlements and guide. Not yet run on a Mac.

## 0.2.1 checks

- 20/20 integration checks passed after the redesign.
- Browser review with live engines at 1280 × 820, 860 × 720 and 390 × 800: dropping files on list rows, map nodes and empty space, two drops in quick succession, pasting an image, pasting Office text, forwarding a file, queueing for an offline device and cancelling it.
- The self-contained Windows build opened with separate data, hid to the tray on close and was revealed by a second launch. The Android project compiles; no APK was packaged.
- File drops and pastes were simulated in the browser. The operating system's file chooser and a real drag from Explorer were not exercised.

## 0.2 checks

- 20/20 integration checks passed, including unread markers, code indentation, and an impostor being refused while a moved device is found again.
- Browser review used live engines as peers at 1180 × 820 and 390 × 800, in light and dark: home, chat, files, settings, Quick Ping, device details, and pairing from both sides.
- The self-contained Windows build was run with separate data. Closing hid it to the tray, a second launch revealed the first window, and the global shortcut was registered. Tray menu clicks, notifications and sound were not exercised.
- The Android project compiles with the scanner. No 0.2 APK was packaged. macOS was not built.

## 0.1 handoff results

- 17/17 integration checks passed, including required envelope fields, duplicate-delivery tombstones, interrupted transfer recovery and offline reconnection.
- The shared solution builds successfully with zero compiler warnings/errors. The native Windows release publishes as a self-contained folder, and the packaged executable was observed running with a Ping window.
- The Android release target packages an APK. Android `apksigner` verifies its v2 and v3 signatures. It is signed with an Android **debug/test certificate**, not a production release key. Installation, launch and physical-device interoperability are not yet verified.
- Final browser checks confirm the composer, live pairing input, invalid-invitation feedback and Quick Ping input. `artifacts/screenshots/ping-chat.jpg` shows a labeled synthetic conversation produced by real local TLS transfers; it is not seeded into the product.
- Windows and Android outputs remain unsigned/test-signed previews. No public release, store submission or remote deployment was performed.
