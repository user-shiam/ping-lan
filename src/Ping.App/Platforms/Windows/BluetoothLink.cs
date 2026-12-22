using Ping.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;
using Windows.Networking.Sockets;

namespace Ping.App;

/// <summary>Answers paired phones over Bluetooth. Windows never dials: Android hides a phone's Bluetooth address, even from its own apps.</summary>
public sealed class BluetoothLink : IFallbackLink
{
    public static readonly Guid Service = new("6f1d2b7e-5b0c-4f0e-9a53-70696e673031");
    private RfcommServiceProvider? provider;
    private StreamSocketListener? listener;

    public string? Address { get; private set; }
    public bool CanDial => false;

    public async Task StartAsync(Func<Stream, Task> accept, CancellationToken ct)
    {
        try
        {
            // Bluetooth can be switched off and on at any time, so this keeps checking.
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var adapter = await BluetoothAdapter.GetDefaultAsync();
                    var on = adapter is { IsClassicSupported: true } && await adapter.GetRadioAsync() is { State: RadioState.On };
                    if (!on) Stop();
                    else if (Address is null) await ListenAsync(adapter!, accept);
                }
                // Windows reports a missing or busy adapter in many ways. None of them may affect the rest of Ping.
                catch (Exception) { Stop(); }
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { Stop(); }
    }

    private async Task ListenAsync(BluetoothAdapter adapter, Func<Stream, Task> accept)
    {
        provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Service));
        listener = new StreamSocketListener();
        listener.ConnectionReceived += (sender, e) =>
        {
            var socket = e.Socket;
            _ = accept(new DuplexStream(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0), socket.Dispose));
        };
        // Ping brings its own encryption and device check, so Windows does not need to pair with the phone first.
        await listener.BindServiceNameAsync(provider.ServiceId.AsString(), SocketProtectionLevel.PlainSocket);
        provider.StartAdvertising(listener);
        Address = adapter.BluetoothAddress.ToString("X12");
    }

    private void Stop()
    {
        Address = null;
        try { provider?.StopAdvertising(); } catch (Exception) { }
        try { listener?.Dispose(); } catch (Exception) { }
        provider = null; listener = null;
    }

    public Task<Stream> ConnectAsync(string address, CancellationToken ct) => throw new IOException("This computer waits for phones to connect.");
    public ValueTask DisposeAsync() { Stop(); return ValueTask.CompletedTask; }
}
