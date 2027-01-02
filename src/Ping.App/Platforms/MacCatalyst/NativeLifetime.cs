using Foundation;
using Ping.Core;
using UserNotifications;
using Shiny.Maui.Controls.Desktop.TrayIcon;

namespace Ping.App;

/// <summary>Keeps Ping receiving after its window is closed, and shows a notification when something arrives.</summary>
public sealed class NativeLifetime
{
    private readonly PingEngine engine;
    private readonly IServiceProvider services;
    private readonly HashSet<string> notified = [];
    private readonly NotificationClicks clicks;
    private ITrayIcon? tray;
    private bool creatingTray, quitting, quickPending;
    private string? trayError;
    private NSObject? activity;
    private volatile bool focused, blocked;
    private bool asked;

    public NativeLifetime(PingEngine engine, IServiceProvider services)
    {
        this.engine = engine;
        this.services = services;
        clicks = new NotificationClicks(this);
        UNUserNotificationCenter.Current.Delegate = clicks;
        engine.MessageReceived += OnMessage;
        engine.Changed += OnChanged;
    }

    public event Action? QuickPingRequested;
    public bool Supported => true;
    public (string Title, string Description)? AutoStart => null;
    public bool CanQuit => true;
    public string Description => "Keep receiving with the window closed; reopen from the menu bar or Dock";
    public string? Status => trayError ?? (blocked ? "macOS is blocking Ping’s notifications. Allow them in System Settings, under Notifications." : null);
    public bool TakePendingQuickPing() { var pending = quickPending; quickPending = false; return pending; }
    public void Hide()
    {
        if (Application.Current is { } app && app.Windows.FirstOrDefault() is { } window) app.CloseWindow(window);
    }
    public void Show() { if (!quitting) MainThread.BeginInvokeOnMainThread(() => (Application.Current as App)?.RevealOrOpenWindow()); }
    private void RequestQuickPing()
    {
        quickPending = true;
        Show();
        if (QuickPingRequested is { } handler) { quickPending = false; MainThread.BeginInvokeOnMainThread(handler); }
    }
    public void Quit()
    {
        if (quitting) return;
        quitting = true;
        engine.MessageReceived -= OnMessage;
        engine.Changed -= OnChanged;
        (tray as IDisposable)?.Dispose(); tray = null;
        if (activity is not null) { NSProcessInfo.ProcessInfo.EndActivity(activity); activity.Dispose(); activity = null; }
        _ = ShutDownAsync();
    }

    private async Task ShutDownAsync()
    {
        try { await engine.DisposeAsync(); }
        finally { MainThread.BeginInvokeOnMainThread(() => Application.Current?.Quit()); }
    }

    public void Attach(Window window)
    {
        window.Created += async (_, _) => await CreateTrayAsync();
        window.Activated += async (_, _) => { focused = true; Update(); await CreateTrayAsync(); };
        window.Deactivated += (_, _) => focused = false;
        window.Destroying += (_, _) =>
        {
            focused = false;
            if (!quitting && !engine.Snapshot.Settings.RunInBackground && Application.Current?.Windows.Any(w => w != window) != true) Quit();
        };
    }

    private async Task CreateTrayAsync()
    {
        if (tray is not null || creatingTray || quitting) return;
        creatingTray = true;
        ITrayIcon? candidate = null;
        try
        {
            using var source = await FileSystem.OpenAppPackageFileAsync("tray.png");
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            if (quitting) return;
            var image = buffer.ToArray();
            candidate = services.GetRequiredService<ITrayIconFactory>().Create();
            candidate.SetIcon(() => new MemoryStream(image));
            candidate.Tooltip = "Ping";
            candidate.SetMenu(TrayMenu.Build(menu => menu
                .Item("Open Ping", Show)
                .Item("Quick Ping", RequestQuickPing)
                .Separator()
                .Item("Close window", Hide)
                .Item("Quit Ping", Quit)));
            candidate.PrimaryClick += (_, _) => Show();
            candidate.IsVisible = true;
            tray = candidate;
            trayError = null;
            Update();
        }
        catch (Exception)
        {
            (candidate as IDisposable)?.Dispose();
            trayError = "The menu-bar icon could not start. Reopen Ping from the Dock; background receiving is still controlled by this setting.";
        }
        finally { creatingTray = false; }
    }

    private void OnMessage(ChatMessage message)
    {
        if (focused || Alert.For(engine, message) is not { } alert) return;
        lock (notified) notified.Add(message.PeerId);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            // The device is the identifier, so a new message replaces the last one from the same device.
            var content = new UNMutableNotificationContent { Title = alert.Title, Body = alert.Body, Sound = UNNotificationSound.Default };
            UNUserNotificationCenter.Current.AddNotificationRequest(UNNotificationRequest.FromIdentifier(message.PeerId, content, null), _ => { });
        });
    }

    private void OnChanged()
    {
        MainThread.BeginInvokeOnMainThread(Update);
        string[] waiting;
        lock (notified) waiting = [.. notified];
        if (waiting.Length == 0) return;
        var messages = engine.Snapshot.Messages;
        var read = waiting.Where(id => !messages.Any(m => m.PeerId == id && m.Unread)).ToArray();
        if (read.Length == 0) return;
        lock (notified) notified.ExceptWith(read);
        MainThread.BeginInvokeOnMainThread(() => UNUserNotificationCenter.Current.RemoveDeliveredNotifications(read));
    }

    private void Update()
    {
        if (quitting) return;
        if (engine.DeviceId.Length == 0) return;
        var state = engine.Snapshot;
        if (tray is not null)
        {
            var unread = state.Messages.Count(m => m.Unread);
            var badge = unread == 0 ? null : unread > 9 ? "9+" : unread.ToString();
            if (tray.Badge != badge) tray.Badge = badge;
            tray.Tooltip = unread == 0 ? "Ping" : $"Ping · {unread} unread";
        }
        var paired = state.Peers.Count > 0;
        // macOS slows down apps without a visible window. This keeps Ping answering, but still lets the Mac sleep.
        if (paired && state.Settings.RunInBackground) activity ??= NSProcessInfo.ProcessInfo.BeginActivity(NSActivityOptions.InitiatedAllowingIdleSystemSleep, "Receiving from paired devices");
        else if (activity is not null) { NSProcessInfo.ProcessInfo.EndActivity(activity); activity.Dispose(); activity = null; }
        if (!paired || asked || !focused) return;
        asked = true;
        UNUserNotificationCenter.Current.RequestAuthorization(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound, (allowed, _) => blocked = !allowed);
    }

    private sealed class NotificationClicks(NativeLifetime owner) : UNUserNotificationCenterDelegate
    {
        public override void DidReceiveNotificationResponse(UNUserNotificationCenter center, UNNotificationResponse response, Action completionHandler)
        {
            // macOS brings Ping forward itself, opening its window again if it was closed.
            if (response.IsDefaultAction) { owner.Show(); ChatInbox.Put(response.Notification.Request.Identifier); }
            completionHandler();
        }

        // Only sent while nobody is looking at Ping, so show it even if macOS still counts Ping as the active app.
        public override void WillPresentNotification(UNUserNotificationCenter center, UNNotification notification, Action<UNNotificationPresentationOptions> completionHandler) =>
            completionHandler(UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.List | UNNotificationPresentationOptions.Sound);
    }
}
