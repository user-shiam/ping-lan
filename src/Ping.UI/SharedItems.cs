using Microsoft.AspNetCore.Components.Forms;

namespace Ping.UI;

/// <summary>Text and files another app handed to Ping. Nothing is sent until someone picks a device.</summary>
public sealed record SharedItems(string? Text, IReadOnlyList<SharedFile> Files);

/// <summary>A file offered by another app. It is read only when it is sent.</summary>
public sealed class SharedFile(string name, long size, Func<Stream> open) : IBrowserFile
{
    public string Name { get; } = SafeName(name);
    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
    public long Size => size;
    public string ContentType => "";
    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => open();

    // Phones allow names that Windows does not, such as "Photo 10:45.jpg".
    private static string SafeName(string name)
    {
        var clean = new string([.. name.Select(c => char.IsControl(c) || "/\\:<>|?*\"".Contains(c) ? '_' : c)]).Trim().TrimEnd('.');
        if (clean.Length == 0) return "Shared file";
        var extension = Path.GetExtension(clean);
        if (extension.Length > 20) extension = "";
        return clean.Length <= 180 ? clean : clean[..(180 - extension.Length)] + extension;
    }
}
