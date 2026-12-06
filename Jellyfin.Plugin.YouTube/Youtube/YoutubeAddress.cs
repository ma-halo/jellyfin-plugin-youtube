using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>A pasted address: of a playlist, or of one video.</summary>
public sealed record YoutubeLink(string? VideoId, string? PlaylistId);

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

    // generated mixes (RD…) have no end, and "watch later" and "liked" are a signed-in account's own
    [GeneratedRegex("^(?!RD|WL$|LL$)[A-Za-z0-9_-]{2,64}$")]
    private static partial Regex PlaylistIdPattern();

    /// <summary>The longest address taken.</summary>
    public const int LongestLink = 1000;

    public static bool IsPlaylistId(string? id) => id is not null && PlaylistIdPattern().IsMatch(id);

    public static string Playlist(string playlistId) => IsPlaylistId(playlistId)
        ? "https://www.youtube.com/playlist?list=" + playlistId
        : throw new ArgumentException("not a playlist id", nameof(playlistId));

    /// <summary>Whether what a person typed is meant as an address of YouTube's, not as words to search for.</summary>
    public static bool IsLinkLike(string? input)
        => input?.Trim() is { } text && !text.Any(char.IsWhiteSpace)
           && (text.Contains("youtube.com/", StringComparison.OrdinalIgnoreCase) || text.Contains("youtu.be/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a pasted address points to: a playlist (also when it names one of its videos too), or one video. Null for
    /// anything else. Only the ids are taken from it: yt-dlp is given an address made from them.
    /// </summary>
    public static YoutubeLink? Link(string? input)
    {
        if (!IsLinkLike(input)) return null;
        var text = input!.Trim();
        if (text.Length > LongestLink) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)) return null;
        var host = url.Host.ToLowerInvariant();
        var shortened = host == "youtu.be";
        if (!shortened && host != "youtube.com" && !host.EndsWith(".youtube.com", StringComparison.Ordinal)) return null;

        var query = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2).GroupBy(p => p[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]));
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var video = parts switch
        {
            [var id] when shortened => id,
            ["watch"] => query.GetValueOrDefault("v"),
            ["shorts" or "live" or "embed", var id] => id,
            _ => null,
        };
        var list = parts is ["watch"] or ["playlist"] || shortened ? query.GetValueOrDefault("list") : null;
        if (IsPlaylistId(list)) return new YoutubeLink(null, list);
        return IsVideoId(video) ? new YoutubeLink(video, null) : null;
    }

    /// <summary>YouTube's own page of channels matching some words, as <see cref="SearchTerms.Clean"/> leaves them.</summary>
    public static string ChannelSearch(string query) => SearchTerms.Clean(query) == query
        // sp: the page's "type: channel" filter
        ? "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query) + "&sp=EgIQAg%3D%3D"
        : throw new ArgumentException("not a search query", nameof(query));

    public static string ChannelById(string channelId) => IsChannelId(channelId)
        ? "https://www.youtube.com/channel/" + channelId
        : throw new ArgumentException("not a channel id", nameof(channelId));
}
