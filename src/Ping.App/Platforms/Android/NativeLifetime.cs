using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Ping.Core;
using AndroidApp = Android.App.Application;

namespace Ping.App;

/// <summary>Keeps Ping receiving after its window is closed, and shows a notification when something arrives.</summary>
public sealed class NativeLifetime
{
    public const int NotificationRequest = 2;
    private const string NotificationPermission = "android.permission.POST_NOTIFICATIONS", Messages = "messages", Running = "running";
    private const int MessageNotice = 2;
    private static Context Context => AndroidApp.Context;

    private readonly PingEngine engine;
    private readonly HashSet<string> notified = [];
    private readonly PowerManager.WakeLock? awake;
    private bool asked;
    private int serviceRequested;
    private string? serviceError;

    public NativeLifetime(PingEngine engine)
    {
        this.engine = engine;
        awake = (Context.GetSystemService(Context.PowerService) as PowerManager)?.NewWakeLock(WakeLockFlags.Partial, "Ping:transfer");
        awake?.SetReferenceCounted(false);
        engine.Resting = !MainActivity.IsVisible;
        // Also runs when Android restarts Ping without a window.
        engine.MessageReceived += OnMessage;
        engine.Changed += OnChanged;
        // Lets the gallery and other apps list the file at once.
        engine.FileSaved += path => Android.Media.MediaScannerConnection.ScanFile(Context, [path], null, null);
    }

    public event Action? QuickPingRequested { add { } remove { } }
    public bool Supported => true;
    public bool CanQuit => false;
    public (string Title, string Description)? AutoStart => ("Start with the phone", "Receive again after a restart, once you unlock the phone. Needs “Keep running when closed”");
    public string Description => "Keep receiving after you close Ping. Android shows a small notification while it’s on";
    public string? Status => serviceError ?? (NotificationManagerCompat.From(Context)?.AreNotificationsEnabled() == false ? "Android is blocking Ping’s notifications. Allow them in Android’s settings for Ping." : null);
    public void Attach(Window window) { }
    public void Seen(bool visible) { engine.Resting = !visible; if (visible) { if (!ListenService.IsRunning) Interlocked.Exchange(ref serviceRequested, 0); Update(); } }
    public bool TakePendingQuickPing() => false;
    public void Hide() { }
    public void Quit() { }

    private void OnMessage(ChatMessage message)
    {
        if (MainActivity.IsVisible || Alert.For(engine, message) is not { } alert) return;
        lock (notified) notified.Add(message.PeerId);
        var open = new Intent(Context, typeof(MainActivity)).PutExtra(MainActivity.ChatExtra, message.PeerId);
        var notice = Notice(Messages, open, message.PeerId.GetHashCode()).SetContentTitle(alert.Title)!.SetContentText(alert.Body)!
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(alert.Body))!.SetAutoCancel(true)!
            .SetCategory(NotificationCompat.CategoryMessage)!.SetPriority(NotificationCompat.PriorityHigh)!.Build()!;
        // Without permission Android drops this silently, and Settings says why.
        NotificationManagerCompat.From(Context)?.Notify(message.PeerId, MessageNotice, notice);
    }

    private void OnChanged()
    {
        // With the screen off the phone sleeps between packets, which would stall a long file.
        if (engine.Progress.Count > 0) awake?.Acquire(20_000);
        Update();
        string[] waiting;
        lock (notified) waiting = [.. notified];
        if (waiting.Length == 0) return;
        var messages = engine.Snapshot.Messages;
        foreach (var peer in waiting.Where(id => !messages.Any(m => m.PeerId == id && m.Unread)))
        {
            NotificationManagerCompat.From(Context)?.Cancel(peer, MessageNotice);
            lock (notified) notified.Remove(peer);
        }
    }

    /// <summary>Matches the background service to the settings. Android only lets it start while Ping is on screen.</summary>
    public void Update()
    {
        if (engine.DeviceId.Length == 0) return;
        var state = engine.Snapshot;
        var wanted = state.Settings.RunInBackground && state.Peers.Count > 0;
        StartReceiver.Enable(wanted && state.Settings.StartAutomatically);
        MainThread.BeginInvokeOnMainThread(() => (Platform.CurrentActivity as MainActivity)?.MatchTheme(state.Settings.Theme));
        if (!wanted) { Interlocked.Exchange(ref serviceRequested, 0); if (ListenService.IsRunning) Context.StopService(new Intent(Context, typeof(ListenService))); return; }
        if (!MainActivity.IsVisible) return;
        if (!ListenService.IsRunning) ShowRunning();
        if (asked || !OperatingSystem.IsAndroidVersionAtLeast(33) || Context.CheckSelfPermission(NotificationPermission) == Permission.Granted) return;
        asked = true;
        MainThread.BeginInvokeOnMainThread(() => Platform.CurrentActivity?.RequestPermissions([NotificationPermission], NotificationRequest));
    }

    /// <summary>Starts the service, or shows its notification again once notifications are allowed.</summary>
    public void ShowRunning()
    {
        // Several queue/discovery changes can arrive before Android calls OnStartCommand.
        // Reserve that first start, rather than issuing a new service request for every event.
        if (ListenService.IsRunning) { NotificationManagerCompat.From(Context)?.Notify(1, RunningNotice()); return; }
        if (Interlocked.Exchange(ref serviceRequested, 1) != 0) return;
        try { ContextCompat.StartForegroundService(Context, new Intent(Context, typeof(ListenService))); }
        catch (Java.Lang.RuntimeException)
        {
            Interlocked.Exchange(ref serviceRequested, 0);
            serviceError = "Android could not start background receiving. Open Ping again to retry; keep it visible if Android continues to restrict it.";
        }
    }

    internal void ServiceStarted() { serviceError = null; Interlocked.Exchange(ref serviceRequested, 0); }
    internal void ServiceStopped()
    {
        Interlocked.Exchange(ref serviceRequested, 0);
        if (awake?.IsHeld == true) awake.Release();
    }

    internal static Notification RunningNotice() =>
        Notice(Running, new Intent(Context, typeof(MainActivity)), 0).SetContentTitle("Ping is on")!.SetContentText("Ready to receive from your devices")!
            .SetOngoing(true)!.SetShowWhen(false)!.SetPriority(NotificationCompat.PriorityLow)!.Build()!;

    private static NotificationCompat.Builder Notice(string channel, Intent open, int request)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && Context.GetSystemService(Context.NotificationService) is NotificationManager manager)
        {
            manager.CreateNotificationChannel(new NotificationChannel(Messages, "Messages and files", NotificationImportance.High));
            var running = new NotificationChannel(Running, "Running in the background", NotificationImportance.Low);
            running.SetShowBadge(false);
            manager.CreateNotificationChannel(running);
        }
        open.AddFlags(ActivityFlags.NewTask);
        return new NotificationCompat.Builder(Context, channel).SetSmallIcon(Resource.Drawable.ic_notification)!.SetColor(0x1F9D74)!
            .SetContentIntent(PendingIntent.GetActivity(Context, request, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent))!;
    }
}

/// <summary>Starts receiving again after the phone restarts or Ping is updated. Off until there is something to receive from.</summary>
[BroadcastReceiver(Enabled = false, Exported = false)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class StartReceiver : BroadcastReceiver
{
    private static bool? current;

    /// <summary>Android remembers this, so a phone where it is off never starts Ping only to stop it again.</summary>
    public static void Enable(bool on)
    {
        if (current == on) return;
        current = on;
        var me = new ComponentName(AndroidApp.Context, Java.Lang.Class.FromType(typeof(StartReceiver)));
        AndroidApp.Context.PackageManager?.SetComponentEnabledSetting(me, on ? ComponentEnabledState.Enabled : ComponentEnabledState.Disabled, ComponentEnableOption.DontKillApp);
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced)) return;
        try { ContextCompat.StartForegroundService(context, new Intent(context, typeof(ListenService))); }
        catch (Java.Lang.RuntimeException) { } // Some phones forbid it. Opening Ping starts it as before.
    }
}

/// <summary>Tells Android that Ping is waiting for paired devices, so it does not stop Ping when the window closes.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class ListenService : Service
{
    public static bool IsRunning { get; private set; }
    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try { ServiceCompat.StartForeground(this, 1, NativeLifetime.RunningNotice(), OperatingSystem.IsAndroidVersionAtLeast(29) ? (int)ForegroundService.TypeConnectedDevice : 0); }
        catch (Java.Lang.RuntimeException) { StopSelf(); return StartCommandResult.NotSticky; }
        IsRunning = true;
        IPlatformApplication.Current?.Services.GetService<NativeLifetime>()?.ServiceStarted();
        _ = StartEngineAsync();
        // If Android needs the memory and stops Ping, it starts this again later.
        return StartCommandResult.Sticky;
    }

    private async Task StartEngineAsync()
    {
        // Does nothing when the window already started it.
        try
        {
            var services = IPlatformApplication.Current!.Services;
            // A sticky restart can happen without a MAUI window. Construct the notification/lifecycle
            // owner too, so background messages are announced in that process.
            _ = services.GetRequiredService<NativeLifetime>();
            var engine = services.GetRequiredService<PingEngine>();
            await engine.StartAsync();
            var state = engine.Snapshot;
            if (!state.Settings.RunInBackground || state.Peers.Count == 0) StopSelf();
        }
        catch (Exception) { StopSelf(); } // Opening Ping shows the reason.
    }

    public override void OnDestroy()
    {
        IsRunning = false;
        IPlatformApplication.Current?.Services.GetService<NativeLifetime>()?.ServiceStopped();
        base.OnDestroy();
    }
}
