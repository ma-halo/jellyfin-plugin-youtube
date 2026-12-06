using System.Text;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// YouTube's descriptions: the whole text where one video was asked about, a snippet of some 160 characters in search
/// results, none in a channel's or a playlist's list.
/// </summary>
public static class Descriptions
{
    private const int Longest = 5000;   // what YouTube lets a description be

    /// <summary>Printable text with plain line ends, not too long; null when there is nothing.</summary>
    public static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = new StringBuilder(Math.Min(text.Length, Longest));
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            if (c == '\n' || !char.IsControl(c)) clean.Append(c);
            else if (c == '\t') clean.Append(' ');
        }

        var result = clean.ToString().Trim();
        if (result.Length > Longest) result = result[..(char.IsHighSurrogate(result[Longest - 1]) ? Longest - 1 : Longest)];
        return result.Length == 0 ? null : result;
    }

    /// <summary>
    /// As an item's overview. Jellyfin Web reads it as Markdown: lines are kept apart with two spaces at their ends,
    /// indents go (they would make code of a line), and a row of dashes is not to make a heading of the line above.
    /// </summary>
    public static string? Overview(string? text)
    {
        if (Clean(text) is not { } clean) return null;
        var lines = new List<string>();
        foreach (var line in clean.Split('\n').Select(l => l.Trim()))
        {
            if (line.Length >= 2 && line.All(c => c is '-' or '=') && lines.Count > 0 && lines[^1].Length > 0) lines.Add(string.Empty);
            lines.Add(line);
        }

        return string.Join("  \n", lines);
    }

    /// <summary>
    /// Whether an item's overview is one of ours that a better one may replace: none, the creator's name (what it held
    /// before descriptions were kept), or the snippet from a search. Anything else was written by somebody.
    /// </summary>
    public static bool Replaceable(string? current, string? creator, string? snippet)
        => string.IsNullOrEmpty(current) || current == creator || (snippet is not null && current == Overview(snippet));
}
