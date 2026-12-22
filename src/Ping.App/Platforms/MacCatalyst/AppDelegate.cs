using Foundation;
using UIKit;

namespace Ping.App;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

	// Ping has one window. macOS adds "New Window" to the menu because closing that window must not quit Ping.
	public override void BuildMenu(IUIMenuBuilder builder)
	{
		base.BuildMenu(builder);
		builder.RemoveMenu((OperatingSystem.IsMacCatalystVersionAtLeast(26) ? UIMenuIdentifier.NewItem : UIMenuIdentifier.NewScene).GetConstant()!);
	}
}
