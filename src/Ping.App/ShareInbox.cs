using Ping.UI;
namespace Ping.App;

/// <summary>Holds what another app shared until the interface is ready to show it.</summary>
internal static class ShareInbox
{
    private static SharedItems? waiting;
    public static event Action? Arrived;
    public static void Put(SharedItems items) { Interlocked.Exchange(ref waiting, items); Arrived?.Invoke(); }
    public static SharedItems? Take() => Interlocked.Exchange(ref waiting, null);
}

/// <summary>Holds the chat someone opened from a notification until the interface is ready to show it.</summary>
internal static class ChatInbox
{
    private static string? waiting;
    public static event Action? Arrived;
    public static void Put(string peerId) { Interlocked.Exchange(ref waiting, peerId); Arrived?.Invoke(); }
    public static string? Take() => Interlocked.Exchange(ref waiting, null);
}
