# Ping protocol v1

Default peer port: TCP 47821. Discovery hints: IPv4 UDP broadcast 47822. Discovery is currently a small Ping-specific beacon, not mDNS/DNS-SD. Beacons go to the general broadcast address and to the broadcast address and gateway of each private network. They are untrusted hints: an endpoint is saved only after the pinned certificate completes a handshake there. IPv6 discovery is not implemented.

Each operation opens a mutually authenticated TLS connection. Control frames are a four-byte unsigned-range, big-endian length followed by UTF-8 JSON. Frames outside 2..1,048,576 bytes are rejected before allocation. JSON has a required protocol version. Text is further limited to 256 KiB; larger content should be a file.

| Operation | Response and behavior |
| --- | --- |
| `Pair` | Consume a valid one-use token, store the presented identity/address/port, reply `Ack` with device details |
| `Hello` | Verify trusted identity, reply `Ack`; used for reachability. Both sides may include a Bluetooth address, and the caller its port |
| `Collect` | Fallback only. The answering side sends each waiting `Text` or `File` on this connection, as if it had dialled, then `Ack` |
| `Text` | Validate ID and kind, persist content and duplicate-delivery receipt, then reply `Ack` |
| `File` | Validate metadata and trusted sender; reply `Ready` with persisted partial offset, `Complete` for an already received ID, or `Full` when it does not fit on the device (since 1.0.6; the sender pauses, and earlier versions retry later) |

After `Ready`, exactly `Size - Offset` raw binary bytes follow. The receiver writes to its partial file, verifies SHA-256, moves it into the final destination and persists completion before sending `Ack`. Interrupted streams retain their partial files. Retrying the same message ID resumes from the receiver's offset. File bodies do not share the control-frame size limit.

Message IDs are 32 hexadecimal characters. Duplicate-delivery keys combine the peer fingerprint and message ID. Receipt tombstones survive local message deletion so a lost acknowledgement cannot resurrect deleted content. `Text` and `File` carry the sender's current time as `clock`. The receiver uses only the age, `clock - created`, and places the message that long before its own time, so a wrong clock on either side does not matter. Without `clock`, or with an age that is negative or over a year, the arrival time is used.

Each device has two independent outgoing lanes, one for text and one for files, with one operation at a time in each. Text keeps its order: a text that is being retried holds back later texts to that device. A failed file is passed over until its retry. Heartbeat probes run beside the queue. A connection attempt times out after five seconds, with a five-second retry delay. Active transfers refresh a 60-second inactivity deadline as bytes progress. Heartbeat probes run about every eight seconds; a device appears offline after 20 seconds without successful activity. Discovery beacons are emitted every five seconds when enabled. The listener bounds concurrent accepted operations to eight.

## Fallback link

When no address answers, an Android phone dials a paired Windows PC over Bluetooth RFCOMM (service `6f1d2b7e-5b0c-4f0e-9a53-70696e673031`) and runs the same TLS session on it. Android hides its own Bluetooth address, so the PC never dials. One conversation runs at a time. The phone visits with `Collect` about every eight seconds, or every 30 seconds after a failure. The network is still probed, and is used again as soon as it answers.

This protocol is private to Ping and may change between versions. There is no compatibility with LocalSend or other LAN messaging applications.
