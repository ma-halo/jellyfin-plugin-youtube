using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// <c>Published</c> is approximate (YouTube shows "3 days ago"); <c>Duration</c> is in seconds and null for a live stream.
/// <c>Channel</c> is the creator's name where each entry has its own: in search results.
/// </summary>
public sealed record Video(
    string Id, string Title, double? Duration, DateTimeOffset? Published, string? LiveStatus, string Thumbnail, string? Channel = null)
{
    [JsonIgnore]
    public bool IsLive => LiveStatus == "is_live";

    /// <summary>A recording with a known length: what can be played and sought in.</summary>
    [JsonIgnore]
    public bool IsRecording => LiveStatus is not ("is_live" or "is_upcoming") && Duration is > 0;
}

public sealed record Listing(string? ChannelId, string? Title, string? Avatar, IReadOnlyList<Video> Videos);

/// <summary>Reads <c>yt-dlp --flat-playlist -J</c> answers for a creator's tab or a search.</summary>
public static class ListingParser
{
    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double? Number(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static IEnumerable<JsonElement> Items(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static bool IsWebImage(string? url) => url is not null && url.StartsWith("https://", StringComparison.Ordinal);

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
                Text(entry, "channel") ?? Text(entry, "uploader")));
        }

        // a tab names its channel at the top; its pictures are the banner and the avatar
        var pictures = Items(root, "thumbnails").ToList();
        var avatar = pictures.Where(t => Text(t, "id") == "avatar_uncropped").Select(t => Text(t, "url")).FirstOrDefault(IsWebImage)
            ?? pictures.Where(t => Number(t, "width") is { } w && w == Number(t, "height")).Select(t => Text(t, "url")).LastOrDefault(IsWebImage);
        var channelId = Text(root, "channel_id");
        return new Listing(YoutubeAddress.IsChannelId(channelId) ? channelId : null, Text(root, "channel") ?? Text(root, "uploader"), avatar, videos);
    }
}
