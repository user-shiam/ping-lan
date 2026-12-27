namespace Ping.App;
public partial class App : Application
{
    private readonly NativeLifetime lifetime;
    public App(NativeLifetime lifetime) { InitializeComponent(); this.lifetime = lifetime; }
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var page = new MainPage();
        var window = new Window(page) { Title = "Ping", Width = 1180, Height = 820, MinimumWidth = 390, MinimumHeight = 550 };
        lifetime.Attach(window);
        // Android and Mac can close the window while Ping keeps receiving. The next window starts a new page, so the old one must stop listening.
        if (!OperatingSystem.IsWindows()) window.Destroying += (_, _) => page.Release();
        return window;
    }

    internal void RevealOrOpenWindow()
    {
        var existing = Windows.FirstOrDefault();
        if (existing is not null) ActivateWindow(existing);
        else OpenWindow(CreateWindow(null));
    }
}
