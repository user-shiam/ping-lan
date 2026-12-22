using System.Text.RegularExpressions;
using Ping.Core;

namespace Ping.UI;

/// <summary>Recognises pasted code so there is no mode to switch. A wrong guess only changes how the message is displayed.</summary>
public static partial class CodeText
{
    [GeneratedRegex(@"^\s*```[^\n`]*\r?\n(?<code>.*?)\r?\n?```\s*$", RegexOptions.Singleline)] private static partial Regex Fence();
    [GeneratedRegex(@"[;{}]\s*$|\)\s*:\s*$|=>|^\s*(//|/\*|</?[a-zA-Z]|#include|using [\w.]+;|def \w+\(|class \w+|function\b|(const|let|var) \w+ =|(public|private|protected|static) \w+|(if|for|while|switch)\s*\(|SELECT .+ FROM )")] private static partial Regex CodeLine();

    public static (MessageKind Kind, string Text) Read(string text)
    {
        if (Fence().Match(text) is { Success: true } fenced && fenced.Groups["code"].Value.Trim().Length > 0) return (MessageKind.Code, fenced.Groups["code"].Value);
        var lines = text.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        var code = lines.Count(l => CodeLine().IsMatch(l));
        return (code >= 2 && code * 2 >= lines.Length ? MessageKind.Code : MessageKind.Text, text);
    }
}
