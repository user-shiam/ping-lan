using System.Security.Cryptography;
using System.Text;
namespace Ping.App.Platforms.Windows;

/// <summary>
/// Ping keeps running in the tray, so opening it again must reveal that copy rather than start a
/// second one that cannot use the same port and history.
/// </summary>
internal static class SingleInstance
{
    private static Mutex? owner;
    private static EventWaitHandle? reveal;

    public static bool Claim(string dataDirectory, bool show)
    {
        var name = "Ping-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant())))[..16];
        reveal = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-reveal");
        owner = new Mutex(true, name, out var first);
        if (!first && show) reveal.Set();
        return first;
    }

    public static void Listen(Action show)
    {
        if (reveal is null) return;
        var thread = new Thread(() => { while (true) { reveal.WaitOne(); show(); } }) { IsBackground = true, Name = "Ping reveal" };
        thread.Start();
    }
}
