# Security design

Ping uses the platform TLS implementation through `SslStream`, with TLS 1.2/1.3 and certificate fingerprint pinning. Every device creates an independent RSA certificate. A saved fingerprint is the device identity; display names and discovery packets are not authentication.

## Pairing

Creating an invitation authorizes one device possessing that invitation to pair. The invitation includes a random 256-bit bearer token, the host's address, certificate fingerprint and expiry. It must travel through a trusted channel. Possession grants permission to send content; it is not merely a discovery code. A new invitation replaces the prior one. Tokens exist only in memory on the issuing device and expire after five minutes. The token is sent inside the fingerprint-verified TLS session, never in discovery beacons.

Both sides present a certificate. An untrusted inbound certificate can complete a TLS handshake solely to submit a pairing request. The application rejects all content operations from identities absent from the trusted list. A valid invitation is consumed before trust is persisted. Reusing an invitation or using a revoked identity cannot authorize content operations. TLS resumption is disabled so identity checks occur on each connection. There is no global certificate-validation bypass or public unauthenticated content endpoint.

Certificate pins intentionally replace public-CA hostname validation for this peer protocol. The certificate is self-issued and has no public hostname. Five-year certificate rotation and trust migration still need a user-facing implementation in a later version.

## Local data

`history.ping` is a versioned AES-256-GCM envelope. Every save has a fresh random nonce and authenticates the format label. Writes use a temporary file followed by replacement; in-memory state becomes visible only after a successful save. Missing keys or invalid ciphertext cause startup to stop without overwriting the existing history. Do not copy or restore encrypted history without its OS-protected identity and encryption key.

The Windows fallback secret store calls current-user DPAPI. Native apps use MAUI SecureStorage. A compromised device/account can still access data available to that user. The optional non-Windows browser host stores secret files with owner-only permissions; use the native app for OS-backed secret storage.

File bodies are streamed to disk without base64 encoding. Source copies and received attachments are not encrypted by Ping at rest. Paused incoming transfers leave `.ping-part` files for recovery. Ping's copy of a sent file is deleted when the last message that uses it is deleted or cleared; unused copies are also deleted at startup. Clearing history leaves received attachments, partial files and duplicate-delivery tombstones on disk. Secure erasure and a storage-management interface are not implemented.

## AI assistant helper

`Ping.App.exe --mcp` is a Model Context Protocol server over standard input and output. It holds no keys and does not open Ping's data. It passes requests to the running Ping over a named pipe that only the same Windows account can open; nothing listens on the network. Ping refuses every request until **Allow AI assistants to send** is on.

The only actions are listing paired devices (name, platform, online state, shortened ID), sending text and sending one file. Messages, received files and settings cannot be read, and Ping refuses to send its own files: history, outgoing copies and the key store, which the Windows app keeps in a separate `Settings` folder. Downloads can be sent. This guards against mistakes; it cannot stop an assistant that may also run commands from copying such a file elsewhere first. The Windows key store is encrypted for the Windows account. With the setting on, any program running under the same account can use the pipe, and an assistant can ask to send any other file that account can read, but only to devices already paired.

Ping's own window asks the user to approve every message and file, showing the full text, or the file's name, size and real path. Nothing is queued before that. A question expires after 45 seconds, and is refused at once if Ping has no window to show it in. **Send** stays disabled for a moment after the question appears, the keyboard starts on **Don't send**, and there is no "always allow". The file is held open during the question, so on Windows its content cannot be changed after approval. This protects against a misled assistant, not against malware: a program with full access to the Windows account could click the button itself.

## File handling

Incoming file names reject path separators, drive syntax, control characters, reserved Windows names and trailing dots/spaces. A finished file goes into the user's Downloads folder under its own name. The name is reserved before the file is moved there, and a number is added when it is taken, so a transfer never replaces an existing file. Other apps that can read Downloads can read received files. Each transfer has a per-message receive lock. Resume metadata must match the initial offer. A SHA-256 checksum is checked before completion; a mismatched partial file is discarded. Ping never executes a received attachment automatically.

A file is refused before any of it is sent when it would leave less than 16 MB free. This is not a quota: a paired device can still fill the rest.

All paired devices may send files without per-transfer approval. Pair only devices you control. Disk quotas, malicious-file scanning and per-peer transfer rate limits remain future work.

## Localhost UI

The browser host binds to `127.0.0.1`, never the LAN address. It checks Host and Origin headers, uses Blazor antiforgery protection, sends restrictive response headers and checks browser Fetch Metadata for file/preview routes. Browser downloads use attachment disposition. Only raster image types are eligible for inline previews, limited to 8 MiB. SVG and HTML attachments are not rendered inline.

Other software running as the same local user is outside this host's protection boundary. The native MAUI app does not open a localhost management web server.

## Verification boundary

The integration suite verifies functional authorization, pin-based pairing, revocation, storage correctness, framing, duplicate delivery and file integrity. These checks are not a security audit. Production release requires dependency review, protocol review, resource-exhaustion tests, signing and physical-device testing. Report issues privately to the repository owner; a public security contact has not yet been configured.

## Bluetooth fallback

The Bluetooth socket itself is not authenticated or encrypted by the operating system. It carries the same mutually authenticated, certificate-pinned TLS session as the network, and unknown identities are refused before any content. Pairing is refused over Bluetooth. A PC shares its Bluetooth address only with paired devices. It accepts Ping's service while Bluetooth is on, but Ping does not make the PC discoverable.

## Shared from other Android apps

Any Android app can open Ping with content. Nothing is sent until someone chooses a device. File paths and Ping's own storage are refused.

## Changed addresses (0.2)

If a paired device stops answering at its saved address, Ping may try an address announced through discovery for the same identity. The announcement is only a hint. The new address is saved after a TLS handshake proves the pinned certificate, so another device announcing that identity is refused. Turning discovery off on either device disables this recovery.
