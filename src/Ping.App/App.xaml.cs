namespace Ping.App;
public partial class App : Application
{
    private readonly NativeLifetime lifetime;
    public App(NativeLifetime lifetime) { InitializeComponent(); this.lifetime = lifetime; }
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage()) { Title = "Ping", Width = 1180, Height = 820, MinimumWidth = 390, MinimumHeight = 550 };
        lifetime.Attach(window);
        return window;
    }
}
