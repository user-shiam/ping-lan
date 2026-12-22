namespace Ping.App;

public partial class MainPage : ContentPage
{
	public MainPage()
	{
		InitializeComponent();
	}

	public void Release() => blazorWebView.Handler?.DisconnectHandler();
}
