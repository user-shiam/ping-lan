using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ping.Core;

public interface ISecretStore
{
    Task<byte[]?> ReadAsync(string name);
    Task WriteAsync(string name, byte[] value);
}

// The native app injects MAUI SecureStorage. The desktop host uses Windows DPAPI.
public sealed class PlatformSecretStore(string directory) : ISecretStore
{
    public async Task<byte[]?> ReadAsync(string name)
    {
        var path = Path.Combine(directory, name + ".secret");
        if (!File.Exists(path)) return null;
        var data = await File.ReadAllBytesAsync(path);
        return OperatingSystem.IsWindows() ? Protect(data, false) : data;
    }

    public async Task WriteAsync(string name, byte[] value)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, name + ".secret");
        var data = OperatingSystem.IsWindows() ? Protect(value, true) : value;
        await File.WriteAllBytesAsync(path, data);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] Protect(byte[] bytes, bool encrypt)
    {
        var input = new Blob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            Blob output;
            var ok = encrypt ? CryptProtectData(ref input, "Ping", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            try { var result = new byte[output.Length]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }
}

public sealed class EncryptedStateStore(string directory, ISecretStore secrets)
{
    private byte[]? key;
    private readonly SemaphoreSlim gate = new(1);
    private const string AssociatedData = "Ping.State.v1";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false, TypeInfoResolver = PingJson.Default };

    public async Task<AppState> LoadAsync()
    {
        Directory.CreateDirectory(directory);
        key = await secrets.ReadAsync("state-key");
        var path = Path.Combine(directory, "history.ping");
        if (key is null)
        {
            if (File.Exists(path)) throw new CryptographicException("History key is missing. Restore your device data; history has not been overwritten.");
            key = RandomNumberGenerator.GetBytes(32);
            await secrets.WriteAsync("state-key", key);
        }
        if (!File.Exists(path)) return new AppState();
        var bytes = await File.ReadAllBytesAsync(path);
        if (bytes.Length < 29 || bytes[0] != 1) throw new InvalidDataException("Unrecognized Ping history format.");
        var plain = new byte[bytes.Length - 29];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(bytes.AsSpan(1, 12), bytes.AsSpan(29), bytes.AsSpan(13, 16), plain, System.Text.Encoding.UTF8.GetBytes(AssociatedData));
        return JsonSerializer.Deserialize<AppState>(plain, Json) ?? throw new InvalidDataException("Invalid history.");
    }

    public async Task SaveAsync(AppState state)
    {
        await gate.WaitAsync();
        try
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(state, Json);
            var bytes = new byte[plain.Length + 29]; bytes[0] = 1;
            RandomNumberGenerator.Fill(bytes.AsSpan(1, 12));
            using var aes = new AesGcm(key ?? throw new InvalidOperationException("Load store first."), 16);
            aes.Encrypt(bytes.AsSpan(1, 12), plain, bytes.AsSpan(29), bytes.AsSpan(13, 16), System.Text.Encoding.UTF8.GetBytes(AssociatedData));
            var path = Path.Combine(directory, "history.ping");
            await File.WriteAllBytesAsync(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
        }
        finally { gate.Release(); }
    }
}
