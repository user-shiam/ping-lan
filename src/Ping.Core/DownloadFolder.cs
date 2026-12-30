using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Ping.Core;

/// <summary>Finds the user's normal Downloads folder and gives received files their final names in it.</summary>
public static partial class DownloadFolder
{
    /// <summary>The user's Downloads folder on a desktop. Android and Mac apps ask their own system for it instead.</summary>
    public static string? ForThisUser()
    {
        if (OperatingSystem.IsWindows())
        {
            // The user may have moved the folder to another drive, so its place is asked for rather than guessed.
            var result = SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var text);
            try { if (result == 0 && Marshal.PtrToStringUni(text) is { Length: > 0 } path) return path; }
            finally { Marshal.FreeCoTaskMem(text); }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length == 0 ? null : Path.Combine(home, "Downloads");
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    /// <summary>
    /// Moves a finished file into the folder under its own name, or "name (1)" when that is taken. The name is reserved first,
    /// so a file that is already there can never be replaced.
    /// </summary>
    internal static string Place(string source, string folder, string name)
    {
        for (var i = 0; ; i++)
        {
            var target = Path.Combine(folder, i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
            try { new FileStream(target, FileMode.CreateNew, FileAccess.Write).Dispose(); }
            catch (IOException) when (i < 999) { continue; }
            try { File.Move(source, target, true); return target; }
            catch { try { File.Delete(target); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } throw; }
        }
    }

    /// <summary>A file's own name, without the message ID that earlier versions put in front of it.</summary>
    internal static string OriginalName(string path) => OldName().Replace(Path.GetFileName(path), "$1");
    [GeneratedRegex("^[0-9a-fA-F]{32}-(.+)$", RegexOptions.Singleline)]
    private static partial Regex OldName();
}
