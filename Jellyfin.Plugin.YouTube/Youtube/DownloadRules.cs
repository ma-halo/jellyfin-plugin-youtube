using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// One picture that can be downloaded: its quality (the shorter side), format and frame rate. <c>Size</c> is of the
/// whole download, sound included, and null where YouTube does not say.
/// </summary>
public sealed record DownloadOption(int Quality, string Codec, int? Fps, bool Hdr, long? Size)
{
    /// <summary>
    /// YouTube's frame rates come in two kinds: up to 30 (24, 25, 30), and 48 to 60. A quality and format has at most
    /// one file of each.
    /// </summary>
    public const int StandardFps = 30;

    [JsonIgnore]
    public bool HighFps => Fps > StandardFps;
}

/// <summary>
/// What the administrator lets a download be, and which of what is let is taken when nobody picks.
/// <c>MaxFps</c> up to <see cref="DownloadOption.StandardFps"/> leaves the higher frame rates out.
/// </summary>
public sealed record DownloadRules(int MaxQuality, int MaxFps, long? MaxBytes, IReadOnlyList<string> Codecs)
{
    public static readonly DownloadRules Any = new(8640, 60, null, [Youtube.Codecs.H264, Youtube.Codecs.Vp9, Youtube.Codecs.Av1]);

    /// <summary>An unknown size passes here: the download is stopped when it turns out too large.</summary>
    public bool Allows(DownloadOption option)
        => Codecs.Contains(option.Codec) && option.Quality <= MaxQuality && (MaxFps > DownloadOption.StandardFps || !option.HighFps)
            && !TooLarge(option.Size);

    public bool TooLarge(long? bytes) => bytes > MaxBytes;

    /// <summary>
    /// The one for a viewer who wants <paramref name="wanted"/>; null when nothing offered is let. First the quality:
    /// that one, else the next larger, else the largest below. A format the players show as it is
    /// (<paramref name="playable"/>) comes before one that would be transcoded, then up to 30 frames before more, plain
    /// before HDR, and H.264 before VP9 before AV1.
    /// </summary>
    public DownloadOption? Pick(IEnumerable<DownloadOption> offered, int wanted, IReadOnlyList<string> playable)
    {
        var quality = Math.Min(wanted, MaxQuality);
        return offered.Where(Allows)
            .OrderBy(o => o.Quality < quality)
            .ThenBy(o => o.Quality >= quality && !playable.Contains(o.Codec))
            .ThenBy(o => Math.Abs(o.Quality - quality))
            .ThenBy(o => !playable.Contains(o.Codec))
            .ThenBy(o => o.HighFps)
            .ThenBy(o => o.Hdr)
            .ThenBy(o => o.Codec == Youtube.Codecs.H264 ? 0 : o.Codec == Youtube.Codecs.Vp9 ? 1 : 2)
            .FirstOrDefault();
    }
}
