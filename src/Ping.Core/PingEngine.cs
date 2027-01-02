using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Ping.Core;

public sealed class PingEngine : IAsyncDisposable
{
    private readonly EngineOptions options;
    private readonly ISecretStore secrets;
    private readonly EncryptedStateStore store;
    private readonly SemaphoreSlim mutations = new(1);
    private readonly SemaphoreSlim initialization = new(1);
    private readonly SemaphoreSlim connections = new(8);
    private readonly object stateLock = new();
    private readonly object invitationLock = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> sends = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> online = new();
    private readonly ConcurrentDictionary<string, byte> restingPeers = new();
    private volatile bool resting, greetNow;
    private readonly ConcurrentDictionary<string, NearbyDevice> nearby = new();
    private readonly ConcurrentDictionary<string, TransferProgress> progress = new();
    private readonly ConcurrentDictionary<string, byte> receiving = new();
    private readonly ConcurrentDictionary<int, Task> handlers = new();
    private AppState state = new();
    private X509Certificate2? certificate;
    private TcpListener? listener;
    private Task? movingDownloads, acceptLoop, queueLoop, discoveryLoop, assistantLoop;
    private PairingInvitation? invitation;
    private bool started;
    private int disposed;
    private int handlerId;

    private readonly IFallbackLink? fallback;
    // A Bluetooth link carries one conversation at a time.
    private readonly SemaphoreSlim fallbackGate = new(1);
    private volatile string? fallbackPeer;
    private readonly ConcurrentDictionary<string, DateTimeOffset> onFallback = new(), fallbackRetries = new();

    public PingEngine(EngineOptions options, ISecretStore? secrets = null, IFallbackLink? fallback = null)
    {
        this.fallback = fallback;
        this.options = options;
        this.secrets = secrets ?? new PlatformSecretStore(options.DataDirectory);
        store = new EncryptedStateStore(options.DataDirectory, this.secrets);
    }

    public bool SupportsAssistants => options.Assistants;
    public event Action? Changed;
    public event Action<ChatMessage>? MessageReceived;
    /// <summary>Raised with the full path when a received file reaches its final place, or an older one is moved there.</summary>
    public event Action<string>? FileSaved;
    internal event Action<Exception>? DiagnosticError;
    public string DeviceId => certificate is null ? "" : Identity.Fingerprint(certificate);
    public string Platform => OperatingSystem.IsAndroid() ? "Android" : OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
    public int Port => listener is null ? options.Port : ((IPEndPoint)listener.LocalEndpoint).Port;
    public string? NetworkError { get; private set; }
    public IReadOnlyCollection<NearbyDevice> Nearby => nearby.Values.Where(x => x.Seen > DateTimeOffset.UtcNow.AddSeconds(-20)).ToArray();
    public IReadOnlyDictionary<string, TransferProgress> Progress => progress;
    public bool IsOnline(string id) => online.TryGetValue(id, out var seen) && seen > DateTimeOffset.UtcNow.AddSeconds(ChecksRarely(id) ? -80 : -20);
    /// <summary>
    /// Set while nobody is looking at Ping on a phone. Every check-in wakes the phone for a full encrypted handshake, so both
    /// sides then check in about once a minute. Messages are still sent and received at once.
    /// </summary>
    public bool Resting { get => resting; set { if (resting == value) return; resting = value; if (!value) greetNow = true; } }
    private bool ChecksRarely(string id) => resting || restingPeers.ContainsKey(id);
    private void Note(string id, Packet packet) { if (packet.Resting) restingPeers[id] = 0; else restingPeers.TryRemove(id, out _); }
    /// <summary>Contact in either direction counts, so two devices do not both have to call.</summary>
    private bool IsDue(string id) => !ChecksRarely(id) || IsOnFallback(id) || !online.TryGetValue(id, out var seen) || seen < DateTimeOffset.UtcNow.AddSeconds(-50);
    internal int CheckIns;
    /// <summary>True while a device is reachable only over the fallback link.</summary>
    public bool IsOnFallback(string id) => onFallback.TryGetValue(id, out var seen) && seen > DateTimeOffset.UtcNow.AddSeconds(ChecksRarely(id) ? -80 : -25);
    public AppState Snapshot { get { lock (stateLock) return Clone(state); } }
    private static AppState Clone(AppState value) => JsonSerializer.Deserialize<AppState>(JsonSerializer.SerializeToUtf8Bytes(value, EncryptedStateStore.Json), EncryptedStateStore.Json)!;
    private Peer? FindPeer(string id) { lock (stateLock) return state.Peers.FirstOrDefault(x => x.Id == id) is { } p ? p with { } : null; }
    internal DeliveryState? StateOf(string id) { lock (stateLock) return state.Messages.FirstOrDefault(x => x.Id == id && x.Outgoing)?.State; }
    private void Notify() { Changed?.Invoke(); }

    public async Task StartAsync()
    {
        await initialization.WaitAsync();
        try
        {
            if (started) return;
            state = await store.LoadAsync();
            // Earlier versions saved into Ping's own folder, which other apps cannot see on Android. A folder the user chose is kept.
            if (string.IsNullOrEmpty(state.Settings.DownloadDirectory) || Path.GetFullPath(state.Settings.DownloadDirectory) == Path.GetFullPath(PrivateDownloads)) state.Settings.DownloadDirectory = options.DownloadDirectory ?? PrivateDownloads;
            Directory.CreateDirectory(PrivateDownloads);
            Directory.CreateDirectory(Path.Combine(options.DataDirectory, "Outbox"));
            certificate = await Identity.LoadAsync(secrets);
            foreach (var m in state.Messages.Where(m => m.Outgoing && m.State == DeliveryState.Sending)) m.State = DeliveryState.Pending;
            await store.SaveAsync(state);
            listener = new TcpListener(options.ListenAddress is null ? IPAddress.Any : IPAddress.Parse(options.ListenAddress), options.Port);
            listener.Start();
            RemoveUnusedCopies();
            started = true;
            acceptLoop = AcceptAsync(lifetime.Token);
            queueLoop = ProcessQueueAsync(lifetime.Token);
            movingDownloads = Task.Run(MoveOldDownloadsAsync);
            if (fallback is not null) _ = fallback.StartAsync(stream => Track(HandleClientAsync(stream, null, lifetime.Token)), lifetime.Token);
            if (options.Discovery) discoveryLoop = DiscoverAsync(lifetime.Token);
            if (options.Assistants) assistantLoop = new AssistantLink(this, options.DataDirectory, options.AppDirectory).ServeAsync(lifetime.Token);
            Notify();
        }
        finally { initialization.Release(); }
    }

    private async Task MutateAsync(Action<AppState> change)
    {
        await mutations.WaitAsync();
        try
        {
            AppState copy;
            lock (stateLock) copy = Clone(state);
            change(copy);
            await store.SaveAsync(copy);
            lock (stateLock) state = copy;
        }
        finally { mutations.Release(); }
        Notify();
    }

    public async Task UpdateSettingsAsync(PingSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.DeviceName) || settings.DeviceName.Length > 64) throw new ArgumentException("Use a device name between 1 and 64 characters.");
        var path = Path.GetFullPath(settings.DownloadDirectory);
        Directory.CreateDirectory(path);
        await MutateAsync(s => s.Settings = settings with { DeviceName = settings.DeviceName.Trim(), DownloadDirectory = path });
    }

    public string CreateInvitation(string? host = null)
    {
        if (!started) throw new InvalidOperationException("Ping has not started.");
        host ??= LocalAddresses().FirstOrDefault() ?? "127.0.0.1";
        if (host.Length > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new ArgumentException("Enter a valid local IP or hostname.");
        lock (invitationLock)
        {
            invitation = new PairingInvitation(1, host, Port, DeviceId, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Snapshot.Settings.DeviceName, DateTimeOffset.UtcNow.AddMinutes(5));
            return "ping://pair/" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(invitation, EncryptedStateStore.Json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    public static PairingInvitation ParseInvitation(string text)
    {
        const string prefix = "ping://pair/";
        if (!text.Trim().StartsWith(prefix, StringComparison.Ordinal) || text.Length > 4096) throw new ArgumentException("Paste a complete Ping pairing invitation.");
        var data = text.Trim()[prefix.Length..].Replace('-', '+').Replace('_', '/');
        data = data.PadRight((data.Length + 3) / 4 * 4, '=');
        PairingInvitation pair;
        try { pair = JsonSerializer.Deserialize<PairingInvitation>(Convert.FromBase64String(data), EncryptedStateStore.Json) ?? throw new FormatException(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw new ArgumentException("This pairing invitation is invalid."); }
        if (pair.Version != 1 || pair.Expires < DateTimeOffset.UtcNow || pair.Expires > DateTimeOffset.UtcNow.AddMinutes(6)) throw new ArgumentException("This invitation has expired or uses an unsupported version.");
        if (pair.Port is < 1 or > 65535 || pair.Fingerprint.Length != 64 || pair.Token.Length != 64 || Uri.CheckHostName(pair.Host) == UriHostNameType.Unknown) throw new ArgumentException("This invitation is invalid.");
        return pair;
    }

    public async Task PairAsync(string text, CancellationToken ct = default)
    {
        var pair = ParseInvitation(text);
        if (pair.Fingerprint == DeviceId) throw new InvalidOperationException("This invitation belongs to this device. Paste it on your other device.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var peer = new Peer { Id = pair.Fingerprint, Host = pair.Host, Port = pair.Port, Name = pair.Name };
        using var client = await ConnectAsync(peer, timeout.Token);
        await using var tls = await ClientTlsAsync(client.GetStream(), peer.Id, timeout.Token);
        await Wire.WriteAsync(tls, new Packet { Type = "Pair", Token = pair.Token, Name = Snapshot.Settings.DeviceName, Platform = Platform, Port = Port }, timeout.Token);
        var response = await Wire.ReadAsync(tls, timeout.Token);
        EnsureAck(response);
        peer.Name = response.Name ?? pair.Name; peer.Platform = response.Platform ?? "Device"; peer.LastSeen = DateTimeOffset.UtcNow;
        await MutateAsync(s => { s.Peers.RemoveAll(p => p.Id == peer.Id); s.Peers.Add(peer); });
        online[peer.Id] = DateTimeOffset.UtcNow;
        Notify();
    }

    public async Task RevokeAsync(string id)
    {
        foreach (var message in Snapshot.Messages.Where(m => m.PeerId == id)) if (sends.TryGetValue(message.Id, out var cancel)) cancel.Cancel();
        await MutateAsync(s => { s.Peers.RemoveAll(p => p.Id == id); foreach (var m in s.Messages.Where(m => m.PeerId == id && m.Outgoing && m.State is DeliveryState.Pending or DeliveryState.Sending or DeliveryState.Paused or DeliveryState.Failed)) m.State = DeliveryState.Cancelled; });
        online.TryRemove(id, out _); restingPeers.TryRemove(id, out _);
    }

    public Task RenamePeerAsync(string id, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 64) throw new ArgumentException("Use a device name between 1 and 64 characters.");
        return MutateAsync(s => s.Peers.Single(p => p.Id == id).Name = name);
    }

    /// <summary>Queues text and returns the new message IDs, one for each device.</summary>
    public async Task<IReadOnlyList<string>> SendTextAsync(IEnumerable<string> destinations, string text, MessageKind kind = MessageKind.Text, string? replyTo = null)
    {
        // Leading whitespace is meaningful in code, so only blank edges are removed there.
        text = kind == MessageKind.Code ? text.Trim('\r', '\n').TrimEnd() : text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (Encoding.UTF8.GetByteCount(text) > 256 * 1024) throw new ArgumentException("Keep a text message below 256 KiB. Share larger content as a file.");
        var ids = destinations.Distinct().ToArray();
        if (ids.Length == 0) throw new InvalidOperationException("Pair a device first.");
        var messages = ids.Select(id => new ChatMessage { PeerId = id, Text = text, Kind = kind, Outgoing = true, ReplyTo = replyTo }).ToArray();
        await MutateAsync(s =>
        {
            if (ids.Any(id => !s.Peers.Any(p => p.Id == id))) throw new InvalidOperationException("Device is no longer paired.");
            s.Messages.AddRange(messages);
        });
        return messages.Select(m => m.Id).ToArray();
    }

    /// <summary>Queues a file and returns the new message IDs, one for each device.</summary>
    public async Task<IReadOnlyList<string>> QueueFileAsync(IEnumerable<string> destinations, string name, Stream content, CancellationToken ct = default, bool startPaused = false)
    {
        ValidateFileName(name);
        var ids = destinations.Distinct().ToArray();
        if (ids.Length == 0 || ids.Any(id => FindPeer(id) is null)) throw new InvalidOperationException("Choose a paired device first.");
        var spool = Path.Combine(options.DataDirectory, "Outbox", Guid.NewGuid().ToString("N"));
        try
        {
            await using (var file = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true)) await content.CopyToAsync(file, ct);
            await using var input = File.OpenRead(spool);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
            var messages = ids.Select(id => new ChatMessage { PeerId = id, Outgoing = true, Kind = MessageKind.File, FileName = name, LocalPath = spool, Size = input.Length, Sha256 = hash, Text = name, State = startPaused ? DeliveryState.Paused : DeliveryState.Pending }).ToArray();
            await MutateAsync(s =>
            {
                if (ids.Any(id => !s.Peers.Any(p => p.Id == id))) throw new InvalidOperationException("Device is no longer paired.");
                s.Messages.AddRange(messages);
            });
            return messages.Select(m => m.Id).ToArray();
        }
        catch { File.Delete(spool); throw; }
    }

    public async Task SetTransferStateAsync(string id, DeliveryState status)
    {
        if (status is not (DeliveryState.Pending or DeliveryState.Paused or DeliveryState.Cancelled)) throw new ArgumentException("Invalid transfer state.");
        await MutateAsync(s =>
        {
            var m = s.Messages.Single(x => x.Id == id && x.Outgoing);
            if (m.State == DeliveryState.Delivered) return;
            m.State = status; m.Error = null;
        });
        if (status is DeliveryState.Paused or DeliveryState.Cancelled && sends.TryGetValue(id, out var cancel)) cancel.Cancel();
    }

    public Task PinAsync(string id) => MutateAsync(s => { var m = s.Messages.Single(x => x.Id == id); m.Pinned = !m.Pinned; });
    /// <summary>Clears unread markers for one device, or for every device when <paramref name="peerId"/> is null.</summary>
    public Task MarkReadAsync(string? peerId = null)
    {
        lock (stateLock) if (!state.Messages.Any(m => m.Unread && (peerId is null || m.PeerId == peerId))) return Task.CompletedTask;
        return MutateAsync(s => { foreach (var m in s.Messages.Where(m => m.Unread && (peerId is null || m.PeerId == peerId))) m.Unread = false; });
    }
    public Task DeleteMessageAsync(string id)
    {
        if (sends.TryGetValue(id, out var cancel)) cancel.Cancel();
        return RemoveMessagesAsync(m => m.Id == id);
    }
    public Task ClearHistoryAsync() => RemoveMessagesAsync(m => m.State is DeliveryState.Delivered or DeliveryState.Cancelled);

    private string PrivateDownloads => Path.Combine(options.DataDirectory, "Downloads");
    /// <summary>Brings files that earlier versions kept in Ping's own folder to the user's Downloads. Whatever cannot be moved stays and is tried again at the next start.</summary>
    private async Task MoveOldDownloadsAsync()
    {
        try
        {
            var folder = Snapshot.Settings.DownloadDirectory;
            if (Path.GetFullPath(folder) == Path.GetFullPath(PrivateDownloads)) return;
            foreach (var old in Directory.GetFiles(PrivateDownloads, "*", SearchOption.AllDirectories))
            {
                if (lifetime.IsCancellationRequested) return;
                if (old.EndsWith(".ping-part", StringComparison.Ordinal)) continue;
                bool Uses(ChatMessage m) => !m.Outgoing && m.LocalPath is not null && Path.GetFullPath(m.LocalPath) == Path.GetFullPath(old);
                // A file that has only just arrived is still being recorded.
                if (Snapshot.Messages.Any(m => Uses(m) && m.State != DeliveryState.Delivered)) continue;
                try
                {
                    Directory.CreateDirectory(folder);
                    var moved = DownloadFolder.Place(old, folder, DownloadFolder.OriginalName(old));
                    await MutateAsync(s => { foreach (var m in s.Messages.Where(Uses)) m.LocalPath = moved; });
                    FileSaved?.Invoke(moved);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) { DiagnosticError?.Invoke(ex); }
    }

    private string Outbox => Path.Combine(options.DataDirectory, "Outbox");
    private async Task RemoveMessagesAsync(Func<ChatMessage, bool> remove)
    {
        string?[] copies = [];
        await MutateAsync(s => { copies = s.Messages.Where(m => m.Outgoing && remove(m)).Select(m => m.LocalPath).Distinct().ToArray(); s.Messages.RemoveAll(m => remove(m)); });
        foreach (var path in copies) RemoveCopy(path);
    }
    /// <summary>
    /// Deletes Ping's own copy of a sent file once no message uses it. Until then the copy serves previews, Open, Forward and Send again,
    /// and a file sent to several devices shares one copy. Received files and the user's originals are never in the outbox.
    /// </summary>
    private void RemoveCopy(string? path)
    {
        if (path is null || !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "Outbox", StringComparison.Ordinal)) return;
        var copy = Path.Combine(Outbox, Path.GetFileName(path));
        lock (stateLock) if (state.Messages.Any(m => m.Outgoing && m.LocalPath is not null && Path.GetFileName(m.LocalPath) == Path.GetFileName(copy))) return;
        // A copy still open in a transfer is removed when that ends, or at the next start.
        try { File.Delete(copy); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Clears copies left by earlier versions, a crash, or a file that was open when its message was deleted.</summary>
    private void RemoveUnusedCopies()
    {
        try { foreach (var copy in Directory.GetFiles(Outbox)) RemoveCopy(copy); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener!.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException)
            {
                // A network change must not leave this device unreachable until Ping is restarted.
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (!await connections.WaitAsync(0, ct)) { client.Dispose(); continue; }
            _ = Track(HandleSocketAsync(client, ct));
        }
    }
    private async Task HandleSocketAsync(TcpClient client, CancellationToken ct)
    {
        try { using (client) await HandleClientAsync(client.GetStream(), client.Client.RemoteEndPoint as IPEndPoint, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or SocketException) { }
        finally { connections.Release(); }
    }
    private Task Track(Task task)
    {
        var id = Interlocked.Increment(ref handlerId);
        handlers[id] = task;
        _ = task.ContinueWith(_ => handlers.TryRemove(id, out var ignored), TaskScheduler.Default);
        return task;
    }

    /// <summary>Serves one incoming connection. <paramref name="from"/> is null when it arrived over the fallback link.</summary>
    private async Task HandleClientAsync(Stream client, IPEndPoint? from, CancellationToken ct)
    {
        await using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string? remoteId = null;
            await using var tls = new SslStream(client, false, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                remoteId = Identity.Fingerprint(cert);
                return true; // Authorization is enforced below before any content is accepted.
            });
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true, AllowTlsResume = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, timeout.Token);
                if (tls.RemoteCertificate is { } remoteCertificate) remoteId = Identity.Fingerprint(remoteCertificate);
                if (remoteId is null) return;
                var packet = await Wire.ReadAsync(tls, timeout.Token);
                if (packet.Type == "Pair")
                {
                    if (from is null) throw new AuthenticationException("Pairing needs a shared network.");
                    lock (invitationLock)
                    {
                        if (invitation is null || invitation.Expires < DateTimeOffset.UtcNow || packet.Token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(invitation.Token), Encoding.UTF8.GetBytes(packet.Token))) throw new AuthenticationException("Invitation is invalid or expired.");
                        if (packet.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(packet.Name) || packet.Name.Length > 64) throw new InvalidDataException("Invalid device details.");
                        invitation = null;
                    }
                    var peer = new Peer { Id = remoteId, Name = packet.Name!, Platform = (packet.Platform ?? "Device")[..Math.Min(packet.Platform?.Length ?? 6, 32)], Host = from.Address.ToString(), Port = packet.Port, LastSeen = DateTimeOffset.UtcNow };
                    await MutateAsync(s => { s.Peers.RemoveAll(p => p.Id == peer.Id); s.Peers.Add(peer); });
                    online[remoteId] = DateTimeOffset.UtcNow;
                    await Wire.WriteAsync(tls, new Packet { Type = "Ack", Name = Snapshot.Settings.DeviceName, Platform = Platform }, timeout.Token);
                    return;
                }
                if (FindPeer(remoteId) is null) throw new AuthenticationException("This device is not paired.");
                online[remoteId] = DateTimeOffset.UtcNow;
                if (from is null) onFallback[remoteId] = DateTimeOffset.UtcNow;
                switch (packet.Type)
                {
                    case "Hello":
                        Note(remoteId, packet);
                        // The caller proved who it is, so its address is a better hint than any broadcast. On a hotspot it may be the only one.
                        if (from is not null && packet.Port is > 0 and <= 65535) nearby[remoteId] = new NearbyDevice(remoteId, FindPeer(remoteId)?.Name ?? "", "", from.Address.ToString(), packet.Port, DateTimeOffset.UtcNow);
                        await LearnAsync(remoteId, packet.Bluetooth);
                        await Wire.WriteAsync(tls, new Packet { Type = "Ack", Name = Snapshot.Settings.DeviceName, Bluetooth = fallback?.Address, Resting = resting }, timeout.Token);
                        break;
                    case "Collect":
                        Note(remoteId, packet);
                        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                        while ((ClaimNext(remoteId, false, false, ct) ?? ClaimNext(remoteId, true, false, ct)) is { } next) if (!await SendQueuedAsync(next.Message, next.Cancel, tls)) return;
                        timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        await Wire.WriteAsync(tls, new Packet { Type = "Ack" }, timeout.Token);
                        break;
                    default: await ReceiveAsync(tls, packet, remoteId, timeout); break;
                }
                Notify();
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                // Never echo raw internal errors, file paths, tokens, or content to a peer.
                NetworkError = "Incoming connection: " + ex.GetType().Name + ". Check pairing, connectivity and device clocks.";
                DiagnosticError?.Invoke(ex);
            }
        }
    }

    private async Task ReceiveAsync(SslStream tls, Packet packet, string remoteId, CancellationTokenSource timeout)
    {
                switch (packet.Type)
                {
                    case "Text":
                        if (packet.Message is not { } m || m.Kind is not (MessageKind.Text or MessageKind.Code) || m.Text is null || Encoding.UTF8.GetByteCount(m.Text) > 262144) throw new InvalidDataException("Invalid message.");
                        ValidateMessageId(m.Id);
                        var received = new ChatMessage { Id = m.Id, PeerId = remoteId, Outgoing = false, Kind = m.Kind, Text = m.Text, Created = SentAt(packet), State = DeliveryState.Delivered, ReplyTo = m.ReplyTo, Unread = true };
                        var added = false;
                        await MutateAsync(s => { if (!s.Peers.Any(p => p.Id == remoteId)) throw new AuthenticationException(); var key = remoteId + ":" + received.Id; if (!s.ReceivedIds.Contains(key) && !s.Messages.Any(x => x.Id == received.Id && x.PeerId == remoteId)) {
                            // Text arrives in the order it was sent. Network delay must not make two quick messages swap places.
                            if (s.Messages.LastOrDefault(x => x.PeerId == remoteId && !x.Outgoing && x.Kind != MessageKind.File) is { } last && last.Created >= received.Created && last.Created - received.Created < TimeSpan.FromSeconds(2)) received.Created = last.Created.AddTicks(1);
                            s.Messages.Add(received); added = true;
                        } s.ReceivedIds.Add(key); });
                        await Wire.WriteAsync(tls, new Packet { Type = "Ack" }, timeout.Token);
                        if (added) MessageReceived?.Invoke(received);
                        break;
                    case "File":
                        await ReceiveFileAsync(tls, packet.Message ?? throw new InvalidDataException("Missing file details."), SentAt(packet), remoteId, timeout);
                        break;
                    default: throw new InvalidDataException("Unsupported operation.");
                }
    }

    /// <summary>
    /// When a message was sent, by this device's clock. The sender reports its own clock too, so only the age is used and a wrong clock
    /// does not matter. Older versions do not report it; their messages get the arrival time.
    /// </summary>
    internal static DateTimeOffset SentAt(Packet packet)
    {
        var now = DateTimeOffset.UtcNow;
        if (packet.Clock is not { } clock || packet.Message is not { } message) return now;
        var age = clock - message.Created;
        return age > TimeSpan.Zero && age < TimeSpan.FromDays(365) ? now - age : now;
    }

    /// <summary>Where a file is collected until it is complete: beside its final place, or in Ping's own folder if the chosen one cannot be written to.</summary>
    private string NewDownload(string id)
    {
        foreach (var folder in new[] { Snapshot.Settings.DownloadDirectory, PrivateDownloads })
        {
            var path = Path.Combine(folder, "Ping-" + id);
            try { Directory.CreateDirectory(folder); new FileStream(path + ".ping-part", FileMode.OpenOrCreate, FileAccess.Write).Dispose(); return path; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && folder != PrivateDownloads) { }
        }
        throw new IOException("There is no folder to save the file in.");
    }

    /// <summary>Left free on the device, which needs some room of its own to keep working.</summary>
    private const long SpareSpace = 16 * 1024 * 1024;
    internal Func<string, long?> FreeSpace = DownloadFolder.FreeSpace;

    private async Task ReceiveFileAsync(SslStream tls, ChatMessage offered, DateTimeOffset sentAt, string peerId, CancellationTokenSource timeout)
    {
        ValidateMessageId(offered.Id); ValidateFileName(offered.FileName ?? "");
        if (offered.Size < 0 || offered.Sha256?.Length != 64 || !offered.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid file metadata.");
        var receiveKey = peerId + offered.Id;
        if (!receiving.TryAdd(receiveKey, 0)) throw new IOException("Transfer already active.");
        try
        {
            var existing = Snapshot.Messages.FirstOrDefault(m => m.Id == offered.Id && m.PeerId == peerId && !m.Outgoing);
            if (existing is { State: DeliveryState.Delivered } || Snapshot.ReceivedIds.Contains(peerId + ":" + offered.Id))
            {
                await Wire.WriteAsync(tls, new Packet { Type = "Complete", Offset = offered.Size }, timeout.Token); return;
            }
            if (existing is not null && (existing.Size != offered.Size || existing.Sha256 != offered.Sha256 || existing.FileName != offered.FileName)) throw new InvalidDataException("Transfer metadata changed.");
            // With nothing collected yet, the folder is chosen again: the user may have picked one with more space.
            var filePath = existing?.LocalPath is { } begun && File.Exists(begun + ".ping-part") ? begun : NewDownload(offered.Id);
            var partial = filePath + ".ping-part";
            var message = existing ?? new ChatMessage { Id = offered.Id, PeerId = peerId, Kind = MessageKind.File, FileName = offered.FileName, LocalPath = filePath, Text = offered.FileName!, Size = offered.Size, Sha256 = offered.Sha256, Created = sentAt, State = DeliveryState.Sending, Unread = true };
            await MutateAsync(s => { if (!s.Peers.Any(p => p.Id == peerId)) throw new AuthenticationException(); if (existing is null) s.Messages.Add(message); else { var m = s.Messages.Single(m => m.Id == message.Id && m.PeerId == peerId && !m.Outgoing); m.State = DeliveryState.Sending; m.LocalPath = filePath; m.Error = null; } });
            var have = new FileInfo(partial).Length;
            var missing = offered.Size - (have > offered.Size ? 0 : have);
            if (missing > 0 && FreeSpace(Path.GetDirectoryName(filePath)!) is { } free && free < missing + SpareSpace)
            {
                if (have == 0) File.Delete(partial);
                await MutateAsync(s => { if (s.Messages.FirstOrDefault(m => m.Id == message.Id && m.PeerId == peerId && !m.Outgoing) is { } m) { m.State = DeliveryState.Paused; m.Error = "Not enough space on this device"; } });
                // Earlier versions do not know this answer. They keep the file and try again later.
                await Wire.WriteAsync(tls, new Packet { Type = "Full" }, timeout.Token);
                return;
            }
            long offset;
            await using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, true))
            {
                offset = file.Length;
                if (offset > offered.Size) { file.SetLength(0); offset = 0; }
                file.Position = offset;
                await Wire.WriteAsync(tls, new Packet { Type = "Ready", Offset = offset }, timeout.Token);
                var buffer = new byte[65536]; var watch = Stopwatch.StartNew(); var start = offset;
                while (offset < offered.Size)
                {
                    if (FindPeer(peerId) is null) throw new AuthenticationException("Device revoked.");
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    var read = await tls.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offered.Size - offset)), timeout.Token);
                    if (read == 0) throw new EndOfStreamException();
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token); offset += read;
                    Report(message.Id, offset, offered.Size, (offset - start) / Math.Max(.01, watch.Elapsed.TotalSeconds));
                }
                await file.FlushAsync(timeout.Token);
            }
            await using (var check = File.OpenRead(partial))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, timeout.Token));
                if (!string.Equals(hash, offered.Sha256, StringComparison.OrdinalIgnoreCase)) { check.Close(); File.Delete(partial); throw new InvalidDataException("File integrity verification failed."); }
            }
            if (FindPeer(peerId) is null) throw new AuthenticationException("Device revoked.");
            try { filePath = DownloadFolder.Place(partial, Snapshot.Settings.DownloadDirectory, offered.FileName!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { filePath = DownloadFolder.Place(partial, Path.GetDirectoryName(filePath)!, offered.FileName!); }
            await MutateAsync(s => { var m = s.Messages.Single(m => m.Id == message.Id && m.PeerId == peerId && !m.Outgoing); m.State = DeliveryState.Delivered; m.LocalPath = filePath; s.ReceivedIds.Add(peerId + ":" + message.Id); });
            await Wire.WriteAsync(tls, new Packet { Type = "Ack" }, timeout.Token);
            FileSaved?.Invoke(filePath);
            MessageReceived?.Invoke(message with { State = DeliveryState.Delivered, LocalPath = filePath });
        }
        finally
        {
            receiving.TryRemove(receiveKey, out _); progress.TryRemove(offered.Id, out _);
            await MutateAsync(s => { var m = s.Messages.FirstOrDefault(x => x.Id == offered.Id && x.PeerId == peerId && !x.Outgoing); if (m is { State: DeliveryState.Sending }) m.State = DeliveryState.Paused; });
        }
    }

    private readonly List<(AssistantAsk Ask, TaskCompletionSource<bool> Answer)> asks = [];
    internal TimeSpan AssistantWait = TimeSpan.FromSeconds(45);
    /// <summary>Raised when an assistant wants to send something. Only a window that can ask the user may listen: without one, nothing is sent.</summary>
    public event Action? AssistantAsked;
    public IReadOnlyList<AssistantAsk> AssistantAsks { get { lock (asks) return asks.Select(a => a.Ask).ToArray(); } }
    public void AnswerAssistant(string id, bool allow)
    {
        lock (asks) asks.FirstOrDefault(a => a.Ask.Id == id).Answer?.TrySetResult(allow);
    }
    /// <summary>Waits for the user's decision. Null means nobody answered in time.</summary>
    internal async Task<bool?> AskUserAsync(AssistantAsk ask, CancellationToken ct)
    {
        if (AssistantAsked is null) throw new InvalidOperationException("Ping has no window open to ask the user. Ask them to open Ping, then try again.");
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (asks)
        {
            if (asks.Count >= 10) throw new InvalidOperationException("Too many requests are already waiting for the user in Ping.");
            asks.Add((ask, answer));
        }
        try
        {
            AssistantAsked?.Invoke();
            Notify();
            return await answer.Task.WaitAsync(AssistantWait, ct);
        }
        catch (TimeoutException) { return null; }
        finally { lock (asks) asks.RemoveAll(a => a.Ask.Id == ask.Id); Notify(); }
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> retries = new();
    private readonly ConcurrentDictionary<(string Peer, bool Files), byte> lanes = new();
    private readonly object claimLock = new();
    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        var heartbeat = DateTimeOffset.MinValue;
        var greeting = Task.CompletedTask;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                (string Peer, bool Files)[] waiting;
                lock (stateLock) waiting = state.Messages.Where(m => m.Outgoing && m.State is DeliveryState.Pending or DeliveryState.Failed).Select(m => (m.PeerId, m.Kind == MessageKind.File)).Distinct().ToArray();
                // Every device has its own lanes, so one that does not answer never holds up another.
                foreach (var lane in waiting) if (CanSendTo(lane.Peer) && lanes.TryAdd(lane, 0)) _ = DrainAsync(lane, ct);
                if (greeting.IsCompleted && (greetNow || heartbeat < DateTimeOffset.UtcNow.AddSeconds(resting ? -30 : -8)))
                {
                    var everyone = greetNow;
                    greetNow = false;
                    heartbeat = DateTimeOffset.UtcNow;
                    // Runs beside the queue: a device that is gone takes seconds to give up on.
                    greeting = GreetAsync(everyone, ct);
                }
                await Task.Delay(resting ? 2000 : 500, ct);
            }
        }
        catch (OperationCanceledException) { }
        await greeting;
    }
    private async Task GreetAsync(bool everyone, CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(Snapshot.Peers.Where(p => everyone || IsDue(p.Id)).Select(p => RefreshPeerAsync(p, ct)));
            Notify();
        }
        catch (Exception ex) { DiagnosticError?.Invoke(ex); }
    }
    // A device on the fallback that this one cannot dial collects its messages on its next visit.
    private bool CanSendTo(string id) => FindPeer(id) is not null && (!IsOnFallback(id) || fallback?.CanDial == true);

    /// <summary>Sends what waits for one device, one item at a time. Files have their own lane, so text never waits for a large file.</summary>
    private async Task DrainAsync((string Peer, bool Files) lane, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && CanSendTo(lane.Peer) && ClaimNext(lane.Peer, lane.Files, true, ct) is { } next) await SendQueuedAsync(next.Message, next.Cancel);
        }
        catch (Exception ex) { DiagnosticError?.Invoke(ex); }
        finally { lanes.TryRemove(lane, out _); }
    }

    /// <summary>
    /// Reserves the next item for a device. Text keeps its order, so it waits behind an earlier text that is being sent or retried.
    /// A file that failed is passed over instead, because one bad file must not hold up the others.
    /// </summary>
    private (ChatMessage Message, CancellationTokenSource Cancel)? ClaimNext(string peerId, bool files, bool afterRetryDelay, CancellationToken ct)
    {
        lock (claimLock)
        {
            ChatMessage[] waiting;
            lock (stateLock) waiting = state.Messages.Where(m => m.Outgoing && m.PeerId == peerId && m.Kind == MessageKind.File == files && m.State is DeliveryState.Pending or DeliveryState.Sending or DeliveryState.Failed).ToArray();
            foreach (var message in waiting)
            {
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var busy = afterRetryDelay && message.State != DeliveryState.Sending && retries.TryGetValue(message.Id, out var next) && next > DateTimeOffset.UtcNow;
                if (!busy && sends.TryAdd(message.Id, cancel))
                {
                    // It may have been delivered, paused or deleted since the list was made.
                    lock (stateLock) if (state.Messages.FirstOrDefault(m => m.Id == message.Id && m.Outgoing) is { State: DeliveryState.Pending or DeliveryState.Failed } current) return (current with { }, cancel);
                    sends.TryRemove(message.Id, out _);
                }
                else busy = true;
                cancel.Dispose();
                if (busy && !files) return null;
            }
            return null;
        }
    }

    /// <summary>Sends one message on its own connection, or on <paramref name="open"/> when the other device came to collect.</summary>
    private async Task<bool> SendQueuedAsync(ChatMessage message, CancellationTokenSource cancel, SslStream? open = null)
    {
        try
        {
            await MutateAsync(s => { var m = s.Messages.FirstOrDefault(x => x.Id == message.Id); if (m is null || m.State is not (DeliveryState.Pending or DeliveryState.Failed)) throw new OperationCanceledException(); m.State = DeliveryState.Sending; m.Error = null; });
            var peer = FindPeer(message.PeerId) ?? throw new AuthenticationException("Device was removed.");
            cancel.CancelAfter(TimeSpan.FromSeconds(20));
            await using var own = open is null ? await OpenAsync(peer, cancel.Token) : null;
            var tls = open ?? own!;
            var wireMessage = message with { LocalPath = null, Error = null, PeerId = "", Pinned = false };
            await Wire.WriteAsync(tls, new Packet { Type = message.Kind == MessageKind.File ? "File" : "Text", Message = wireMessage, Clock = DateTimeOffset.UtcNow }, cancel.Token);
            var response = await Wire.ReadAsync(tls, cancel.Token);
            if (message.Kind == MessageKind.File && response.Type == "Full")
            {
                // Trying again by itself would only fail again, so it waits for the user to make room and resume.
                await MutateAsync(s => { if (s.Messages.FirstOrDefault(x => x.Id == message.Id && x.Outgoing) is { State: DeliveryState.Sending } m) { m.State = DeliveryState.Paused; m.Error = $"Not enough space on {peer.Name}"; } });
                online[peer.Id] = DateTimeOffset.UtcNow;
                return true;
            }
            if (message.Kind == MessageKind.File && response.Type != "Complete")
            {
                if (response.Type != "Ready" || response.Offset < 0 || response.Offset > message.Size) throw new InvalidDataException("Invalid resume offset.");
                await using var file = new FileStream(message.LocalPath!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                file.Position = response.Offset;
                var buffer = new byte[65536]; var sent = response.Offset; var start = sent; var watch = Stopwatch.StartNew();
                int read;
                while ((read = await file.ReadAsync(buffer, cancel.Token)) > 0)
                {
                    cancel.CancelAfter(TimeSpan.FromSeconds(60));
                    await tls.WriteAsync(buffer.AsMemory(0, read), cancel.Token); sent += read;
                    Report(message.Id, sent, message.Size, (sent - start) / Math.Max(.01, watch.Elapsed.TotalSeconds));
                }
                await tls.FlushAsync(cancel.Token);
                response = await Wire.ReadAsync(tls, cancel.Token);
            }
            if (response.Type != "Complete") EnsureAck(response);
            await MutateAsync(s => { var m = s.Messages.FirstOrDefault(x => x.Id == message.Id); if (m is not null && m.State == DeliveryState.Sending) { m.State = DeliveryState.Delivered; m.Error = null; } });
            online[peer.Id] = DateTimeOffset.UtcNow;
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or UnauthorizedAccessException)
        {
            DiagnosticError?.Invoke(ex);
            retries[message.Id] = DateTimeOffset.UtcNow.AddSeconds(5);
            await MutateAsync(s => { var m = s.Messages.FirstOrDefault(x => x.Id == message.Id); if (m is not null && m.State == DeliveryState.Sending) { m.State = DeliveryState.Pending; m.Error = "Waiting for device. Ping will retry automatically."; } });
            return false;
        }
        finally { sends.TryRemove(message.Id, out _); progress.TryRemove(message.Id, out _); cancel.Dispose(); if (message.Kind == MessageKind.File) RemoveCopy(message.LocalPath); Notify(); }
    }

    private async Task<bool> ProbeAsync(Peer peer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(3));
        Interlocked.Increment(ref CheckIns);
        try
        {
            using var client = await ConnectAsync(peer, timeout.Token);
            await using var tls = await ClientTlsAsync(client.GetStream(), peer.Id, timeout.Token);
            await Wire.WriteAsync(tls, new Packet { Type = "Hello", Port = Port, Bluetooth = fallback?.Address, Resting = resting }, timeout.Token);
            var answer = await Wire.ReadAsync(tls, timeout.Token);
            EnsureAck(answer);
            Note(peer.Id, answer);
            online[peer.Id] = DateTimeOffset.UtcNow;
            // Back on a shared network, which is always faster.
            if (onFallback.TryRemove(peer.Id, out _)) ClearRetries(peer.Id);
            await LearnAsync(peer.Id, answer.Bluetooth);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException) { return false; }
    }
    /// <summary>
    /// Checks the saved address first. If that fails and discovery has seen the same identity elsewhere, tries there.
    /// The hint is untrusted: the new address is saved only after the pinned certificate completes a TLS handshake.
    /// </summary>
    private async Task RefreshPeerAsync(Peer peer, CancellationToken ct)
    {
        if (await ProbeAsync(peer, ct)) return;
        if (!nearby.TryGetValue(peer.Id, out var hint) || (hint.Host == peer.Host && hint.Port == peer.Port) || !await ProbeAsync(peer with { Host = hint.Host, Port = hint.Port }, ct))
        {
            VisitOverFallback(peer, ct);
            return;
        }
        await MutateAsync(s => { if (s.Peers.FirstOrDefault(p => p.Id == peer.Id) is { } saved) { saved.Host = hint.Host; saved.Port = hint.Port; } });
        ClearRetries(peer.Id);
    }
    private void ClearRetries(string peerId) { foreach (var message in Snapshot.Messages.Where(m => m.PeerId == peerId)) retries.TryRemove(message.Id, out _); }

    private Task LearnAsync(string id, string? bluetooth)
    {
        if (bluetooth is null || bluetooth.Length != 12 || !bluetooth.All(Uri.IsHexDigit) || FindPeer(id) is not { } peer || peer.Bluetooth == bluetooth) return Task.CompletedTask;
        return MutateAsync(s => { if (s.Peers.FirstOrDefault(p => p.Id == id) is { } saved) saved.Bluetooth = bluetooth; });
    }

    /// <summary>Last resort: tells the device we are here and collects what it has for us. Runs beside the queue, since a file can take minutes.</summary>
    private void VisitOverFallback(Peer peer, CancellationToken ct)
    {
        if (fallback is not { CanDial: true } || peer.Bluetooth is null) return;
        // A transfer that is still running shows the device is there.
        if (fallbackPeer == peer.Id && IsOnFallback(peer.Id)) { online[peer.Id] = onFallback[peer.Id] = DateTimeOffset.UtcNow; return; }
        // Searching for a device that is out of range is slow and uses the battery.
        if (fallbackGate.CurrentCount == 0 || fallbackRetries.TryGetValue(peer.Id, out var next) && next > DateTimeOffset.UtcNow) return;
        _ = Track(Visit());
        async Task Visit()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await using var tls = await OpenFallbackAsync(peer, timeout.Token);
                await Wire.WriteAsync(tls, new Packet { Type = "Collect", Resting = resting }, timeout.Token);
                while (true)
                {
                    var packet = await Wire.ReadAsync(tls, timeout.Token);
                    if (FindPeer(peer.Id) is null) return;
                    online[peer.Id] = DateTimeOffset.UtcNow;
                    var first = !IsOnFallback(peer.Id);
                    onFallback[peer.Id] = DateTimeOffset.UtcNow;
                    if (first) { ClearRetries(peer.Id); Notify(); }
                    if (packet.Type == "Ack") return;
                    await ReceiveAsync(tls, packet, peer.Id, timeout);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or InvalidDataException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                fallbackRetries[peer.Id] = DateTimeOffset.UtcNow.AddSeconds(IsOnFallback(peer.Id) ? 5 : 30);
                DiagnosticError?.Invoke(ex);
            }
        }
    }
    /// <summary>Tries the fallback again now, for example after someone turned Bluetooth on.</summary>
    public void RetryFallback() => fallbackRetries.Clear();

    private async Task<SslStream> OpenAsync(Peer peer, CancellationToken ct)
    {
        if (IsOnFallback(peer.Id) && fallback is { CanDial: true } && peer.Bluetooth is not null) return await OpenFallbackAsync(peer, ct);
        var client = await ConnectAsync(peer, ct);
        // The stream owns the socket, so closing the encrypted stream closes both.
        return await ClientTlsAsync(client.GetStream(), peer.Id, ct);
    }
    private async Task<SslStream> OpenFallbackAsync(Peer peer, CancellationToken ct)
    {
        await fallbackGate.WaitAsync(ct);
        fallbackPeer = peer.Id;
        void Release() { fallbackPeer = null; fallbackGate.Release(); }
        Stream raw;
        try { raw = await fallback!.ConnectAsync(peer.Bluetooth!, ct); }
        catch { Release(); throw; }
        return await ClientTlsAsync(new DuplexStream(raw, raw, () => { try { raw.Dispose(); } finally { Release(); } }), peer.Id, ct);
    }
    internal void AddNearbyHint(NearbyDevice device) => nearby[device.Id] = device;
    public async Task<string> DiagnoseAsync()
    {
        var peers = Snapshot.Peers;
        await Task.WhenAll(peers.Select(p => RefreshPeerAsync(p, lifetime.Token)));
        return $"Listener: TCP {Port}\nLocal addresses: {string.Join(", ", LocalAddresses())}\nTrusted devices: {peers.Count}\nReachable now: {peers.Count(p => IsOnline(p.Id))}\nDiscovery: {(Snapshot.Settings.DiscoveryEnabled ? "enabled (UDP 47822)" : "disabled")}\nBluetooth: {(fallback is null ? "not supported here" : fallback.Address is not null || fallback.CanDial ? "ready" : "off or not allowed")}\n{NetworkError}\nGuest Wi-Fi, AP isolation, VPNs and firewalls can block LAN connections.";
    }
    private void Report(string id, long bytes, long total, double speed)
    {
        var notify = !progress.TryGetValue(id, out var old) || bytes == total || bytes - old.Bytes >= 512 * 1024;
        progress[id] = new TransferProgress(bytes, total, speed);
        if (notify) Notify();
    }
    private static void EnsureAck(Packet response) { if (response.Type != "Ack") throw new IOException("The other device did not acknowledge the operation."); }
    private async Task<TcpClient> ConnectAsync(Peer peer, CancellationToken ct)
    {
        var client = new TcpClient();
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { await client.ConnectAsync(peer.Host, peer.Port, connectTimeout.Token); client.NoDelay = true; return client; }
        catch { client.Dispose(); throw; }
    }
    private async Task<SslStream> ClientTlsAsync(Stream stream, string pinnedId, CancellationToken ct)
    {
        var tls = new SslStream(stream, false, (_, cert, _, _) => cert is not null && Identity.Fingerprint(cert) == pinnedId);
        try
        {
            // Android refuses to connect when this is not a valid host name. Trust comes from the pinned certificate, not from the name.
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "ping-device", ClientCertificates = new X509CertificateCollection { certificate! }, AllowTlsResume = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, ct);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    public static void ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name is "." or ".." || name.IndexOfAny(['/', '\\', ':', '\0', '<', '>', '|', '?', '*']) >= 0 || name.Any(char.IsControl) || name.EndsWith('.') || name.EndsWith(' ')) throw new InvalidDataException("This file name is not supported. Rename the file first.");
        var root = name.Split('.')[0].ToUpperInvariant();
        if (root is "CON" or "PRN" or "AUX" or "NUL" || (root.Length == 4 && (root.StartsWith("COM") || root.StartsWith("LPT")) && root[3] is >= '0' and <= '9')) throw new InvalidDataException("Reserved file name.");
    }
    private static void ValidateMessageId(string id) { if (string.IsNullOrEmpty(id) || id.Length != 32 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid message ID."); }
    public static IReadOnlyList<string> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).Distinct().ToArray();

    private const string DiscoveryDown = "Discovery unavailable. Use a pairing invitation with the device's local IP.";
    // Wi-Fi drops, and Android refuses local traffic until it is allowed, so discovery keeps trying.
    private async Task DiscoverAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await AnnounceAsync(ct); }
                catch (SocketException) { if (NetworkError != DiscoveryDown) { NetworkError = DiscoveryDown; Notify(); } }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        catch (OperationCanceledException) { }
    }
    private async Task AnnounceAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 47822));
        udp.EnableBroadcast = true;
        var receive = ReceiveBeaconsAsync(udp, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (receive.IsCompleted) await receive;
                if (Snapshot.Settings.DiscoveryEnabled)
                {
                    var beacon = new NearbyDevice(DeviceId, Snapshot.Settings.DeviceName, Platform, "", Port, DateTimeOffset.UtcNow);
                    var data = Encoding.UTF8.GetBytes("PING1 " + JsonSerializer.Serialize(beacon, EncryptedStateStore.Json));
                    foreach (var target in BeaconTargets())
                        try { await udp.SendAsync(data, new IPEndPoint(target, 47822), ct); }
                        catch (SocketException) when (!target.Equals(IPAddress.Broadcast)) { }
                }
                if (NetworkError == DiscoveryDown) { NetworkError = null; Notify(); }
                await Task.Delay(TimeSpan.FromSeconds(resting ? 15 : 5), ct);
            }
        }
        finally { udp.Close(); try { await receive; } catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { } }
    }
    // A general broadcast leaves through one network only. A phone sharing its connection is on two,
    // and its hotspot may drop broadcasts, so each network and its gateway (the phone itself) are told too.
    internal static IReadOnlyList<IPAddress> BeaconTargets()
    {
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        NetworkInterface[] networks;
        try { networks = NetworkInterface.GetAllNetworkInterfaces(); } catch (NetworkInformationException) { return [.. targets]; }
        foreach (var network in networks)
        {
            try
            {
                if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var properties = network.GetIPProperties();
                foreach (var local in properties.UnicastAddresses)
                    if (local.Address.AddressFamily == AddressFamily.InterNetwork && local.PrefixLength is >= 16 and <= 30 && IsPrivate(local.Address)) targets.Add(LastAddress(local.Address, local.PrefixLength));
                foreach (var gateway in properties.GatewayAddresses)
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(gateway.Address)) targets.Add(gateway.Address);
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException) { }
        }
        return [.. targets.Take(16)];
    }
    internal static IPAddress LastAddress(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes) | (uint.MaxValue >> prefix);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
    private static bool IsPrivate(IPAddress address) { var b = address.GetAddressBytes(); return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168; }
    private async Task ReceiveBeaconsAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var result = await udp.ReceiveAsync(ct);
            if (!Snapshot.Settings.DiscoveryEnabled || result.Buffer.Length > 2048) continue;
            var text = Encoding.UTF8.GetString(result.Buffer);
            if (!text.StartsWith("PING1 ")) continue;
            try
            {
                var beacon = JsonSerializer.Deserialize<NearbyDevice>(text[6..], EncryptedStateStore.Json);
                if (beacon is null || beacon.Id == DeviceId || beacon.Id.Length != 64 || beacon.Name.Length > 64 || beacon.Port is < 1 or > 65535) continue;
                if (nearby.Count > 128) foreach (var entry in nearby.Where(p => p.Value.Seen < DateTimeOffset.UtcNow.AddSeconds(-20))) nearby.TryRemove(entry.Key, out _);
                if (nearby.Count < 128) nearby[beacon.Id] = beacon with { Host = result.RemoteEndPoint.Address.ToString(), Seen = DateTimeOffset.UtcNow };
                // Discovery is an untrusted hint. RefreshPeerAsync proves the pinned identity before saving an address.
                Notify();
            }
            catch (JsonException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); listener?.Stop();
        foreach (var cancel in sends.Values) cancel.Cancel();
        foreach (var task in new[] { movingDownloads, acceptLoop, queueLoop, discoveryLoop, assistantLoop }.OfType<Task>())
            try { await task; } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        await Task.WhenAll(handlers.Values);
        var wait = Stopwatch.StartNew();
        while (!sends.IsEmpty && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        if (fallback is not null) await fallback.DisposeAsync();
        certificate?.Dispose(); lifetime.Dispose();
    }
}
