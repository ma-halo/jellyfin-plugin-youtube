using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>One of YouTube's addresses (an HLS media playlist, or a whole file), and the headers it must be asked with.</summary>
public sealed record Rendition(string Url, IReadOnlyDictionary<string, string> Headers, string? Codec);

/// <summary>One of YouTube's MP4 picture files of a video, of the kind that can be streamed as it is.</summary>
public sealed record OfferedFile(string Codec, int Quality, int? Width, int? Height, double? Fps, int? Kbps, long? Size);

/// <summary>The sound file that goes with them.</summary>
public sealed record OfferedSound(int? Kbps, int? SampleRate, int? Channels, long? Size);

/// <summary>
/// What one video resolved to. <c>Mp4</c>: the two renditions are MP4 files (<see cref="VirtualMp4"/> presents them as
/// one), otherwise HLS playlists. <c>Audio</c> is null when the video playlist carries the sound itself.
/// <c>Expires</c> is when YouTube stops answering the addresses.
/// </summary>
public sealed record Resolved(
    bool IsLive, Rendition Video, Rendition? Audio, int? Width, int? Height, double? Fps, long Bandwidth, DateTimeOffset Expires,
    bool Mp4 = false)
{
    public IReadOnlyList<SubtitleTrack> Subtitles { get; init; } = [];

    /// <summary>YouTube answers 403 to the addresses before this time: a few seconds, as if for an advertisement.</summary>
    public DateTimeOffset? AvailableAt { get; init; }

    /// <summary>The largest picture YouTube has of this video in any format, as a "quality" like 1080.</summary>
    public int? BestQuality { get; init; }

    /// <summary>The proxy these addresses were asked for through; they are fetched through it too.</summary>
    public string? ProxyId { get; init; }

    /// <summary>Every MP4 picture file YouTube has of it, whichever formats were asked for.</summary>
    public IReadOnlyList<OfferedFile> Offered { get; init; } = [];

    public OfferedSound? Sound { get; init; }

    /// <summary>Every quality, format and frame rate it can be downloaded in.</summary>
    public IReadOnlyList<DownloadOption> Downloadable { get; init; } = [];

    /// <summary>A stream that has just ended, which YouTube is still turning into a recording.</summary>
    public bool Processing { get; init; }

    /// <summary>The day it came out, exactly: listings only have YouTube's rounded "3 weeks ago".</summary>
    public DateTimeOffset? Published { get; init; }

    /// <summary>The whole description; empty when the video has none.</summary>
    public string? Description { get; init; }

    /// <summary>The quality of the picture picked here.</summary>
    public int? Quality => ResolveParser.Quality(Width, Height);
}

public static partial class ResolveParser
{
    [GeneratedRegex(@"[/?&]expire[/=](\d{9,11})")]
    private static partial Regex Expire();

    /// <summary>
    /// With <paramref name="mp4Codecs"/>, the two MP4 files first, in one of those formats: they can be played without
    /// re-packaging. Otherwise, and where there are none (live streams), HLS: it lists every segment with its time, so a
    /// player can jump anywhere. <see cref="Sort"/> keeps it to the largest picture asked for.
    /// </summary>
    public static string Format(IReadOnlyList<string> mp4Codecs)
    {
        const string hls = "bv[protocol^=m3u8]+ba[protocol^=m3u8]/b[protocol^=m3u8]";
        return mp4Codecs.Count > 0 ? $"bv[ext=mp4][protocol=https]{Codecs.Filter(mp4Codecs)}+ba[ext=m4a][protocol=https]/{hls}" : hls;
    }

    // whole files before segment lists: they download faster
    public static string DownloadSort(int maxQuality) => $"lang,res:{maxQuality},proto,vcodec:h264,acodec:aac,channels:2";

    /// <summary>
    /// Exactly the kind of file picked, with no fallback to another; <see cref="DownloadSort"/> picks the quality.
    /// </summary>
    public static string DownloadFormat(string codec, bool highFps, bool hdr)
        => $"bv{Codecs.Filter([codec])}{(highFps ? $"[fps>{DownloadOption.StandardFps}]" : $"[fps<=?{DownloadOption.StandardFps}]")}"
            + $"{(hdr ? "[dynamic_range!=SDR]" : "[dynamic_range=?SDR]")}+ba";

    /// <summary>
    /// Every quality, format and frame rate a <c>yt-dlp -J</c> answer offers for download, the largest first. Of several
    /// files alike in all three: a whole file before segments, and plain before HDR.
    /// </summary>
    public static IReadOnlyList<DownloadOption> Options(JsonElement info)
    {
        var sound = Sound(info)?.Size;
        return Formats(info)
            .Where(f => Codec(f, "acodec") is null && Text(f, "protocol") is { } protocol
                && (protocol == "https" || protocol.StartsWith("m3u8", StringComparison.Ordinal)))
            .Select(f => (Format: f, Family: Codecs.Family(Codec(f, "vcodec")), Quality: Quality((int?)Number(f, "width"), (int?)Number(f, "height")),
                Fps: Number(f, "fps"), Hdr: Text(f, "dynamic_range") is { } range && range != "SDR"))
            .Where(f => f.Family is not null && f.Quality is > 0)
            .GroupBy(f => (f.Family, f.Quality, High: f.Fps > DownloadOption.StandardFps))
            .Select(same => same.OrderByDescending(f => Text(f.Format, "protocol") == "https").ThenBy(f => f.Hdr)
                .ThenByDescending(f => f.Fps ?? 0).ThenByDescending(f => Number(f.Format, "tbr") ?? 0).First())
            .Select(f => new DownloadOption(f.Quality!.Value, f.Family!, f.Fps is { } fps ? (int)Math.Round(fps) : null, f.Hdr,
                Size(f.Format) is { } picture ? picture + (sound ?? 0) : null))
            .OrderByDescending(o => o.Quality).ThenBy(o => o.Codec == Codecs.H264 ? 0 : o.Codec == Codecs.Vp9 ? 1 : 2).ThenBy(o => o.HighFps)
            .ToList();
    }

    /// <summary>The shorter side, as in "1080p", also for an upright video.</summary>
    public static int? Quality(int? width, int? height) => width is { } w && height is { } h ? Math.Min(w, h) : height;

    /// <summary>
    /// <c>lang</c> first: otherwise a dubbed audio track can win over the original on codec alone. Then the largest
    /// picture up to the one asked for (<c>res</c> is the shorter side, so an upright video counts like any other), and
    /// H.264, AAC and stereo, which nearly every player takes.
    /// </summary>
    public static string Sort(int maxQuality) => $"lang,res:{maxQuality},vcodec:h264,acodec:aac,channels:2";

    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double? Number(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string? Codec(JsonElement e, string key) => Text(e, key) is { } c && c != "none" ? c : null;

    // a premiere or a stream came out when it started, not when it was uploaded; a day alone is given as its middle,
    // so that it stays that day in every time zone
    private static DateTimeOffset? Published(JsonElement info)
    {
        if ((Number(info, "release_timestamp") ?? Number(info, "timestamp")) is > 0 and var seconds)
            return DateTimeOffset.FromUnixTimeSeconds((long)seconds);
        return DateTime.TryParseExact(Text(info, "release_date") ?? Text(info, "upload_date"), "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)
            ? new DateTimeOffset(day.AddHours(12), TimeSpan.Zero)
            : null;
    }

    private static IEnumerable<JsonElement> Formats(JsonElement info)
        => info.TryGetProperty("formats", out var all) && all.ValueKind == JsonValueKind.Array ? all.EnumerateArray() : [];

    private static List<OfferedFile> Offered(JsonElement info) => Formats(info)
        .Where(f => Text(f, "protocol") == "https" && Text(f, "ext") == "mp4" && Codec(f, "acodec") is null)
        .Select(f => (Format: f, Family: Codecs.Family(Codec(f, "vcodec")), Quality: Quality((int?)Number(f, "width"), (int?)Number(f, "height"))))
        .Where(f => f.Family is not null && f.Quality is > 0)
        .GroupBy(f => (f.Family, f.Quality))
        .Select(same => same.MaxBy(f => Number(f.Format, "tbr") ?? 0))
        .Select(f => new OfferedFile(f.Family!, f.Quality!.Value, (int?)Number(f.Format, "width"), (int?)Number(f.Format, "height"),
            Number(f.Format, "fps"), (int?)Number(f.Format, "tbr"), Size(f.Format)))
        .OrderByDescending(f => f.Quality).ThenBy(f => f.Codec, StringComparer.Ordinal)
        .ToList();

    // the original language before a dub, then the best
    private static OfferedSound? Sound(JsonElement info) => Formats(info)
        .Where(f => Text(f, "protocol") == "https" && Text(f, "ext") == "m4a" && Codec(f, "acodec") is not null)
        .OrderByDescending(f => Number(f, "language_preference") ?? 0).ThenByDescending(f => Number(f, "tbr") ?? 0)
        .Select(f => new OfferedSound((int?)Number(f, "tbr"), (int?)Number(f, "asr"), (int?)Number(f, "audio_channels"), Size(f)))
        .FirstOrDefault();

    private static long? Size(JsonElement format) => (long?)(Number(format, "filesize") ?? Number(format, "filesize_approx"));

    private static Dictionary<string, string> Headers(JsonElement info, JsonElement format)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { info, format })
        {
            if (source.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
                foreach (var p in h.EnumerateObject()) headers[p.Name] = p.Value.ToString();
        }

        return headers;
    }

    /// <summary>
    /// Reads a <c>yt-dlp -J</c> answer made with <see cref="Format"/>. <paramref name="subtitleLanguages"/> are the
    /// ones to offer besides what the video has. Throws <see cref="FormatException"/> with words fit to log.
    /// </summary>
    public static Resolved Parse(JsonElement info, DateTimeOffset now, IReadOnlyList<string>? subtitleLanguages = null)
    {
        var status = Text(info, "live_status");
        if (status == "is_upcoming") throw new FormatException("the stream has not started yet");
        var formats = info.TryGetProperty("requested_formats", out var picked) && picked.ValueKind == JsonValueKind.Array && picked.GetArrayLength() > 0
            ? picked.EnumerateArray().ToList()
            : [info];
        var mp4 = status != "is_live" && formats.Count == 2
            && formats.All(f => Text(f, "protocol") == "https" && Text(f, "ext") is "mp4" or "m4a");
        Rendition Read(JsonElement f)
        {
            if (Text(f, "url") is not { } url || Text(f, "protocol") is not { } protocol
                || !(mp4 || protocol.StartsWith("m3u8", StringComparison.Ordinal)))
                throw new FormatException("YouTube offered no stream that can be played for this video");
            return new Rendition(url, Headers(info, f), Codec(f, "vcodec") ?? Codec(f, "acodec"));
        }

        var video = Read(formats[0]);
        var audio = formats.Count > 1 ? Read(formats[1]) : null;
        var kbps = formats.Sum(f => Number(f, "tbr") ?? 0);
        var expires = Expire().Match(video.Url) is { Success: true } m
            ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            : now.AddHours(1);
        var spoken = (formats.Count > 1 ? Text(formats[1], "language") : null) ?? Text(info, "language");
        var available = formats.Max(f => Number(f, "available_at"));
        var best = Formats(info).Where(f => Codec(f, "vcodec") is not null)
            .Max(f => Quality((int?)Number(f, "width"), (int?)Number(f, "height")));
        return new Resolved(status == "is_live", video, audio,
            (int?)Number(formats[0], "width"), (int?)Number(formats[0], "height"), Number(formats[0], "fps"),
            kbps > 0 ? (long)(kbps * 1000) : 5_000_000, expires, mp4)
        {
            // a live stream's subtitles have no end: Jellyfin cannot offer them
            Subtitles = status == "is_live" ? [] : Youtube.Subtitles.Choose(info, subtitleLanguages ?? [], spoken),
            AvailableAt = available is > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)available.Value) : null,
            BestQuality = best,
            Offered = Offered(info),
            Sound = Sound(info),
            Downloadable = status == "is_live" ? [] : Options(info),
            Processing = status == "post_live",
            Published = Published(info),
            Description = Descriptions.Clean(Text(info, "description")) ?? string.Empty,
        };
    }
}
