using System.Runtime.InteropServices;
namespace Ping.App.Platforms.Windows;

/// <summary>
/// The tray library reports clicks on its icon but ignores clicks on its notifications, so Ping also
/// listens to the hidden window that Windows sends both to.
/// </summary>
internal static class NotificationClicks
{
    private const string TrayWindow = "ShinyTrayHostWindow";
    private const uint TrayMessage = 0x800;
    private const int NotificationClicked = 0x405, WindowProcedure = -4;

    private delegate nint Procedure(nint window, uint message, nint w, nint l);
    // Windows keeps only a raw pointer to this, so it must never be collected.
    private static Procedure? ours;
    private static nint theirs;

    public static void Listen(Action clicked)
    {
        if (ours is not null) return;
        nint window = 0;
        do
        {
            window = FindWindowEx(0, window, TrayWindow, null);
            if (window == 0) return;
            _ = GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId) break;
        } while (true);
        ours = (target, message, w, l) =>
        {
            if (message == TrayMessage && (l & 0xFFFF) == NotificationClicked) clicked();
            return CallWindowProc(theirs, target, message, w, l);
        };
        theirs = GetWindowLongPtr(window, WindowProcedure);
        SetWindowLongPtr(window, WindowProcedure, Marshal.GetFunctionPointerForDelegate(ours));
    }

    /// <summary>Windows may refuse to hand over the keyboard. The window must still end up on top, where it was asked for.</summary>
    public static void BringToFront(nint window)
    {
        if (SetForegroundWindow(window) && GetForegroundWindow() == window) return;
        const uint keepPlaceAndSize = 0x1 | 0x2 | 0x10;
        SetWindowPos(window, -1, 0, 0, 0, 0, keepPlaceAndSize);
        SetWindowPos(window, -2, 0, 0, 0, 0, keepPlaceAndSize);
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string type, string? title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")] private static extern nint CallWindowProc(nint previous, nint window, uint message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
