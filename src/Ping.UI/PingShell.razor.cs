using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Ping.Core;
using QRCoder;

namespace Ping.UI;

public partial class PingShell
{
    private AppState state = new();
    private PingSettings settingsDraft = new();
    private string section = "home", search = "", pairTab = "invite", joinText = "", inviteHost = "", onboardName = "", quickText = "", fileTarget = "";
    private string? selected, replyTo, moreFor, dialog, error, fatal, toast, invitationText, qrData, diagnostics;
    private ChatMessage? forwarding;
    private List<string> quickTargets = [];
    // Files waiting for someone to choose a device. They stay readable until the next batch reaches the input.
    private IReadOnlyList<IBrowserFile> pendingFiles = [];
    private bool CanQuickSend => forwarding is { Kind: MessageKind.File } || pendingFiles.Count > 0 || !string.IsNullOrWhiteSpace(quickText);
    private string peerAlias = "";
    private readonly Dictionary<string, string> imageCache = [];
    private bool loaded, mobileChat, focusComposer, busy, uploading, quick, deviceInfo, confirmClear, confirmRevoke, disposed, shouldScroll, forceScroll, toastIsError;
    private int toastVersion;
    private NetworkMap.PulseEvent? pulse;
    private DateTimeOffset invitationExpires;
    private HashSet<string> peersBeforeInvitation = [];
    private Timer? invitationTimer;
    // Each chat keeps its own draft, so switching devices can never send text to the wrong one.
    private readonly Dictionary<string, string> drafts = [];
    private string draft { get => drafts.GetValueOrDefault(selected ?? "", ""); set => drafts[selected ?? ""] = value; }
    private bool ShowsChat => section == "chats" && selected is not null;
    private int OnlineCount => state.Peers.Count(p => Engine.IsOnline(p.Id));
    private int InvitationSeconds => (int)Math.Max(0, (invitationExpires - DateTimeOffset.UtcNow).TotalSeconds);
    private PairingInvitation? JoinPreview { get { try { return PingEngine.ParseInvitation(joinText); } catch (ArgumentException) { return null; } } }
    private IJSObjectReference? module;
    private DotNetObjectReference<PingShell>? reference;
    private Peer? ActivePeer => state.Peers.FirstOrDefault(p => p.Id == selected);
    private IEnumerable<Peer> FilteredPeers => state.Peers.Where(p => string.IsNullOrEmpty(search) || p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || state.Messages.Any(m => m.PeerId == p.Id && m.Text.Contains(search, StringComparison.OrdinalIgnoreCase)));
    // Searching for a device by name should still show its whole chat.
    private bool FiltersChat => search.Length > 0 && !(ActivePeer?.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
    private IEnumerable<ChatMessage> VisibleMessages => state.Messages.Where(m => (selected == "all" || m.PeerId == selected) && (!FiltersChat || m.Text.Contains(search, StringComparison.OrdinalIgnoreCase))).OrderBy(m => m.Created);
    private IEnumerable<ChatMessage> FileMessages => state.Messages.Where(m => m.Kind == MessageKind.File && m.State == DeliveryState.Delivered && (string.IsNullOrEmpty(search) || m.Text.Contains(search, StringComparison.OrdinalIgnoreCase))).OrderByDescending(m => m.Created);

    protected override async Task OnInitializedAsync()
    {
        Engine.Changed += OnEngineChanged;
        Engine.MessageReceived += OnMessageReceived;
        try
        {
            await Engine.StartAsync(); state = Engine.Snapshot; loaded = true;
            onboardName = DeviceActions.SuggestedName ?? state.Settings.DeviceName;
            DeviceActions.QuickPingRequested += OnQuickPingRequested;
            if (DeviceActions.TakePendingQuickPing()) OpenQuick();
            DeviceActions.ShareReceived += OnShareReceived;
            DeviceActions.ChatRequested += OnChatRequested;
            Engine.AssistantAsked += OnAssistantAsked;
            await ShowRequestedChat();
            await ShowShared();
        }
        catch (Exception ex) { fatal = ex.Message; }
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
        if (firstRender)
        {
            module = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/Ping.UI/ping.js");
            reference = DotNetObjectReference.Create(this);
            await module.InvokeVoidAsync("initialize", reference);
        }
        if (module is not null) { await module.InvokeVoidAsync("bindComposer"); if(shouldScroll) { var force = forceScroll; shouldScroll = forceScroll = false; await module.InvokeVoidAsync("scrollMessages", force); } if (focusComposer) { focusComposer = false; await module.InvokeVoidAsync("focusComposer"); } }
        }
        catch (JSDisconnectedException) { }
        catch (JSException ex) { ShowToast("Part of the window didn’t load: " + ex.Message, true); }
    }
    private void OnEngineChanged()
    {
        if (disposed) return;
        _ = InvokeAsync(() =>
        {
            state = Engine.Snapshot;
            if (selected is not null && selected != "all" && ActivePeer is null) selected = null;
            // The inviting side learns that pairing worked by seeing the new device arrive.
            if (dialog == "pair" && invitationText is not null && state.Peers.FirstOrDefault(p => !peersBeforeInvitation.Contains(p.Id)) is { } joined) Welcome(joined);
            StateHasChanged();
        });
    }
    private void OnMessageReceived(ChatMessage message)
    {
        if (disposed) return;
        _ = InvokeAsync(async () =>
        {
            state = Engine.Snapshot;
            pulse = new(Environment.TickCount64, message.PeerId, false);
            var open = (selected == message.PeerId || selected == "all") && await ChatOnScreen();
            // An open chat always follows along, but only counts as read while someone can see it.
            if (open) { shouldScroll = true; if (await PageVisible()) await Engine.MarkReadAsync(message.PeerId); }
            else ShowToast(state.Settings.NotificationPreviews ? $"{PeerName(message.PeerId)}: {message.Text[..Math.Min(message.Text.Length, 90)]}" : $"New ping from {PeerName(message.PeerId)}");
            await Chirp("receive");
            StateHasChanged();
        });
    }
    // An assistant may send only what someone approves here. The button stays off for a moment, so a click or key meant for
    // something else cannot land on it when the question appears.
    private string? approvable;
    private void OnAssistantAsked() { if (!disposed) _ = InvokeAsync(async () => { try { await DeviceActions.ShowWindowAsync(); } catch (Exception ex) { ShowToast("Ping couldn’t come to the front: " + ex.Message, true); } StateHasChanged(); }); }
    private bool Approvable(string id)
    {
        if (approvable == id) return true;
        if (approvalTimer != id) { approvalTimer = id; _ = ArmAsync(); }
        return false;
        async Task ArmAsync() { await Task.Delay(800); if (!disposed) await InvokeAsync(() => { if (approvalTimer == id) approvable = id; StateHasChanged(); }); }
    }
    private string? approvalTimer;
    private void AnswerAssistant(string id, bool allow) { if (!allow || approvable == id) Engine.AnswerAssistant(id, allow); }
    // Invisible characters can make a file name read as something it is not.
    private static string Plain(string value) => new(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray());
    private void OnQuickPingRequested() { if (!disposed) _ = InvokeAsync(() => { OpenQuick(); StateHasChanged(); }); }
    private void OnShareReceived() { if (!disposed) _ = InvokeAsync(async () => { await ShowShared(); StateHasChanged(); }); }
    private void OnChatRequested() { if (!disposed) _ = InvokeAsync(async () => { await ShowRequestedChat(); StateHasChanged(); }); }
    private async Task ShowRequestedChat()
    {
        if (DeviceActions.TakeRequestedChat() is not { } id) return;
        state = Engine.Snapshot;
        if (state.Peers.All(p => p.Id != id)) return;
        CloseDialog();
        await Select(id);
    }
    // Another app can open Ping with anything it likes, so a share always waits for someone to pick the device.
    private async Task ShowShared()
    {
        if (DeviceActions.TakeShared() is not { } shared) return;
        if (state.Peers.Count == 0) { ShowToast("Add a device first, then share again.", true); return; }
        if (forwarding is not null) { forwarding = null; quickText = ""; }
        await DropPending();
        pendingFiles = shared.Files;
        if (!string.IsNullOrWhiteSpace(shared.Text)) quickText = shared.Text;
        ShowQuick();
    }
    private async Task<bool> PageVisible() { try { return module is null || await module.InvokeAsync<bool>("isVisible"); } catch (Exception ex) when (ex is JSException or JSDisconnectedException) { return true; } }
    private async Task Chirp(string kind) { if (module is null || !state.Settings.Sounds) return; try { await module.InvokeVoidAsync("chirp", kind); } catch (Exception ex) when (ex is JSException or JSDisconnectedException) { } }
    private void ShowToast(string text, bool problem = false)
    {
        toast = text; toastIsError = problem;
        var version = ++toastVersion;
        _ = InvokeAsync(async () => { await Task.Delay(problem ? 9000 : 4500); if (!disposed && version == toastVersion) { toast = null; StateHasChanged(); } });
    }
    // On a phone the last chat stays selected behind the list, where nobody can read it.
    private async Task<bool> ChatOnScreen() => ShowsChat && (mobileChat || await IsWide());
    private void BackToList() { mobileChat = false; section = "chats"; deviceInfo = false; }
    [JSInvokable] public async Task Seen() { if (await ChatOnScreen()) await Engine.MarkReadAsync(selected == "all" ? null : selected); }
    private async Task Run(Func<Task> action, string? success = null)
    {
        try { error = null; await action(); state = Engine.Snapshot; if (success is not null) ShowToast(success); }
        catch (Exception ex) { error = Friendly(ex); if (dialog is null && !quick) ShowToast(error, true); }
    }
    private static string Friendly(Exception ex) => ex is OperationCanceledException ? "Connection timed out or was cancelled. Check both devices are on the same network." : ex is System.Net.Sockets.SocketException ? "Couldn’t reach that device. Check the IP, Wi-Fi and firewall, then try again." : ex is System.Security.Authentication.AuthenticationException ? "Device identity could not be verified. Create a fresh invitation on the other device." : ex.Message;
    private async Task Select(string id) { if (selected != id) { replyTo = null; moreFor = null; confirmRevoke = false; } selected = id; peerAlias = ActivePeer?.Name ?? ""; section = "chats"; mobileChat = true; shouldScroll = forceScroll = focusComposer = true; await Engine.MarkReadAsync(id == "all" ? null : id); }
    private void ChangeSection(string value) { section = value; mobileChat = true; }
    private async Task<bool> IsWide() { try { return module is null || await module.InvokeAsync<bool>("isWide"); } catch (Exception ex) when (ex is JSException or JSDisconnectedException) { return true; } }
    private void OpenPairing() { dialog = "pair"; error = null; if (InvitationSeconds == 0) invitationText = null; inviteHost = PingEngine.LocalAddresses().FirstOrDefault() ?? "127.0.0.1"; }
    private void OpenSettings() { settingsDraft = state.Settings with { }; dialog = "settings"; error = null; diagnostics = null; confirmClear = false; }
    private void ToggleDetails() { peerAlias = ActivePeer?.Name ?? ""; confirmRevoke = false; deviceInfo = !deviceInfo; }
    private async Task RenamePeer() => await Run(async () => { if(ActivePeer is { } peer) await Engine.RenamePeerAsync(peer.Id, peerAlias); }, "Name saved.");
    private void CloseDialog() { dialog = null; error = null; }
    private void SwitchPairTab(string tab) { pairTab = tab; error = null; }
    private void Welcome(Peer peer)
    {
        dialog = null; error = null; invitationText = null; joinText = "";
        invitationTimer?.Dispose(); invitationTimer = null;
        section = "home"; mobileChat = true;
        pulse = new(Environment.TickCount64, peer.Id, false);
        ShowToast($"{peer.Name} is now paired.");
        _ = Chirp("receive");
    }
    private async Task ScanInvitation()
    {
        string? scanned = null;
        await Run(async () => scanned = await DeviceActions.ScanQrAsync());
        if (scanned is not null) joinText = scanned;
    }
    private void GenerateInvitation()
    {
        try { peersBeforeInvitation = state.Peers.Select(p => p.Id).ToHashSet(); invitationText = Engine.CreateInvitation(inviteHost); invitationExpires = PingEngine.ParseInvitation(invitationText).Expires; using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(invitationText, QRCodeGenerator.ECCLevel.M); using var qr = new PngByteQRCode(data); qrData = "data:image/png;base64," + Convert.ToBase64String(qr.GetGraphic(5)); error = null; invitationTimer?.Dispose(); invitationTimer = new Timer(_ => { if (!disposed) _ = InvokeAsync(StateHasChanged); }, null, 1000, 1000); }
        catch(Exception ex) { error = Friendly(ex); }
    }
    private async Task Join()
    {
        busy = true;
        await Run(async () => { await Engine.PairAsync(joinText); state = Engine.Snapshot; Welcome(state.Peers.Last()); });
        busy = false;
    }
    private async Task CompleteOnboarding() => await Run(async () => { await Engine.UpdateSettingsAsync(state.Settings with { DeviceName = onboardName, Onboarded = true }); });
    private async Task OnboardKey(KeyboardEventArgs e) { if(e.Key == "Enter") await CompleteOnboarding(); }
    private async Task SaveSettings() => await Run(async () => { await Engine.UpdateSettingsAsync(settingsDraft); dialog = null; }, "Saved.");
    private async Task ToggleTheme() => await Run(() => Engine.UpdateSettingsAsync(state.Settings with { Theme = state.Settings.Theme == "light" ? "dark" : "light" }));
    private async Task Diagnose() => await Run(async () => diagnostics = await Engine.DiagnoseAsync());
    private async Task ClearHistory() => await Run(async () => { await Engine.ClearHistoryAsync(); confirmClear = false; dialog = null; }, "History cleared. Downloaded files are still on disk.");
    private async Task Revoke(string id) => await Run(async () => { await Engine.RevokeAsync(id); selected = null; section = "home"; deviceInfo = false; }, "Device unpaired.");
    private IEnumerable<string> Destinations(string? destination = null) => (destination ?? selected) == "all" ? state.Peers.Select(p => p.Id) : new[] { destination ?? selected ?? "" }.Where(s => s.Length > 0);
    private async Task Send()
    {
        // Cleared before sending, so pressing Enter twice cannot send the same message twice.
        var (chat, text, reply) = (selected, draft, replyTo);
        if (chat is null || string.IsNullOrWhiteSpace(text)) return;
        draft = ""; replyTo = null;
        var sent = false;
        await Run(async () => { await SendText(chat, text, reply); sent = true; await Sent(chat); });
        if (!sent && string.IsNullOrEmpty(drafts.GetValueOrDefault(chat))) { drafts[chat] = text; if (selected == chat) replyTo = reply; }
    }
    private Task SendText(string destination, string text, string? reply = null) { var (kind, body) = CodeText.Read(text); return Engine.SendTextAsync(Destinations(destination), body, kind, reply); }
    private async Task Sent(string? destination)
    {
        pulse = new(Environment.TickCount64, destination, true); shouldScroll = forceScroll = focusComposer = true;
        await Chirp("send");
    }
    private async Task ComposerKey(KeyboardEventArgs e) { if(e.Key == "Enter" && !e.ShiftKey && state.Settings.EnterToSend) await Send(); }
    [JSInvokable] public async Task QuickShortcut() { if (quick) await CloseQuick(); else OpenQuick(); await InvokeAsync(StateHasChanged); }
    [JSInvokable] public bool EnterSends() => state.Settings.EnterToSend;
    private void OpenQuick() { if (!state.Settings.Onboarded) return; forwarding = null; ShowQuick(); }
    private void ShowQuick()
    {
        dialog = null; error = null;
        // The order is fixed while the dialog is open, so a row never moves under the pointer.
        DateTimeOffset Recent(Peer p) => state.Messages.LastOrDefault(m => m.PeerId == p.Id)?.Created ?? DateTimeOffset.MinValue;
        quickTargets = [.. state.Peers.OrderByDescending(p => p.Id == selected).ThenByDescending(Recent).ThenByDescending(p => Engine.IsOnline(p.Id)).Select(p => p.Id)];
        if (quickTargets.Count > 1) quickTargets.Add("all");
        quick = true;
    }
    // Forgetting the forwarded message here stops a cancelled forward from being sent the next time this opens.
    private async Task CloseQuick() { quick = false; if (forwarding is not null) quickText = ""; forwarding = null; error = null; await DropPending(); }
    private async Task DropPending() { if (pendingFiles.Count == 0) return; pendingFiles = []; await FilesDone(); }
    private async Task FilesDone() { if (module is null) return; try { await module.InvokeVoidAsync("filesDone"); } catch (Exception ex) when (ex is JSException or JSDisconnectedException) { } }
    private async Task QuickKey(KeyboardEventArgs e) { if (e.Key == "Enter" && !e.ShiftKey && state.Settings.EnterToSend && quickTargets.Count > 0) await QuickSend(quickTargets[0]); }
    private async Task QuickSend(string destination)
    {
        if (!quick || !CanQuickSend) return;
        var (text, files, original) = (quickText, pendingFiles, forwarding);
        // The dialog closes at once; large files carry on being prepared behind it.
        quick = false; quickText = ""; pendingFiles = []; forwarding = null;
        var sent = false;
        await Run(async () =>
        {
            if (original is { Kind: MessageKind.File } file)
            {
                if (file.LocalPath is null || !File.Exists(file.LocalPath)) throw new FileNotFoundException("This file is no longer on this device.");
                await using var stream = File.OpenRead(file.LocalPath);
                await Engine.QueueFileAsync(Destinations(destination), file.FileName!, stream);
            }
            else if (original is not null && text == original.Text) await Engine.SendTextAsync(Destinations(destination), text, original.Kind);
            else if (!string.IsNullOrWhiteSpace(text)) await SendText(destination, text);
            sent = true;
            if (files.Count == 0) { await Sent(destination); ConfirmSent(destination); }
        });
        if (files.Count > 0) await SendFiles(destination, files);
        if (!sent && original is null && quickText.Length == 0) quickText = text;
    }
    private void ConfirmSent(string destination) { if (!(ShowsChat && selected == destination)) ShowToast(destination == "all" || Engine.IsOnline(destination) ? $"Sent to {PeerLabel(destination)}." : $"{PeerLabel(destination)} is offline. It will arrive when it reconnects."); }

    // ping.js names the destination first, then hands over one batch at a time and waits for filesDone.
    [JSInvokable] public void SetFileTarget(string target) => fileTarget = target;
    private async Task Attach(InputFileChangeEventArgs e)
    {
        var target = fileTarget; fileTarget = "";
        IReadOnlyList<IBrowserFile> files;
        try { files = e.GetMultipleFiles(100); }
        catch (InvalidOperationException) { ShowToast("Send up to 100 files at a time.", true); await FilesDone(); return; }
        if (target != "all" && !state.Peers.Any(p => p.Id == target)) target = "";
        if (target.Length == 0 && !quick && state.Peers.Count == 1) target = state.Peers[0].Id;
        if (target.Length > 0) await SendFiles(target, files);
        else if (state.Peers.Count == 0) { ShowToast("Add a device before sending files.", true); await FilesDone(); }
        else { if (forwarding is not null) { forwarding = null; quickText = ""; } pendingFiles = files; if (!quick) ShowQuick(); }
    }
    private async Task SendFiles(string destination, IReadOnlyList<IBrowserFile> files)
    {
        uploading = true; StateHasChanged();
        try { await Run(async () => { foreach (var file in files) { await using var stream = file is SharedFile shared ? await Task.Run(() => shared.OpenReadStream()) : file.OpenReadStream(long.MaxValue); await Engine.QueueFileAsync(Destinations(destination), file.Name, stream); } await Sent(destination); ConfirmSent(destination); }); }
        finally { uploading = false; await FilesDone(); }
    }
    private async Task Copy(string text) => await Run(async () => { if(DeviceActions.IsNative) await DeviceActions.CopyAsync(text); else if(module is not null) { try { await module.InvokeVoidAsync("copy", text); } catch(JSException) { throw new InvalidOperationException("The browser blocked copying. Select the text and copy it yourself."); } } }, "Copied.");
    private async Task OpenFile(ChatMessage message) => await Run(async () => { if(message.LocalPath is null || !File.Exists(message.LocalPath)) throw new FileNotFoundException("This file is no longer available on this device."); if(DeviceActions.IsNative) await DeviceActions.OpenFileAsync(message.LocalPath, message.FileName ?? "File"); else if(module is not null) { try { await module.InvokeVoidAsync("download", message.Id); } catch(JSException) { throw new InvalidOperationException("Couldn’t start the download. Please try again."); } } });
    private async Task OpenFolder(ChatMessage message) => await Run(async () => { if(message.LocalPath is null) return; if(DeviceActions.IsNative) await DeviceActions.OpenFolderAsync(Path.GetDirectoryName(message.LocalPath)!); else toast = "This file is in your browser’s downloads after downloading."; });
    /// <summary>Says where a received file is, by the name it has there, because a second file with the same name gets a number.</summary>
    private string SavedIn(ChatMessage message)
    {
        if (!DeviceActions.IsNative || message.Outgoing || message.State != DeliveryState.Delivered || message.LocalPath is null || Path.GetDirectoryName(message.LocalPath) != Path.TrimEndingDirectorySeparator(state.Settings.DownloadDirectory)) return "";
        var name = Path.GetFileName(message.LocalPath);
        return $" · Saved in {Path.GetFileName(Path.GetDirectoryName(message.LocalPath))}{(name == message.FileName ? "" : " as " + name)}";
    }
    private void Forward(ChatMessage message) { forwarding = message; quickText = message.Text; ShowQuick(); }
    private string? PreviewSource(ChatMessage message)
    {
        if(message.Kind != MessageKind.File || message.State != DeliveryState.Delivered || message.Size > 8 * 1024 * 1024 || message.LocalPath is null) return null;
        var type = Path.GetExtension(message.FileName)?.ToLowerInvariant() switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => null };
        if(type is null) return null;
        if(!DeviceActions.IsNative) return "/previews/" + message.Id;
        if(imageCache.TryGetValue(message.Id, out var cached)) return cached;
        try { var result = "data:" + type + ";base64," + Convert.ToBase64String(File.ReadAllBytes(message.LocalPath)); imageCache[message.Id] = result; return result; }
        catch(IOException) { return null; }
    }
    private async Task TransferAction(ChatMessage message, DeliveryState value) => await Run(() => Engine.SetTransferStateAsync(message.Id, value));
    private void Reply(ChatMessage message) { replyTo = message.Id; focusComposer = true; }
    private string ReplyPreview(string id) { var m = state.Messages.FirstOrDefault(m => m.Id == id); return m is null ? "Earlier message" : m.Text[..Math.Min(80, m.Text.Length)]; }
    private string PeerName(string id) => state.Peers.FirstOrDefault(p => p.Id == id)?.Name ?? "Removed device";
    private string PeerLabel(string id) => id == "all" ? "all devices" : PeerName(id);
    private string StatusText(string id) => !Engine.IsOnline(id) ? "Offline" : Engine.IsOnFallback(id) ? "Bluetooth" : "Online";
    private bool OffersBluetooth => ActivePeer is { Bluetooth: not null } peer && !Engine.IsOnline(peer.Id) && DeviceActions.NeedsBluetooth;
    private async Task UseBluetooth() => await Run(async () => { await DeviceActions.TurnOnBluetoothAsync(); Engine.RetryFallback(); });
    private string RowSummary(Peer peer, ChatMessage? last) => last is null ? (Engine.IsOnline(peer.Id) ? "No messages yet" : "Offline") : (last.Outgoing ? "You: " : "") + last.Text;
    private string StateLabel(ChatMessage message) => message.State switch { DeliveryState.Pending => Engine.IsOnline(message.PeerId) ? "Queued" : "Queued until online", DeliveryState.Sending => message.Outgoing ? "Sending" : "Receiving", DeliveryState.Paused when message.Error is { } problem => problem, DeliveryState.Paused => message.Outgoing ? "Paused" : "Interrupted, will resume", DeliveryState.Cancelled => "Cancelled", DeliveryState.Failed => "Didn’t send", _ => "Delivered" };
    private int Queued(string id) => state.Messages.Count(m => m.PeerId == id && m.Outgoing && m.State is (DeliveryState.Pending or DeliveryState.Sending));
    private static string Grouped(string fingerprint) => string.Join(' ', fingerprint.Chunk(4).Select(c => new string(c)));
    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');
    // Messages sent close together by the same side read as one block.
    private static bool Continues(ChatMessage? previous, ChatMessage current) => previous is not null && previous.Outgoing == current.Outgoing && previous.PeerId == current.PeerId && current.Created - previous.Created < TimeSpan.FromMinutes(5);
    private static string ShortTime(DateTimeOffset time) { var local = time.ToLocalTime(); return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("d MMM"); }
    private static string DateLabel(DateOnly date) { var days = DateOnly.FromDateTime(DateTime.Today).DayNumber - date.DayNumber; return days == 0 ? "Today" : days == 1 ? "Yesterday" : date.ToString("d MMMM yyyy"); }
    private static string FileExtension(string? file) => (Path.GetExtension(file ?? "").TrimStart('.') is { Length: > 0 } ext ? ext : "file").ToUpperInvariant();
    private static int Percent(TransferProgress p) => p.Total == 0 ? 100 : (int)Math.Clamp(100d * p.Bytes / p.Total, 0, 100);
    private static string Remaining(TransferProgress p) => p.BytesPerSecond <= 0 ? "Working out the time…" : TimeSpan.FromSeconds(Math.Max(0, p.Total - p.Bytes) / p.BytesPerSecond).TotalSeconds is var s && s < 60 ? $"{(int)s}s left" : $"{(int)(s / 60)}m left";
    public static string FormatBytes(long bytes) { string[] units = ["B", "KB", "MB", "GB", "TB"]; double value = bytes; var i = 0; while(value >= 1024 && i < units.Length - 1) { value /= 1024; i++; } return $"{value:0.#} {units[i]}"; }
    public ValueTask DisposeAsync()
    {
        disposed = true; invitationTimer?.Dispose(); DeviceActions.QuickPingRequested -= OnQuickPingRequested; DeviceActions.ShareReceived -= OnShareReceived; DeviceActions.ChatRequested -= OnChatRequested; Engine.AssistantAsked -= OnAssistantAsked; Engine.Changed -= OnEngineChanged; Engine.MessageReceived -= OnMessageReceived;
        // Android and Mac wait for this on the thread the page needs to answer, so waiting for the page here would freeze Ping.
        _ = LeavePage();
        return ValueTask.CompletedTask;
    }
    private async Task LeavePage()
    {
        try { if (module is not null) { await module.InvokeVoidAsync("dispose"); await module.DisposeAsync(); } }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally { reference?.Dispose(); }
    }
}
