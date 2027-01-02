using Ping.Core;
#if WINDOWS
using Shiny.Maui.Controls.Desktop.QuickEntry;
using Shiny.Maui.Controls.Desktop.TrayIcon;
#endif
namespace Ping.App;

#if WINDOWS
/// <summary>
/// Owns Ping's life beyond its window: receiving after the window closes, and system notifications that
/// open the right chat. Windows adds a tray icon and the global Quick Ping shortcut. The Android and Mac
/// versions are in their Platforms folders.
/// </summary>
public sealed class NativeLifetime(PingEngine engine, IServiceProvider services)
{
    private const string Shortcut = "Ctrl+Shift+Space";
    public event Action? QuickPingRequested;
    public string? Status { get; private set; }

    private Microsoft.UI.Xaml.Window? native;
    private ITrayIcon? tray;
    private IDisposable? hotKey;
    private string? notifiedChat;
    private bool quitting, focused = true, toldAboutTray, quickPending;
    /// <summary>Windows started Ping at sign-in, so it goes straight to the tray.</summary>
    private bool startHidden = Platforms.Windows.Startup.InBackground;

    public bool Supported => true;
    public bool CanQuit => true;
    public (string Title, string Description)? AutoStart => Platforms.Windows.Startup.Available ? ("Start with Windows", "Ping waits in the system tray after you sign in") : null;
    public string Description => "Closing the window tucks Ping into the system tray";

    public void Attach(Window window)
    {
        window.Activated += (_, _) => focused = !startHidden;
        window.Deactivated += (_, _) => focused = false;
        window.HandlerChanged += async (_, _) =>
        {
            if (native is not null || window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window view) return;
            native = view;
            if (startHidden)
            {
                // MAUI always shows the first window. Cloaked, it can load without appearing on screen.
                focused = false;
                Platforms.Windows.Startup.Cloak(Handle, true);
            }
            native.AppWindow.Closing += (_, e) =>
            {
                // Without a tray icon there would be no way back, so closing must really close.
                if (quitting) { Release(); return; }
                e.Cancel = true;
                if (tray is not null && engine.Snapshot.Settings.RunInBackground) Hide();
                else Quit();
            };
            Platforms.Windows.SingleInstance.Listen(() => MainThread.BeginInvokeOnMainThread(Show));
            engine.MessageReceived += OnMessage;
            engine.Changed += OnChanged;
            await CreateTrayAsync();
            RegisterHotKey();
            if (startHidden) await HideAtStartAsync();
        };
    }

    private nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(native!);

    private async Task HideAtStartAsync()
    {
        try
        {
            // The page normally starts receiving. Hidden, it may not have loaded.
            await engine.StartAsync();
            if (!startHidden) return;
            if (tray is not null) { native!.AppWindow.Hide(); return; }
        }
        catch (Exception) { } // The window shows the reason.
        if (startHidden) Show();
    }

    private async Task CreateTrayAsync()
    {
        ITrayIcon? icon = null;
        try
        {
            using var source = await FileSystem.OpenAppPackageFileAsync("tray.png");
            using var copy = new MemoryStream();
            await source.CopyToAsync(copy);
            var image = copy.ToArray();
            icon = services.GetRequiredService<ITrayIconFactory>().Create();
            icon.SetIcon(() => new MemoryStream(image));
            icon.Tooltip = "Ping";
            icon.SetMenu(TrayMenu.Build(menu => menu
                .Item("Open Ping", Show)
                .Item("Quick Ping", RequestQuickPing)
                .Separator()
                .Item("Quit Ping", Quit)));
            icon.PrimaryClick += (_, _) => Show();
            icon.IsVisible = true;
            Platforms.Windows.NotificationClicks.Listen(() => MainThread.BeginInvokeOnMainThread(OpenNotified));
            tray = icon;
            OnChanged();
        }
        catch (Exception ex) { (icon as IDisposable)?.Dispose(); Status = "The tray icon is unavailable, so closing the window will quit Ping. " + ex.Message; }
    }

    private void RegisterHotKey()
    {
        try
        {
            var keys = services.GetRequiredService<IGlobalHotKeyService>();
            if (keys.IsSupported) hotKey = keys.Register(Shortcut, RequestQuickPing, "Quick Ping");
        }
        catch (Exception)
        {
            Status = $"Another app is using {Shortcut}. The shortcut still works while Ping is focused.";
        }
    }

    private void OnMessage(ChatMessage message)
    {
        if (focused || Alert.For(engine, message) is not { } alert) return;
        MainThread.BeginInvokeOnMainThread(() => { notifiedChat = message.PeerId; tray?.ShowNotification(alert.Title, alert.Body); });
    }

    private void OpenNotified()
    {
        Show();
        if (notifiedChat is { } chat) ChatInbox.Put(chat);
        notifiedChat = null;
    }

    private void OnChanged()
    {
        var state = engine.Snapshot;
        if (engine.DeviceId.Length > 0 && state.Settings.Onboarded) Platforms.Windows.Startup.Set(state.Settings.StartAutomatically);
        var unread = state.Messages.Count(m => m.Unread);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (tray is null) return;
            var badge = unread == 0 ? null : unread > 9 ? "9+" : unread.ToString();
            if (tray.Badge == badge) return;
            tray.Badge = badge;
            tray.Tooltip = unread == 0 ? "Ping" : $"Ping · {unread} unread";
        });
    }

    private void RequestQuickPing()
    {
        Show();
        if (QuickPingRequested is null) quickPending = true; else QuickPingRequested.Invoke();
    }
    public bool TakePendingQuickPing() { var pending = quickPending; quickPending = false; return pending; }

    public void Show()
    {
        if (native is null) return;
        if (startHidden) { startHidden = false; Platforms.Windows.Startup.Cloak(Handle, false); }
        native.AppWindow.Show();
        if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        native.Activate();
        Platforms.Windows.NotificationClicks.BringToFront(Handle);
        focused = true;
    }

    public void Hide()
    {
        if (native is null || tray is null) return;
        native.AppWindow.Hide();
        focused = false;
        if (toldAboutTray) return;
        toldAboutTray = true;
        notifiedChat = null;
        tray.ShowNotification("Ping is still listening", "Click here or the tray icon to open it. Right-click the icon to quit.");
    }

    public void Quit()
    {
        if (quitting) return;
        quitting = true;
        Release();
        _ = ShutDownAsync();
    }

    private async Task ShutDownAsync()
    {
        try { await engine.DisposeAsync(); }
        finally { MainThread.BeginInvokeOnMainThread(() => Application.Current?.Quit()); }
    }

    private void Release()
    {
        engine.MessageReceived -= OnMessage;
        engine.Changed -= OnChanged;
        hotKey?.Dispose(); hotKey = null;
        (tray as IDisposable)?.Dispose(); tray = null;
    }
}
#elif !ANDROID && !MACCATALYST
public sealed class NativeLifetime
{
    public event Action? QuickPingRequested { add { } remove { } }
    public string? Status => null;
    public bool Supported => false;
    public bool CanQuit => false;
    public (string Title, string Description)? AutoStart => null;
    public string Description => "";
    public void Attach(Window window) { }
    public bool TakePendingQuickPing() => false;
    public void Hide() { }
    public void Quit() => Application.Current?.Quit();
}
#endif

/// <summary>What a system notification says about a message.</summary>
internal static class Alert
{
    public static (string Title, string Body)? For(PingEngine engine, ChatMessage message)
    {
        var state = engine.Snapshot;
        if (!state.Settings.DesktopNotifications) return null;
        var name = state.Peers.FirstOrDefault(p => p.Id == message.PeerId)?.Name ?? "Ping";
        var body = !state.Settings.NotificationPreviews
            ? message.Kind == MessageKind.File ? "Sent you a file" : "Sent you a ping"
            : message.Text.Length > 120 ? message.Text[..120] + "…" : message.Text;
        return (name, body);
    }
}
