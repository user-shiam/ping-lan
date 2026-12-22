using Foundation;
using Ping.Core;
using UserNotifications;

namespace Ping.App;

/// <summary>Keeps Ping receiving after its window is closed, and shows a notification when something arrives.</summary>
public sealed class NativeLifetime
{
    private readonly PingEngine engine;
    private readonly HashSet<string> notified = [];
    private readonly NotificationClicks clicks = new();
    private NSObject? activity;
    private volatile bool focused, blocked;
    private bool asked;

    public NativeLifetime(PingEngine engine)
    {
        this.engine = engine;
        UNUserNotificationCenter.Current.Delegate = clicks;
        engine.MessageReceived += OnMessage;
        engine.Changed += OnChanged;
    }

    public event Action? QuickPingRequested { add { } remove { } }
    public bool Supported => true;
    public bool CanQuit => true;
    public string Description => "Closing the window leaves Ping in the Dock, still receiving";
    public string? Status => blocked ? "macOS is blocking Ping’s notifications. Allow them in System Settings, under Notifications." : null;
    public bool TakePendingQuickPing() => false;
    public void Hide() { }
    public void Quit() => Application.Current?.Quit();

    public void Attach(Window window)
    {
        window.Activated += (_, _) => { focused = true; Update(); };
        window.Deactivated += (_, _) => focused = false;
        window.Destroying += (_, _) =>
        {
            focused = false;
            if (!engine.Snapshot.Settings.RunInBackground && Application.Current?.Windows.Any(w => w != window) != true) Quit();
        };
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
        if (engine.DeviceId.Length == 0) return;
        var state = engine.Snapshot;
        var paired = state.Peers.Count > 0;
        // macOS slows down apps without a visible window. This keeps Ping answering, but still lets the Mac sleep.
        if (paired && state.Settings.RunInBackground) activity ??= NSProcessInfo.ProcessInfo.BeginActivity(NSActivityOptions.InitiatedAllowingIdleSystemSleep, "Receiving from paired devices");
        else if (activity is not null) { NSProcessInfo.ProcessInfo.EndActivity(activity); activity = null; }
        if (!paired || asked || !focused) return;
        asked = true;
        UNUserNotificationCenter.Current.RequestAuthorization(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound, (allowed, _) => blocked = !allowed);
    }

    private sealed class NotificationClicks : UNUserNotificationCenterDelegate
    {
        public override void DidReceiveNotificationResponse(UNUserNotificationCenter center, UNNotificationResponse response, Action completionHandler)
        {
            // macOS brings Ping forward itself, opening its window again if it was closed.
            if (response.IsDefaultAction) ChatInbox.Put(response.Notification.Request.Identifier);
            completionHandler();
        }

        // Only sent while nobody is looking at Ping, so show it even if macOS still counts Ping as the active app.
        public override void WillPresentNotification(UNUserNotificationCenter center, UNNotification notification, Action<UNNotificationPresentationOptions> completionHandler) =>
            completionHandler(UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.List | UNNotificationPresentationOptions.Sound);
    }
}
