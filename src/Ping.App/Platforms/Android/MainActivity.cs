using Android.App;
using Android.Content.PM;
using Android.OS;

namespace Ping.App;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private const string LocalNetwork = "android.permission.ACCESS_LOCAL_NETWORK";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Android 17 blocks every connection to nearby devices, in both directions, until this is allowed.
        if (OperatingSystem.IsAndroidVersionAtLeast(37) && CheckSelfPermission(LocalNetwork) != Permission.Granted) RequestPermissions([LocalNetwork], 1);
    }
}
