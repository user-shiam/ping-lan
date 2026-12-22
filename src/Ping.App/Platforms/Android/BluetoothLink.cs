using Android.Bluetooth;
using Android.Content;
using Android.Content.PM;
using Ping.Core;

namespace Ping.App;

/// <summary>Dials a paired computer over Bluetooth. It connects by address, so it never scans and never needs location access.</summary>
public sealed class BluetoothLink : IFallbackLink
{
    private const string ConnectPermission = "android.permission.BLUETOOTH_CONNECT";
    private static readonly Java.Util.UUID Service = Java.Util.UUID.FromString("6f1d2b7e-5b0c-4f0e-9a53-70696e673031")!;
    private static BluetoothAdapter? Adapter => (Android.App.Application.Context.GetSystemService(Context.BluetoothService) as BluetoothManager)?.Adapter;
    private static bool Allowed => !OperatingSystem.IsAndroidVersionAtLeast(31) || Android.App.Application.Context.CheckSelfPermission(ConnectPermission) == Permission.Granted;

    public string? Address => null;
    public bool CanDial { get { try { return Allowed && Adapter is { IsEnabled: true }; } catch (Java.Lang.Exception) { return false; } } }
    /// <summary>True when the phone has Bluetooth, but it is off or Ping may not use it yet.</summary>
    public static bool NeedsAttention { get { try { return Adapter is { } adapter && (!Allowed || !adapter.IsEnabled); } catch (Java.Lang.Exception) { return false; } } }

    public static async Task TurnOnAsync()
    {
        if (!Allowed && await Permissions.RequestAsync<Permissions.Bluetooth>() != PermissionStatus.Granted) throw new InvalidOperationException("Ping may not use Bluetooth. Allow Nearby devices for Ping in Android’s settings.");
        if (Adapter is { IsEnabled: false }) Platform.CurrentActivity?.StartActivity(new Intent(BluetoothAdapter.ActionRequestEnable));
    }

    public Task StartAsync(Func<Stream, Task> accept, CancellationToken ct) => Task.CompletedTask;

    public async Task<Stream> ConnectAsync(string address, CancellationToken ct)
    {
        BluetoothSocket? socket = null;
        try
        {
            var device = Adapter?.GetRemoteDevice(string.Join(':', address.ToUpperInvariant().Chunk(2).Select(c => new string(c))));
            // "Insecure" only means Android does not pair first. Ping's own encryption and device check run on top.
            socket = device?.CreateInsecureRfcommSocketToServiceRecord(Service) ?? throw new IOException("Bluetooth is unavailable.");
            var opened = socket;
            // Connecting blocks and cannot be cancelled, so cancelling closes the socket.
            await using (ct.Register(() => Close(opened))) await Task.Run(opened.Connect, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new DuplexStream(opened.InputStream!, opened.OutputStream!, () => Close(opened));
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or IOException or ArgumentException)
        {
            if (socket is not null) Close(socket);
            ct.ThrowIfCancellationRequested();
            throw new IOException("The computer is not in Bluetooth range.", ex);
        }
        catch (OperationCanceledException) { if (socket is not null) Close(socket); throw; }
    }
    private static void Close(BluetoothSocket socket) { try { socket.Close(); } catch (Exception ex) when (ex is Java.Lang.Exception or IOException) { } }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
