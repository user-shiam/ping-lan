using Microsoft.UI.Xaml;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Ping.App.WinUI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : MauiWinUIApplication
{
	/// <summary>
	/// Initializes the singleton application object.  This is the first line of authored code
	/// executed, and as such is the logical equivalent of main() or WinMain().
	/// </summary>
	public App()
	{
		// An assistant started this copy as its helper. It has no window and ends when the assistant closes it.
		if (Environment.GetCommandLineArgs().Contains(Core.AssistantHelper.Argument))
		{
			Task.Run(() => Core.AssistantHelper.RunAsync(MauiProgram.DataDirectory, Console.OpenStandardInput(), Console.OpenStandardOutput())).GetAwaiter().GetResult();
			Environment.Exit(0);
		}
		if (!Platforms.Windows.SingleInstance.Claim(MauiProgram.DataDirectory, !Platforms.Windows.Startup.InBackground)) Environment.Exit(0);
		this.InitializeComponent();
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}

