using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ping.Core;

internal sealed record AssistantRequest(string Action, string? Device = null, string? Text = null, bool Code = false, string? Path = null);
internal sealed record AssistantReply(string Text, bool Failed = false);

/// <summary>
/// Lets the assistant helper on this computer ask the running Ping to list devices and send. It can never read messages, pair or change settings,
/// and the user confirms everything it sends in Ping's own window.
/// The named pipe is open to this user account only and is not reachable from the network.
/// </summary>
internal sealed class AssistantLink(PingEngine engine, string dataDirectory, string? appDirectory = null)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static string PipeName(string dataDirectory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        return "Ping-assistant-" + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path)))[..16];
    }

    public async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(PipeName(dataDirectory), PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                _ = AnswerAsync(pipe, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (pipe is not null) await pipe.DisposeAsync();
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using (pipe)
            {
                using var reader = new StreamReader(pipe, Utf8, false, 4096, true);
                AssistantReply reply;
                try
                {
                    var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
                    reply = await HandleAsync(JsonSerializer.Deserialize<AssistantRequest>(line ?? "", EncryptedStateStore.Json) ?? throw new ArgumentException("Empty request."), ct);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or TimeoutException or JsonException)
                {
                    reply = new AssistantReply(ex.Message, true);
                }
                await pipe.WriteAsync(Utf8.GetBytes(JsonSerializer.Serialize(reply, EncryptedStateStore.Json) + "\n"), ct);
                await pipe.FlushAsync(ct);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task<AssistantReply> HandleAsync(AssistantRequest request, CancellationToken ct)
    {
        var state = engine.Snapshot;
        if (!state.Settings.AssistantAccess) return new AssistantReply("Sending from AI assistants is turned off. Ask the user to turn on \"Allow AI assistants to send\" in Ping's settings.", true);
        switch (request.Action)
        {
            case "list":
                return new AssistantReply(state.Peers.Count == 0 ? "No devices are paired with Ping yet. The user can pair one in the Ping app." : string.Join("\n", state.Peers.Select(Describe)));
            case "text":
            {
                var peer = Find(state.Peers, request.Device);
                if (string.IsNullOrWhiteSpace(request.Text)) throw new ArgumentException("There is no text to send.");
                if (Encoding.UTF8.GetByteCount(request.Text) > 256 * 1024) throw new ArgumentException("Keep a text message below 256 KiB. Send larger content as a file.");
                if (await RefusalAsync(new AssistantAsk(NewId(), peer.Id, request.Code ? MessageKind.Code : MessageKind.Text, request.Text, 0), ct) is { } refusal) return refusal;
                return await ReportAsync("The message", peer, await engine.SendTextAsync([peer.Id], request.Text, request.Code ? MessageKind.Code : MessageKind.Text), ct);
            }
            case "file":
            {
                var peer = Find(state.Peers, request.Device);
                var path = CheckPath(request.Path, state.Settings.DownloadDirectory);
                PingEngine.ValidateFileName(Path.GetFileName(path));
                // Kept open while the user decides, so that what they approved cannot be swapped for something else.
                await using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                if (await RefusalAsync(new AssistantAsk(NewId(), peer.Id, MessageKind.File, path, content.Length), ct) is { } refusal) return refusal;
                return await ReportAsync(Path.GetFileName(path), peer, await engine.QueueFileAsync([peer.Id], Path.GetFileName(path), content, ct), ct);
            }
            default: throw new ArgumentException("Ping does not support this action. Update Ping, then try again.");
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    /// <summary>Asks the user in Ping's window. Returns what to tell the assistant when it may not send, or null when it may.</summary>
    private async Task<AssistantReply?> RefusalAsync(AssistantAsk ask, CancellationToken ct) => await engine.AskUserAsync(ask, ct) switch
    {
        // The setting may have been turned off while the question was open.
        true => engine.Snapshot.Settings.AssistantAccess ? null : new AssistantReply("Sending from AI assistants was turned off. Nothing was sent.", true),
        false => new AssistantReply("The user chose not to send this. Nothing was sent. Do not try again unless they ask.", true),
        null => new AssistantReply("The user did not answer the question in Ping in time. Nothing was sent. Ask them before trying again.", true)
    };

    private string Describe(Peer peer) => $"- {Clean(peer.Name)} ({Clean(peer.Platform)}, {(engine.IsOnline(peer.Id) ? "online" : "offline")}, id {peer.Id[..12]})";
    // Names are chosen on other devices, so they must not be able to add lines to what the assistant reads.
    private static string Clean(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());

    private Peer Find(List<Peer> peers, string? device)
    {
        device = device?.Trim();
        if (string.IsNullOrEmpty(device)) throw new ArgumentException("Say which device to send to.");
        var matches = peers.Where(p => string.Equals(p.Name, device, StringComparison.OrdinalIgnoreCase) || string.Equals(Clean(p.Name), device, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && device.Length >= 12) matches = peers.Where(p => p.Id.StartsWith(device, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1) return matches[0];
        var list = string.Join("\n", (matches.Length > 1 ? matches : peers.ToArray()).Select(Describe));
        throw new ArgumentException(matches.Length > 1 ? "More than one device has this name. Use the id instead:\n" + list : peers.Count == 0 ? "No devices are paired with Ping yet." : "No paired device has this name. Paired devices:\n" + list);
    }

    private string CheckPath(string? path, string downloads)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Give the full path of the file.");
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new ArgumentException("Give a normal file path.");
        path = Path.GetFullPath(path);
        if (Directory.Exists(path)) throw new ArgumentException("This is a folder. Ping sends files, so zip the folder first.");
        if (!File.Exists(path)) throw new ArgumentException("There is no file at " + path);
        // Links are followed first, so one elsewhere cannot lead to Ping's own keys and history.
        path = Resolve(path); downloads = Resolve(downloads);
        // The Windows app keeps its keys beside the data folder, not in it. Downloads are inside it by default and may be sent.
        string[] own = [Resolve(dataDirectory), Resolve(appDirectory ?? dataDirectory)];
        if (own.Any(folder => Inside(path, folder)) && !(Inside(downloads, own[0]) && Inside(path, downloads))) throw new ArgumentException("Ping's own data cannot be sent.");
        return path;
    }
    private static string Resolve(string path)
    {
        path = Path.GetFullPath(path);
        for (var part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            FileSystemInfo item = Directory.Exists(part) ? new DirectoryInfo(part) : new FileInfo(part);
            if (item.LinkTarget is null || item.ResolveLinkTarget(true) is not { } target) continue;
            path = part.Length == path.Length ? target.FullName : Path.Combine(target.FullName, Path.GetRelativePath(part, path));
            part = target.FullName;
        }
        return path;
    }
    private static bool Inside(string path, string folder) => path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>Waits briefly, so the assistant can say whether it arrived instead of only that it was queued.</summary>
    private async Task<AssistantReply> ReportAsync(string what, Peer peer, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var name = Clean(peer.Name);
        for (var i = 0; i < 100; i++)
        {
            if (engine.StateOf(ids[0]) is not { } status) return new AssistantReply($"{what} was removed in Ping before it was delivered to {name}.", true);
            if (status == DeliveryState.Delivered) return new AssistantReply($"{what} was delivered to {name}.");
            if (status is DeliveryState.Cancelled or DeliveryState.Paused) return new AssistantReply($"{what} was {(status == DeliveryState.Paused ? "paused" : "cancelled")} in Ping before it was delivered to {name}.", true);
            if (i >= 10 && !engine.IsOnline(peer.Id)) break;
            await Task.Delay(100, ct);
        }
        return new AssistantReply(engine.IsOnline(peer.Id) ? $"{what} is still being sent to {name}. Ping will finish it by itself; do not send it again." : $"{name} is offline. {what} is queued, and Ping will deliver it when the device is back; do not send it again.");
    }

    /// <summary>Called by the helper. Every request uses its own short connection, so the helper survives a restart of Ping.</summary>
    public static async Task<AssistantReply> AskAsync(string dataDirectory, AssistantRequest request, CancellationToken ct)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName(dataDirectory), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000, ct);
            await pipe.WriteAsync(Utf8.GetBytes(JsonSerializer.Serialize(request, EncryptedStateStore.Json) + "\n"), ct);
            await pipe.FlushAsync(ct);
            using var reader = new StreamReader(pipe, Utf8, false, 4096, true);
            var line = await reader.ReadLineAsync(ct);
            if (line is null) return new AssistantReply("Ping closed before it answered. Check in Ping whether it was sent before trying again.", true);
            return JsonSerializer.Deserialize<AssistantReply>(line, EncryptedStateStore.Json)!;
        }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException) { return new AssistantReply("Ping is not running. Ask the user to open Ping on this computer, then try again.", true); }
        catch (IOException) { return new AssistantReply("The connection to Ping was lost. Check in Ping whether it was sent before trying again.", true); }
    }
}
