using System.Text.Json.Serialization;

namespace Ping.Core;

/// <summary>Everything Ping saves or sends. Generated at build time, so trimmed builds cannot lose any of it.</summary>
[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AppState))]
[JsonSerializable(typeof(Packet))]
[JsonSerializable(typeof(NearbyDevice))]
[JsonSerializable(typeof(PairingInvitation))]
[JsonSerializable(typeof(AssistantRequest))]
[JsonSerializable(typeof(AssistantReply))]
internal sealed partial class PingJson : JsonSerializerContext;
