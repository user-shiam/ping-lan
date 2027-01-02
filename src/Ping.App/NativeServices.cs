using Ping.Core;
using Ping.UI;
namespace Ping.App;
public sealed class MauiSecrets : ISecretStore
{
    public async Task<byte[]?> ReadAsync(string name)
    {
        var value = await SecureStorage.Default.GetAsync("ping-" + name);
        return value is null ? null : Convert.FromBase64String(value);
    }
    public Task WriteAsync(string name, byte[] value) => SecureStorage.Default.SetAsync("ping-" + name, Convert.ToBase64String(value));
}
public sealed class NativeActions(NativeLifetime lifetime) : IDeviceActions
{
    public bool IsNative => true;
    public string? SuggestedName => OperatingSystem.IsAndroid() ? DeviceInfo.Current.Model : null;
    public bool CanScanQr => OperatingSystem.IsAndroid() || OperatingSystem.IsMacCatalyst();
    public bool SupportsBackground => lifetime.Supported;
    public bool CanQuit => lifetime.CanQuit;
    public (string Title, string Description)? AutoStart => lifetime.AutoStart;
    public string BackgroundDescription => lifetime.Description;
    public string? BackgroundStatus => lifetime.Status;
    public event Action? QuickPingRequested { add => lifetime.QuickPingRequested += value; remove => lifetime.QuickPingRequested -= value; }
    public bool TakePendingQuickPing() => lifetime.TakePendingQuickPing();
    public event Action? ShareReceived { add => ShareInbox.Arrived += value; remove => ShareInbox.Arrived -= value; }
    public SharedItems? TakeShared() => ShareInbox.Take();
    public event Action? ChatRequested { add => ChatInbox.Arrived += value; remove => ChatInbox.Arrived -= value; }
    public string? TakeRequestedChat() => ChatInbox.Take();
#if ANDROID
    public bool NeedsBluetooth => BluetoothLink.NeedsAttention;
    public Task TurnOnBluetoothAsync() => BluetoothLink.TurnOnAsync();
#endif
#if WINDOWS
    public Task ShowWindowAsync() => MainThread.InvokeOnMainThreadAsync(lifetime.Show);
#endif
    public Task HideWindowAsync() { lifetime.Hide(); return Task.CompletedTask; }
    public Task QuitAsync() { lifetime.Quit(); return Task.CompletedTask; }
    public async Task<string?> ScanQrAsync()
    {
#if ANDROID || MACCATALYST
        var page = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (!await BarcodeScanning.Methods.AskForRequiredPermissionAsync()) throw new InvalidOperationException("Ping needs camera access to scan. You can paste the invitation instead.");
            var scan = new ScanPage();
            var navigation = Application.Current?.Windows.FirstOrDefault()?.Page?.Navigation ?? throw new InvalidOperationException("Open Ping before starting the camera.");
            await navigation.PushModalAsync(scan);
            return scan;
        });
        return await page.Result;
#else
        return await Task.FromResult<string?>(null);
#endif
    }
    public bool CanOpenFolders => OperatingSystem.IsWindows() || OperatingSystem.IsAndroid();
    public Task CopyAsync(string text) => Clipboard.Default.SetTextAsync(text);
    public async Task OpenFileAsync(string path, string name) => await Launcher.Default.OpenAsync(new OpenFileRequest(name, new ReadOnlyFile(path)));
    public async Task OpenFolderAsync(string path)
    {
#if WINDOWS
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
        await Windows.System.Launcher.LaunchFolderAsync(folder);
#elif ANDROID
        // Android has no way to open any folder, but every phone can show its Downloads.
        var view = new Android.Content.Intent(Android.App.DownloadManager.ActionViewDownloads).AddFlags(Android.Content.ActivityFlags.NewTask);
        try { Android.App.Application.Context.StartActivity(view); }
        catch (Android.Content.ActivityNotFoundException) { throw new InvalidOperationException("Open your phone's Files app and look in Download."); }
        await Task.CompletedTask;
#else
        await Share.Default.RequestAsync(new ShareFileRequest { Title = "Shared with Ping", File = new ShareFile(path) });
#endif
    }
}
