using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using AndroidX.Core.Content;
using Ping.UI;

namespace Ping.App;

// SingleTask: sharing from another app must reach the Ping that is already open, not start a second one inside that app.
[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTask, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], DataMimeType = "*/*")]
public class MainActivity : MauiAppCompatActivity
{
    public const string ChatExtra = "chat";
    /// <summary>False once nobody can see Ping, even though it may still be receiving.</summary>
    public static bool IsVisible { get; private set; }
    private static NativeLifetime? Lifetime => IPlatformApplication.Current?.Services.GetService<NativeLifetime>();
    private const string LocalNetwork = "android.permission.ACCESS_LOCAL_NETWORK", Storage = "android.permission.WRITE_EXTERNAL_STORAGE";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Android 17 blocks every connection to nearby devices, in both directions, until this is allowed.
        if (OperatingSystem.IsAndroidVersionAtLeast(37) && CheckSelfPermission(LocalNetwork) != Permission.Granted) RequestPermissions([LocalNetwork], 1);
        // Until Android 10, saving into Downloads needs the user's permission. Without it files stay inside Ping.
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) && CheckSelfPermission(Storage) != Permission.Granted) RequestPermissions([Storage], 3);
        // Reopening Ping from the recent apps list delivers the old share again.
        if (savedInstanceState is null && (Intent?.Flags & ActivityFlags.LaunchedFromHistory) == 0) Receive(Intent);
    }

    protected override void OnStart() { base.OnStart(); IsVisible = true; Lifetime?.Seen(true); }
    protected override void OnStop() { IsVisible = false; Lifetime?.Seen(false); base.OnStop(); }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == NativeLifetime.NotificationRequest) Lifetime?.ShowRunning();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Receive(intent);
    }

    private void Receive(Intent? intent)
    {
        if (intent?.GetStringExtra(ChatExtra) is { } chat) { ChatInbox.Put(chat); return; }
        if (intent?.Action is not (Intent.ActionSend or Intent.ActionSendMultiple)) return;
        var text = intent.GetCharSequenceExtra(Intent.ExtraText)?.ToString();
        var type = Java.Lang.Class.FromType(typeof(Android.Net.Uri));
        var uris = new List<Android.Net.Uri>();
        if (intent.Action == Intent.ActionSend) { if (IntentCompat.GetParcelableExtra(intent, Intent.ExtraStream, type) is Android.Net.Uri one) uris.Add(one); }
        else if (IntentCompat.GetParcelableArrayListExtra(intent, Intent.ExtraStream, type) is { } many) uris.AddRange(many.OfType<Android.Net.Uri>());
        // Only files the other app may hand over. A file path, or Ping's own storage, could be used to pull out private data.
        uris.RemoveAll(u => u.Scheme != ContentResolver.SchemeContent || u.Authority?.Split('@')[^1].StartsWith(PackageName!, StringComparison.OrdinalIgnoreCase) != false);
        if (uris.Count == 0 && string.IsNullOrWhiteSpace(text)) return;
        var resolver = ContentResolver!;
        // The other app may be slow to describe its files, so this stays off the interface thread.
        _ = Task.Run(() => ShareInbox.Put(new SharedItems(text, [.. uris.Take(100).Select(u => Describe(resolver, u))])));
    }

    private static SharedFile Describe(ContentResolver resolver, Android.Net.Uri uri)
    {
        string? name = null; long size = 0;
        try
        {
            using var row = resolver.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);
            if (row?.MoveToFirst() == true)
            {
                if (row.GetColumnIndex(IOpenableColumns.DisplayName) is >= 0 and var n) name = row.GetString(n);
                if (row.GetColumnIndex(IOpenableColumns.Size) is >= 0 and var s && !row.IsNull(s)) size = row.GetLong(s);
            }
        }
        catch (Java.Lang.Exception) { }
        return new SharedFile(name ?? uri.LastPathSegment ?? "", size, () => resolver.OpenInputStream(uri) ?? throw new FileNotFoundException("The other app no longer offers this file. Share it again."));
    }
}
