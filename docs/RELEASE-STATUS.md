# Ping 1.0 status

What 1.0 does, how it was checked, and what it leaves out.

## Implemented

- Network page: a map and table of paired devices with status, address and queued messages. Solid links are online, dashed are offline, dotted are nearby but unpaired.
- One sending path: type in a chat, or drop, paste or pick files. Files dropped on a device go straight to it. Dropped elsewhere, they open Send, where one click on a device sends them. With a single paired device they go directly.
- Code is recognised automatically (or with ``` fences) and shown with line numbers. There is no code mode to switch.
- Two-pane desktop layout, single-pane mobile layout, light/dark/system appearance, reduced-motion support and optional synthesised sounds.
- Persistent unread markers, separate drafts per chat, large emoji, clickable http/https links and automatic return to the newest message.
- Windows tray icon with unread badge, close-to-tray, single running copy and global Ctrl+Shift+Space Quick Ping.
- Notifications on Windows, Android and Mac while Ping is not in front. Clicking one opens that chat. All three keep receiving after the window is closed.
- Android camera scanning of pairing invitations, and Ping in the Share menu of other apps.
- Fallbacks without a shared network: phone hotspots, then Bluetooth between Android and Windows.
- Windows setup file with a Start menu entry, updates and uninstall.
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
- Build/publish scripts, integration runner and a Windows CI artifact workflow. It runs on GitHub for every push.

## Not in 1.0

- Physical Android and Mac interoperability, long-running foreground/background behavior and lifecycle recovery tests.
- Bluetooth on macOS, between two phones, or between two computers.
- Explorer context menu; starting with the Mac; macOS global shortcut and Share integration. The new Mac menu-bar implementation still needs a native Mac build and test.
- Read receipts, editing sent messages, Markdown rendering and syntax-colored code blocks.
- Directory transfer, video/PDF previews, file/storage cleanup controls and per-peer quotas.
- mDNS/DNS-SD, IPv6 discovery and more thorough compatibility negotiation.
- SQLite/SQLCipher persistence from the original proposal. Ping uses an AES-GCM encrypted JSON snapshot; history operations currently rewrite the snapshot and are unsuitable for unbounded history sizes.
- Local biometric/app lock, certificate rotation, optional encrypted attachments, code signing, Mac notarization and store submission.
- Accessibility/contrast audit, automated browser/component coverage, high-volume and multi-device performance testing.

## Validation

The executable integration suite runs two independent engines over real loopback TLS connections. It covers framing/version validation, filename handling, encrypted history and missing keys, stable identities, invitation validation and reuse, mutual trust, text/code acknowledgements, duplicate handling, binary/empty files, pause/resume, interrupted-file recovery, unknown-device denial, restart reconciliation, settings, local deletion and revocation.

Browser inspection exercised setup, navigation, settings and pairing controls. A UI binding problem discovered during that inspection was fixed. Desktop CSS geometry was checked at 1180 × 820 and the narrow layout was visually inspected. The browser's full desktop screenshot capture was unreliable, so it is not evidence of a complete visual audit. Native Windows startup was observed as a running Ping window/process with the listener active; full native UI automation stalled and is not counted as passed.

Use the latest `TestResults/results.json` and generated build output as the authoritative local results. Android APK packaging and Windows portable output are provided when their builds complete. No Mac binary can be built or validated from this Windows machine.

## 1.0.6 changes

- Android: the page keeps clear of the status bar, the navigation bar and the keyboard, and the system icons match Ping's light or dark theme. Before, the header sat partly under the status bar, and on some phones the keyboard covered the message box.
- A file that does not fit is refused before any of it is sent. Both devices say why, and the sender can resume it once there is room.
- Ping starts by itself: in the tray after signing in to Windows (installed copies only), and in the background after an Android phone restarts and is unlocked, or after Ping is updated. On by default, with a switch in Settings. Not on Mac.
- 45/45 integration tests, one of them new.
- Android 16 emulator: a file too large for a nearly full phone, resuming it with identical content, receiving after a restart and after an update without opening Ping, the keyboard, and both themes. Ping stopped responding a few times on the busy emulator, cause not settled; 1.0.5 and 1.0.6 then used similar CPU in the same steps without stalling.
- Windows: the hidden start, no window appearing, opening it afterwards, and the setup file's install and uninstall with a test name. Not checked: a real sign-in to Windows, a real phone, Android 15 or earlier. The Mac code has not been compiled or run.

## 1.0.5 changes

- Received files are saved in the normal Downloads folder on Windows, Android and Mac, under their own names. A second file with the same name becomes `name (1)`; nothing already there is replaced. Before, they went into Ping's own folder, which other apps cannot see on Android.
- Files received by earlier versions are moved there the first time Ping starts. A folder chosen in Settings is kept.
- The chat says where a received file was saved, and on Android the folder button opens Downloads.
- Android 10 and earlier ask for storage permission. If it is refused, or the folder cannot be written to, files stay in Ping's own folder.
- Checked with 44/44 integration tests and on an Android 16 emulator: receiving an APK, a photo and two files with the same name, opening a photo, the folder button, and moving older files. Not checked on Android 10 or earlier, or on a real phone. The Mac code has not been compiled or run.
- Known: in the emulator, Ping's header sat partly under the status bar. Fixed in 1.0.6.

## 1.0.4 changes

- A device that is closed or not answering no longer delays messages to other devices. Each device has its own queue, and large files do not hold up text.
- Text arrives in the order it was sent, and messages show when they were sent instead of when they arrived. The sent time needs this version on both devices.
- Windows: an MCP helper lets Claude, Codex and similar assistants list devices and send text or files. Off by default, and Ping asks the user to approve every message and file. Checked with the release build and a scripted client, not yet from inside Claude or Codex. Not available on Mac or Android.
- Ping's copies of sent files are deleted with their messages. Copies left by earlier versions are deleted at the next start.
- 43/43 integration tests, 15 of them new. The 1.0.4 setup file passed install, update and uninstall checks beside the real copy, and the installed app sent nothing while its question went unanswered. Send and Don't send were clicked in the browser host, not yet in the Windows app. The setup file is not signed. The 1.0.4 APK is built and signed with the same development key as 1.0.2; it has not been run on a phone yet.

## 1.0.3 changes

- README now explicitly states that anyone can use the public repository. `127.0.0.1` limits only the optional browser control panel, not LAN sharing or who can install Ping.
- Message actions have their own wrapping row below each bubble at every screen size. Expanding More cannot place controls over a neighbouring message. Mobile actions remain visible and have 40-pixel touch targets. Code/file cards are constrained to their message column.
- Windows quit now waits for engine shutdown before terminating, and a failed tray setup disposes its partially created icon.
- Android foreground-service startup is coalesced, notification permission changes refresh the running notice, and headless service restarts initialize notifications and respect saved background/paired-device settings. Service shutdown releases transfer wake locks.
- QR scanning runs on the UI thread, pauses when the native window is inactive, and stops before returning a scanned invitation. Cancellation/dismissal completes once, and repeated invalid frames are throttled.
- Mac source adds a menu-bar icon, open/reopen/Quick Ping/quit actions, unread badge, graceful shutdown, camera scanning, and the camera permission/entitlement. Mac Catalyst global hotkeys remain unsupported by the current desktop library; use the menu bar or the in-app shortcut.
- A manual GitHub Actions Mac workflow and architecture-specific ZIP/report generation are prepared. The workflow has not been run yet. Unsigned artifacts are validation builds; signing, keychain access, notarization and physical Mac testing are still required.
- Checks so far: shared solution and Windows debug build passed with zero warnings/errors; 28/28 engine checks passed. The Android debug build also passed, but it has not been run on a phone and no new APK is provided yet. New Mac native code has not been compiled/run on a Mac. Further validation results should be recorded here before declaring this daily-use ready.

## 1.0.2 changes

- Android keeps receiving after Ping is closed, and shows a notification for each device that sent something. Android requires a small permanent notification for this. "Keep running when closed" in Settings turns it off.
- Windows: clicking a notification opens Ping at that chat. The tray library ignored those clicks. The window now also comes to the front when Windows refuses to give it the keyboard.
- Mac: the same notifications, and closing the window no longer quits Ping. **Compiled against Apple's definitions only. Not run on a Mac.**
- While nobody is looking at Ping on the phone, both sides check in about once a minute instead of every 8 seconds, to save its battery. Messages still go out at once.
- 28/28 integration tests, one of them new.
- Checked on an Android 16 emulator: message and notification with the window closed, after Android restarted Ping, and opening the chat from the notification. Phones from some makers stop background apps anyway, unless Ping is allowed in their battery settings.

## 1.0.1 changes

- Received app files (APK) can be installed from Ping on Android. Ping did not declare the permission that Android's installer requires, so the installer closed without a message. Android still asks before installing.
- The "Open with" list shows the file's own name, without an internal code in front.

## 1.0 changes

- Bluetooth as the last fallback. The phone learns the PC's address over the encrypted connection, then dials it when no network works. The PC's messages are collected on the same connection. The same certificate pinning applies, and pairing over Bluetooth is refused.
- Beacons go to every private network and its gateway, so a computer on a phone's hotspot finds the phone. An authenticated hello also updates the other side's address.
- 27/27 integration tests, 7 of them new. They use a simulated link: both directions, files, a cut connection, strangers, and returning to the network.
- Windows: the Bluetooth service starts on a real adapter. Pairing, text and files were driven through the finished app. The setup file passed install, update and uninstall checks.
- Android emulator: sharing two photos, the Bluetooth offer and permission, and dialling the learned address. No computer could answer there.
- The APK is signed with a development key, and the setup file is not signed.
- The owner confirmed that Bluetooth works with a real phone.
- **Not tested: a real phone hotspot and any Mac.**

## 0.2.4 changes

- Android: Ping is in the Share menu of other apps, for one file, several files, or text and links. Sharing always asks which device to send to, because any app can open Ping this way.
- Shared file paths and Ping's own storage are refused, so another app cannot use sharing to pull out private data. File names Windows does not allow are cleaned up.
- The phone keyboard no longer covers the device list.
- Checked on an Android 16 emulator: two photos shared from the Files app arrived identical, a link shared while Ping was closed arrived, and private file addresses were ignored. Not tested on a real phone.

## 0.2.3 changes

- Smaller apps: the Android APK went from 110 MB to 18 MB and the Windows folder from 313 MB to 128 MB. Unused library code is removed, the APK is for real phones only (arm64), and unused Windows AI, search and widget parts are left out.
- Saved chats and network messages use build-time generated serialization, so removing unused code cannot affect them.
- Android can send again: the name used for connections contained a space, which Android rejects.
- The chat stays visible when the phone keyboard opens.
- Checks: 20/20 integration tests. The Windows build was driven through pairing, text and files both ways. An x64 copy of the Android build was driven on an Android 16 emulator through pairing, text both ways and receiving a file. Not tested: a real phone, sending a file from Android, scanning a real QR code, and the Android 17 permission prompt.
- Windows setup file. Checked on Windows 11: install, Start menu entry, update while Ping is open, uninstall, and refusing a folder that holds other files. It is not code-signed, so Windows may warn before it runs.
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
