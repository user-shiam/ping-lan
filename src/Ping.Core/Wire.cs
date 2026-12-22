using System.Buffers.Binary;
using System.Text.Json;

namespace Ping.Core;

internal static class Wire
{
    public const int MaxControlBytes = 1024 * 1024;
    public static async Task WriteAsync(Stream stream, Packet packet, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(packet, EncryptedStateStore.Json);
        if (data.Length > MaxControlBytes) throw new InvalidDataException("Message is too large.");
        var header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        await stream.WriteAsync(header, ct); await stream.WriteAsync(data, ct); await stream.FlushAsync(ct);
    }
    public static async Task<Packet> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4]; await stream.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 2 or > MaxControlBytes) throw new InvalidDataException("Invalid frame length.");
        var data = new byte[length]; await stream.ReadExactlyAsync(data, ct);
        var packet = JsonSerializer.Deserialize<Packet>(data, EncryptedStateStore.Json) ?? throw new InvalidDataException("Empty frame.");
        if (packet.Version != 1) throw new InvalidDataException("Incompatible Ping version.");
        if (string.IsNullOrEmpty(packet.Type)) throw new InvalidDataException("Missing operation type.");
        return packet;
    }
}
