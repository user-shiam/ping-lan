using System.Runtime.InteropServices;
using Microsoft.Win32;
namespace Ping.App.Platforms.Windows;

/// <summary>Starts Ping in the tray when the user signs in to Windows.</summary>
internal static class Startup
{
    private const string Argument = "--background", Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool InBackground { get; } = Environment.GetCommandLineArgs().Contains(Argument);

    // Only an installed copy: a portable folder can be moved or deleted, and a copy with its own data must not replace the real one.
    private static readonly string Folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    public static bool Available { get; } = Environment.GetEnvironmentVariable("PING_DATA") is null && File.Exists(Path.Combine(Folder, "Uninstall.exe"));
    private static bool? current;

    /// <summary>Adds or removes the entry that Windows reads at sign-in. Turning Ping off in Windows' own Startup settings still wins.</summary>
    public static void Set(bool on)
    {
        if (!Available || current == on) return;
        current = on;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Run);
            // The uninstaller removes the entry by the same name, which is the install folder's.
            var name = Path.GetFileName(Folder);
            if (on) key.SetValue(name, $"\"{Path.Combine(Folder, "Ping.App.exe")}\" {Argument}");
            else key.DeleteValue(name, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    public static void Cloak(nint window, bool on) { var value = on ? 1 : 0; _ = DwmSetWindowAttribute(window, 13, ref value, sizeof(int)); }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
