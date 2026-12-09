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
/// <c>Codecs</c> are the formats let, the preferred one first. <c>PreferredFps</c> says which kind of frame rate is
/// taken where there are both: up to <see cref="DownloadOption.StandardFps"/>, or above it.
/// </summary>
public sealed record DownloadRules(int MaxQuality, int PreferredFps, long? MaxBytes, IReadOnlyList<string> Codecs)
{
    public static readonly DownloadRules Any = new(8640, DownloadOption.StandardFps, null, [Youtube.Codecs.H264, Youtube.Codecs.Vp9, Youtube.Codecs.Av1]);

    /// <summary>
    /// Smaller pictures are left out; 0 leaves none out. Set for the download button on a video's page only. It never
    /// leaves out the largest quality let.
    /// </summary>
    public int MinQuality { get; init; }

    /// <summary>The quality asked for where nobody picked one: automatic downloads, and the download button's automatic choice.</summary>
    public int PreferredQuality { get; init; } = 720;

    /// <summary>An unknown size passes here: the download is stopped when it turns out too large.</summary>
    public bool Allows(DownloadOption option)
        => Codecs.Contains(option.Codec) && option.Quality <= MaxQuality && option.Quality >= Math.Min(MinQuality, MaxQuality)
            && !TooLarge(option.Size);

    public bool TooLarge(long? bytes) => bytes > MaxBytes;

    /// <summary>
    /// The one for a viewer who wants <paramref name="wanted"/>; null when nothing offered is let. First the quality:
    /// that one, else the next larger, else the largest below. A format the players show as it is
    /// (<paramref name="playable"/>) comes before one that would be transcoded, then plain before HDR, then the formats
    /// in the order of <see cref="Codecs"/>, and last the preferred frame rate: a format that has only the other rate at
    /// that quality is taken at it.
    /// </summary>
    public DownloadOption? Pick(IEnumerable<DownloadOption> offered, int wanted, IReadOnlyList<string> playable)
    {
        var quality = Math.Min(wanted, MaxQuality);
        return offered.Where(Allows)
            .OrderBy(o => o.Quality < quality)
            .ThenBy(o => o.Quality >= quality && !playable.Contains(o.Codec))
            .ThenBy(o => Math.Abs(o.Quality - quality))
            .ThenBy(o => !playable.Contains(o.Codec))
            .ThenBy(o => o.Hdr)
            .ThenBy(Rank)
            .ThenBy(OtherRate)
            .FirstOrDefault();
    }

    /// <summary>What is let, for a list to pick from: the largest first, and of one quality the preferred first.</summary>
    public IEnumerable<DownloadOption> Listed(IEnumerable<DownloadOption> offered)
        => offered.Where(Allows).OrderByDescending(o => o.Quality).ThenBy(Rank).ThenBy(OtherRate);

    private int Rank(DownloadOption option) => Codecs.TakeWhile(c => c != option.Codec).Count();

    private bool OtherRate(DownloadOption option) => option.HighFps != PreferredFps > DownloadOption.StandardFps;
}
