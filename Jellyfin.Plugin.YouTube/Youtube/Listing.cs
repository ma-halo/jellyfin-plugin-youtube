using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// <c>Published</c> is approximate (YouTube shows "3 days ago"); <c>Duration</c> is in seconds and null for a live stream.
/// <c>Channel</c> is the creator's name where each entry has its own: in search results. <c>Description</c>: see
/// <see cref="Descriptions"/>.
/// </summary>
public sealed record Video(
    string Id, string Title, double? Duration, DateTimeOffset? Published, string? LiveStatus, string Thumbnail, string? Channel = null,
    string? Description = null, string? ChannelId = null)
{
    [JsonIgnore]
    public bool IsLive => LiveStatus == "is_live";

    /// <summary>A recording with a known length: what can be played and sought in.</summary>
    [JsonIgnore]
    public bool IsRecording => LiveStatus is not ("is_live" or "is_upcoming") && Duration is > 0;
}

public sealed record Listing(string? ChannelId, string? Title, string? Avatar, IReadOnlyList<Video> Videos);

/// <summary>A channel that a search for channels turned up. <c>Followers</c>: subscribers, as YouTube rounds them.</summary>
public sealed record ChannelHit(string ChannelId, string Title, string? Handle, string? Thumbnail, long? Followers, string? Description);

/// <summary>A playlist: its name, and those of its videos that can be played, in its order.</summary>
public sealed record Playlist(string Title, IReadOnlyList<Video> Videos);

/// <summary>Reads <c>yt-dlp --flat-playlist -J</c> answers for a creator's tab or a search.</summary>
public static class ListingParser
{
    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double? Number(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static IEnumerable<JsonElement> Items(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static string? Creator(JsonElement e) => Text(e, "channel_id") is { } id && YoutubeAddress.IsChannelId(id) ? id : null;

    private static bool IsWebImage(string? url) => url is not null && url.StartsWith("https://", StringComparison.Ordinal);

    /// <summary>Reads the answer of a search for channels.</summary>
    public static IReadOnlyList<ChannelHit> Channels(JsonElement root)
        => Items(root, "entries")
            .Select(entry => (Entry: entry, Id: Creator(entry)))
            .Where(e => e.Id is not null)
            .DistinctBy(e => e.Id)
            .Select(e => new ChannelHit(
                e.Id!, Text(e.Entry, "title") ?? Text(e.Entry, "channel") ?? e.Id!,
                Text(e.Entry, "uploader_id") is ['@', ..] handle ? handle : null,
                // pictures come without "https:"
                Items(e.Entry, "thumbnails").Select(t => Text(t, "url") is { } url && url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : Text(t, "url"))
                    .LastOrDefault(IsWebImage),
                Number(e.Entry, "channel_follower_count") is { } count ? (long)count
                    : long.TryParse(Text(e.Entry, "channel_follower_count"), out var written) ? written : null,
                Descriptions.Clean(Text(e.Entry, "description"))))
            .ToList();

    public static Playlist PlaylistOf(JsonElement root)
    {
        // as a name: one line
        var title = (Descriptions.Clean(Text(root, "title")) ?? "Playlist").ReplaceLineEndings(" ");
        if (title.Length > 150) title = title[..(char.IsHighSurrogate(title[149]) ? 149 : 150)];
        return new Playlist(title, Parse(root).Videos.Where(v => v.IsLive || v.IsRecording).ToList());
    }

    /// <summary>Reads a <c>yt-dlp -J</c> answer about one video; null when it is not one that can be played (yet).</summary>
    public static Video? Single(JsonElement info)
    {
        var id = Text(info, "id");
        if (!YoutubeAddress.IsVideoId(id)) return null;
        var published = Number(info, "release_timestamp") ?? Number(info, "timestamp");
        var thumbnail = Text(info, "thumbnail") is { } picture && IsWebImage(picture) ? picture : $"https://i.ytimg.com/vi/{id}/hqdefault.jpg";
        var video = new Video(id!, Text(info, "title") ?? id!, Number(info, "duration"),
            published is > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)published.Value) : null, Text(info, "live_status"), thumbnail,
            Text(info, "channel") ?? Text(info, "uploader"), Descriptions.Clean(Text(info, "description")), Creator(info));
        return video.IsLive || video.IsRecording ? video : null;
    }

    public static Listing Parse(JsonElement root)
    {
        var videos = new List<Video>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Items(root, "entries"))
        {
            var id = Text(entry, "id");
            // playlists and posts are not videos; members-only videos cannot be played without a membership
            if (!YoutubeAddress.IsVideoId(id) || !seen.Add(id!) || Text(entry, "availability") is "subscriber_only" or "premium_only" or "needs_auth") continue;
            var published = Number(entry, "timestamp") ?? Number(entry, "release_timestamp");
            var thumbnail = Items(entry, "thumbnails").Select(t => Text(t, "url")).LastOrDefault(IsWebImage)   // the largest comes last
                ?? $"https://i.ytimg.com/vi/{id}/hqdefault.jpg";
            videos.Add(new Video(id!, Text(entry, "title") ?? id!, Number(entry, "duration"),
                published is > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)published.Value) : null, Text(entry, "live_status"), thumbnail,
                Text(entry, "channel") ?? Text(entry, "uploader"), Descriptions.Clean(Text(entry, "description")), Creator(entry)));
        }

        // a tab names its channel at the top; its pictures are the banner and the avatar
        var pictures = Items(root, "thumbnails").ToList();
        var avatar = pictures.Where(t => Text(t, "id") == "avatar_uncropped").Select(t => Text(t, "url")).FirstOrDefault(IsWebImage)
            ?? pictures.Where(t => Number(t, "width") is { } w && w == Number(t, "height")).Select(t => Text(t, "url")).LastOrDefault(IsWebImage);
        var channelId = Text(root, "channel_id");
        return new Listing(YoutubeAddress.IsChannelId(channelId) ? channelId : null, Text(root, "channel") ?? Text(root, "uploader"), avatar, videos);
    }
}
