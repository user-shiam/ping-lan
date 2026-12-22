# Ping protocol v1

Default peer port: TCP 47821. Discovery hints: IPv4 UDP broadcast 47822. Discovery is currently a small Ping-specific beacon, not mDNS/DNS-SD. Beacons are untrusted and never update an existing peer's saved endpoint or grant trust. IPv6 discovery and DHCP endpoint migration are not implemented.

Each operation opens a mutually authenticated TLS connection. Control frames are a four-byte unsigned-range, big-endian length followed by UTF-8 JSON. Frames outside 2..1,048,576 bytes are rejected before allocation. JSON has a required protocol version. Text is further limited to 256 KiB; larger content should be a file.

| Operation | Response and behavior |
| --- | --- |
| `Pair` | Consume a valid one-use token, store the presented identity/address/port, reply `Ack` with device details |
| `Hello` | Verify trusted identity, reply `Ack`; used for reachability |
| `Text` | Validate ID and kind, persist content and duplicate-delivery receipt, then reply `Ack` |
| `File` | Validate metadata and trusted sender; reply `Ready` with persisted partial offset, or `Complete` for an already received ID |

After `Ready`, exactly `Size - Offset` raw binary bytes follow. The receiver writes to its partial file, verifies SHA-256, moves it into the final destination and persists completion before sending `Ack`. Interrupted streams retain their partial files. Retrying the same message ID resumes from the receiver's offset. File bodies do not share the control-frame size limit.

Message IDs are 32 hexadecimal characters. Duplicate-delivery keys combine the peer fingerprint and message ID. Receipt tombstones survive local message deletion so a lost acknowledgement cannot resurrect deleted content. Device-provided timestamps are not trusted as the receiving device's local arrival time.

The queue supports at most two concurrent outgoing operations. A connection attempt times out after five seconds, with a five-second retry delay. Active transfers refresh a 60-second inactivity deadline as bytes progress. Heartbeat probes run about every eight seconds; a device appears offline after 20 seconds without successful activity. Discovery beacons are emitted every five seconds when enabled. The listener bounds concurrent accepted operations to eight.

This protocol is internal to the preview and may change before 1.0. There is no compatibility with LocalSend or other LAN messaging applications.
