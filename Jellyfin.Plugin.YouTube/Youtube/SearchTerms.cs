using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>What a person searches YouTube for, in Jellyfin's search box ("yt cats") or on the My YouTube page.</summary>
public static class SearchTerms
{
    public const int MinLength = 2;
    public const int MaxLength = 100;
    private const string Prefix = "yt";

    /// <summary>The query of a Jellyfin search that is meant for YouTube; null for any other search.</summary>
    public static string? Prefixed(string? term)
    {
        var text = term?.TrimStart();
        if (text is null || text.Length <= Prefix.Length || !text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || !char.IsWhiteSpace(text[Prefix.Length]))
        {
            return null;
        }

        return Wanted(text[Prefix.Length..]);
    }

    /// <summary>
    /// What is asked for: a pasted address of a video or playlist as it is (also longer than words may be), otherwise
    /// words as <see cref="Clean"/> leaves them. Null for neither, and for an address of anything else.
    /// </summary>
    public static string? Wanted(string? input)
        => YoutubeAddress.IsLinkLike(input)
            ? YoutubeAddress.Link(input) is null ? null : input!.Trim()
            : Clean(input);

    /// <summary>One line of printable text with single spaces; null when too short or too long to search for.</summary>
    public static string? Clean(string? query)
    {
        if (query is null || query.Length > 10 * MaxLength) return null;
        var text = new StringBuilder(query.Length);
        var space = false;
        foreach (var rune in query.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                space = text.Length > 0;
                continue;
            }

            // a lone half of a surrogate pair arrives here as the replacement character
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control) continue;
            if (space) text.Append(' ');
            space = false;
            text.Append(rune.ToString());
        }

        return text.Length is >= MinLength and <= MaxLength ? text.ToString() : null;
    }
}
