namespace Ping.Core;

public enum DeliveryState { Pending, Sending, Delivered, Failed, Paused, Cancelled }
public enum MessageKind { Text, Code, File }

public sealed record Peer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    /// <summary>Learned from the device itself over an authenticated connection.</summary>
    public string? Bluetooth { get; set; }
}

public sealed record ChatMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PeerId { get; set; } = "";
    public bool Outgoing { get; set; }
    public MessageKind Kind { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public DeliveryState State { get; set; } = DeliveryState.Pending;
    public string? FileName { get; set; }
    public string? LocalPath { get; set; }
    public long Size { get; set; }
    public string? Sha256 { get; set; }
    public bool Pinned { get; set; }
    public string? ReplyTo { get; set; }
    public string? Error { get; set; }
    /// <summary>Local-only marker for incoming messages; omitted when false so it never appears on the wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unread { get; set; }
}

public sealed record PingSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string Theme { get; set; } = "light";
    public string DownloadDirectory { get; set; } = "";
    public bool DiscoveryEnabled { get; set; } = true;
    public bool NotificationPreviews { get; set; }
    public bool EnterToSend { get; set; } = true;
    public bool Onboarded { get; set; }
    public bool RunInBackground { get; set; } = true;
    public bool DesktopNotifications { get; set; } = true;
    public bool Sounds { get; set; } = true;
}

public sealed record AppState
{
    public List<Peer> Peers { get; set; } = [];
    public List<ChatMessage> Messages { get; set; } = [];
    public HashSet<string> ReceivedIds { get; set; } = [];
    public PingSettings Settings { get; set; } = new();
}

public sealed record NearbyDevice(string Id, string Name, string Platform, string Host, int Port, DateTimeOffset Seen);
public sealed record TransferProgress(long Bytes, long Total, double BytesPerSecond);
public sealed record PairingInvitation(int Version, string Host, int Port, string Fingerprint, string Token, string Name, DateTimeOffset Expires);
public sealed record EngineOptions(string DataDirectory, int Port = 47821, bool Discovery = true, string? ListenAddress = null);

internal sealed record Packet
{
    [System.Text.Json.Serialization.JsonRequired]
    public int Version { get; init; } = 1;
    [System.Text.Json.Serialization.JsonRequired]
    public string Type { get; init; } = "";
    public string? Token { get; init; }
    public string? Name { get; init; }
    public string? Platform { get; init; }
    public int Port { get; init; }
    public ChatMessage? Message { get; init; }
    public long Offset { get; init; }
    public string? Error { get; init; }
    public string? Bluetooth { get; init; }
    /// <summary>Set while nobody is looking at the sending device, to ask for fewer check-ins. Older versions ignore it.</summary>
    public bool Resting { get; init; }
}
