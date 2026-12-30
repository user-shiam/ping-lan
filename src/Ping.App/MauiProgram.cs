using Microsoft.Extensions.Logging;
using Ping.Core;
using Ping.UI;
#if ANDROID || MACCATALYST
using BarcodeScanning;
#endif
#if WINDOWS || MACCATALYST
using Shiny;
#endif
namespace Ping.App;
public static class MauiProgram
{
    // PING_DATA and PING_PORT let a second copy run beside the real one, as the browser host already allows.
    private static readonly string? CustomData = Environment.GetEnvironmentVariable("PING_DATA");
    public static string DataDirectory => CustomData ?? Path.Combine(FileSystem.AppDataDirectory, "Ping");

    private static IFallbackLink? Fallback() =>
#if ANDROID || WINDOWS
        new BluetoothLink();
#else
        null;
#endif

    // A second copy with its own data folder keeps its files there too.
    private static string? Downloads() => CustomData is not null ? null :
#if ANDROID
        Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)?.AbsolutePath;
#elif MACCATALYST
        // In the App Sandbox this is a link in Ping's container that leads to the real folder.
        Foundation.NSFileManager.DefaultManager.GetUrls(Foundation.NSSearchPathDirectory.DownloadsDirectory, Foundation.NSSearchPathDomain.User).FirstOrDefault()?.Path;
#else
        DownloadFolder.ForThisUser();
#endif

    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder().UseMauiApp<App>();
#if ANDROID || MACCATALYST
        builder.UseBarcodeScanning();
#endif
#if WINDOWS || MACCATALYST
        builder.UseShinyDesktop();
#endif
        var port = int.TryParse(Environment.GetEnvironmentVariable("PING_PORT"), out var custom) ? custom : 47821;
        // A custom data folder keeps its own keys, so it can never replace the real device identity.
        builder.Services.AddSingleton(new PingEngine(new EngineOptions(DataDirectory, port, Assistants: OperatingSystem.IsWindows(), AppDirectory: OperatingSystem.IsWindows() ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(FileSystem.AppDataDirectory)) : null, DownloadDirectory: Downloads()), CustomData is null ? new MauiSecrets() : null, Fallback()));
        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddSingleton<NativeLifetime>();
        builder.Services.AddSingleton<IDeviceActions, NativeActions>();
#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
        builder.Logging.AddDebug();
#endif
        return builder.Build();
    }
}
