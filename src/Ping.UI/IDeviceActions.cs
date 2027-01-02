namespace Ping.UI;

public interface IDeviceActions
{
    bool IsNative { get; }
    bool CanOpenFolders => false;
    /// <summary>A better first name than the network one, which is "localhost" on every Android phone.</summary>
    string? SuggestedName => null;
    bool CanScanQr => false;
    bool SupportsBackground => false;
    bool CanQuit => false;
    /// <summary>What starting by itself means on this device. Null when Ping cannot do that here.</summary>
    (string Title, string Description)? AutoStart => null;
    string BackgroundDescription => "";
    string? BackgroundStatus => null;
    event Action? QuickPingRequested { add { } remove { } }
    event Action? ShareReceived { add { } remove { } }
    SharedItems? TakeShared() => null;
    /// <summary>Someone clicked a notification. The id is the paired device whose chat to show.</summary>
    event Action? ChatRequested { add { } remove { } }
    string? TakeRequestedChat() => null;
    /// <summary>True when Bluetooth could reach a nearby computer, but is off or not allowed yet.</summary>
    bool NeedsBluetooth => false;
    Task TurnOnBluetoothAsync() => Task.CompletedTask;
    Task<string?> ScanQrAsync() => Task.FromResult<string?>(null);
    bool TakePendingQuickPing() => false;
    /// <summary>Brings Ping in front of other apps, because a question needs an answer.</summary>
    Task ShowWindowAsync() => Task.CompletedTask;
    Task HideWindowAsync() => Task.CompletedTask;
    Task QuitAsync() => Task.CompletedTask;
    Task OpenFileAsync(string path, string name);
    Task OpenFolderAsync(string path);
    Task CopyAsync(string text);
}
