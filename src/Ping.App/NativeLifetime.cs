using Ping.Core;
#if WINDOWS
using Shiny.Maui.Controls.Desktop.QuickEntry;
using Shiny.Maui.Controls.Desktop.TrayIcon;
#endif
namespace Ping.App;

/// <summary>
/// Owns the window's life beyond the web view: tray icon, close-to-tray, the global Quick Ping
/// shortcut and system notifications. Only Windows is implemented; elsewhere the window behaves normally.
/// </summary>
#if WINDOWS
public sealed class NativeLifetime(PingEngine engine, IServiceProvider services)
{
    private const string Shortcut = "Ctrl+Shift+Space";
    public event Action? QuickPingRequested;
    public string? Status { get; private set; }

    private Microsoft.UI.Xaml.Window? native;
    private ITrayIcon? tray;
    private IDisposable? hotKey;
    private bool quitting, focused = true, toldAboutTray, quickPending;

    public bool Supported => true;

    public void Attach(Window window)
    {
        window.Activated += (_, _) => focused = true;
        window.Deactivated += (_, _) => focused = false;
        window.HandlerChanged += async (_, _) =>
        {
            if (native is not null || window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window view) return;
            native = view;
            native.AppWindow.Closing += (_, e) =>
            {
                // Without a tray icon there would be no way back, so closing must really close.
                if (quitting || tray is null || !engine.Snapshot.Settings.RunInBackground) { Release(); return; }
                e.Cancel = true;
                Hide();
            };
            Platforms.Windows.SingleInstance.Listen(() => MainThread.BeginInvokeOnMainThread(Show));
            engine.MessageReceived += OnMessage;
            engine.Changed += OnChanged;
            await CreateTrayAsync();
            RegisterHotKey();
        };
    }

    private async Task CreateTrayAsync()
    {
        try
        {
            using var source = await FileSystem.OpenAppPackageFileAsync("tray.png");
            using var copy = new MemoryStream();
            await source.CopyToAsync(copy);
            var image = copy.ToArray();
            var icon = services.GetRequiredService<ITrayIconFactory>().Create();
            icon.SetIcon(() => new MemoryStream(image));
            icon.Tooltip = "Ping";
            icon.SetMenu(TrayMenu.Build(menu => menu
                .Item("Open Ping", Show)
                .Item("Quick Ping", RequestQuickPing)
                .Separator()
                .Item("Quit Ping", Quit)));
            icon.PrimaryClick += (_, _) => Show();
            icon.IsVisible = true;
            tray = icon;
            OnChanged();
        }
        catch (Exception ex) { Status = "The tray icon is unavailable, so closing the window will quit Ping. " + ex.Message; }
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
        var state = engine.Snapshot;
        if (focused || !state.Settings.DesktopNotifications) return;
        var name = state.Peers.FirstOrDefault(p => p.Id == message.PeerId)?.Name ?? "Ping";
        var body = !state.Settings.NotificationPreviews
            ? message.Kind == MessageKind.File ? "Sent you a file" : "Sent you a ping"
            : message.Text.Length > 120 ? message.Text[..120] + "…" : message.Text;
        MainThread.BeginInvokeOnMainThread(() => tray?.ShowNotification(name, body));
    }

    private void OnChanged()
    {
        var unread = engine.Snapshot.Messages.Count(m => m.Unread);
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
        native.AppWindow.Show();
        if (native.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        native.Activate();
        focused = true;
    }

    public void Hide()
    {
        if (native is null || tray is null) return;
        native.AppWindow.Hide();
        focused = false;
        if (toldAboutTray) return;
        toldAboutTray = true;
        tray.ShowNotification("Ping is still listening", "Find it in the system tray. Right-click the icon to quit.");
    }

    public void Quit()
    {
        quitting = true;
        Release();
        Application.Current?.Quit();
    }

    private void Release()
    {
        engine.MessageReceived -= OnMessage;
        engine.Changed -= OnChanged;
        hotKey?.Dispose(); hotKey = null;
        (tray as IDisposable)?.Dispose(); tray = null;
    }
}
#else
public sealed class NativeLifetime
{
    public event Action? QuickPingRequested { add { } remove { } }
    public string? Status => null;
    public bool Supported => false;
    public void Attach(Window window) { }
    public bool TakePendingQuickPing() => false;
    public void Hide() { }
    public void Quit() => Application.Current?.Quit();
}
#endif
