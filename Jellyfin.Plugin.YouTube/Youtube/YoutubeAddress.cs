using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// What may be handed to yt-dlp. Everything a user types is turned into one of these addresses first, so yt-dlp is
/// never given a site other than YouTube, a local file, or something it would read as an option.
/// </summary>
public static partial class YoutubeAddress
{
    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdPattern();

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$")]
    private static partial Regex ChannelIdPattern();

    // handles and the older /c/ and /user/ names: letters of any script, digits and . _ - ·
    [GeneratedRegex(@"^[\p{L}\p{M}\p{N}._·-]{1,100}$")]
    private static partial Regex NamePattern();

    public static bool IsVideoId(string? id) => id is not null && VideoIdPattern().IsMatch(id);

    public static bool IsChannelId(string? id) => id is not null && ChannelIdPattern().IsMatch(id);

    public static string Watch(string videoId) => IsVideoId(videoId)
        ? "https://www.youtube.com/watch?v=" + videoId
        : throw new ArgumentException("not a video id", nameof(videoId));

    /// <summary>
    /// A creator's page (<c>https://www.youtube.com/@Name</c>, /channel/UC…, /c/…, /user/…) from what a person pastes:
    /// a handle, a channel id, or any tab of the channel. Null for anything else.
    /// </summary>
    public static string? Creator(string? input)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 300) return null;
        if (text.StartsWith('@')) text = "https://www.youtube.com/" + text;
        else if (IsChannelId(text)) text = "https://www.youtube.com/channel/" + text;
        else if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)) return null;
        var host = url.Host.ToLowerInvariant();
        if (host != "youtube.com" && !host.EndsWith(".youtube.com", StringComparison.Ordinal)) return null;

        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        return parts switch
        {
            [['@', .. var handle], ..] when NamePattern().IsMatch(handle) => "https://www.youtube.com/@" + Uri.EscapeDataString(handle),
            ["channel", var id, ..] when IsChannelId(id) => "https://www.youtube.com/channel/" + id,
            ["c" or "user", var name, ..] when NamePattern().IsMatch(name) => $"https://www.youtube.com/{parts[0]}/{Uri.EscapeDataString(name)}",
            _ => null,
        };
    }

    /// <summary>yt-dlp's own form of a search. The query must be as <see cref="SearchTerms.Clean"/> leaves it.</summary>
    public static string Search(string query, int count) => SearchTerms.Clean(query) == query
        ? $"ytsearch{Math.Clamp(count, 1, 50)}:{query}"
        : throw new ArgumentException("not a search query", nameof(query));

    public static string ChannelById(string channelId) => IsChannelId(channelId)
        ? "https://www.youtube.com/channel/" + channelId
        : throw new ArgumentException("not a channel id", nameof(channelId));
}
