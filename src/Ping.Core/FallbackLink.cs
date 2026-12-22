namespace Ping.Core;

/// <summary>
/// A way to reach a paired device when the two share no network, such as Bluetooth. It only carries bytes:
/// the same pinned TLS runs on top, so it needs no trust of its own.
/// One side may be unable to dial. The phone always dials, and the computer hands over its messages on that connection.
/// </summary>
public interface IFallbackLink : IAsyncDisposable
{
    /// <summary>Where paired devices can reach this one, or null when they cannot.</summary>
    string? Address { get; }
    /// <summary>True when this device may open connections right now.</summary>
    bool CanDial { get; }
    /// <summary>Starts listening, if this device can. The callback owns the stream it is given.</summary>
    Task StartAsync(Func<Stream, Task> accept, CancellationToken ct);
    /// <summary>Failures are reported as <see cref="IOException"/>.</summary>
    Task<Stream> ConnectAsync(string address, CancellationToken ct);
}

/// <summary>Joins the separate reading and writing halves that Bluetooth sockets offer.</summary>
public sealed class DuplexStream(Stream input, Stream output, Action close) : Stream
{
    private int closed;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken ct) => Guard(async () => { await output.FlushAsync(ct); return 0; }, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Guard(() => input.ReadAsync(buffer, ct).AsTask(), ct));
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => new(Guard(async () => { await output.WriteAsync(buffer, ct); await output.FlushAsync(ct); return 0; }, ct));

    // A blocked Bluetooth read ignores cancellation, so cancelling closes the connection underneath it.
    private async Task<int> Guard(Func<Task<int>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var stop = ct.Register(Close);
        try { return await Task.Run(action, CancellationToken.None); }
        catch (Exception ex) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Cancelled.", ex, ct); }
        catch (Exception ex) when (ex is not (IOException or OperationCanceledException)) { throw new IOException("The connection was lost.", ex); }
    }
    public override void Close() { if (Interlocked.Exchange(ref closed, 1) == 0) try { close(); } catch (Exception) { } base.Close(); }
    protected override void Dispose(bool disposing) { if (disposing && Interlocked.Exchange(ref closed, 1) == 0) try { close(); } catch (Exception) { } base.Dispose(disposing); }
}
