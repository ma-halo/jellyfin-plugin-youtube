using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

public enum Playing
{
    /// <summary>Not known: it is decided when somebody presses play.</summary>
    Unknown,

    /// <summary>From YouTube as it is.</summary>
    Streams,

    /// <summary>From YouTube as HLS, which Jellyfin repackages or transcodes.</summary>
    Repackaged,

    /// <summary>It is downloaded first.</summary>
    Download,

    /// <summary>From a download that is already here.</summary>
    Downloaded,
}

/// <summary><c>Picture</c>: the file that would be streamed, or the best YouTube offers when none would do.</summary>
public sealed record Expected(Playing How, string Words, OfferedFile? Picture = null);

/// <summary>
/// How <see cref="PlayPreparer"/> can be expected to play a recording for someone, from what a check found and their
/// settings. Nothing is asked of YouTube; the real decision is made again at play time.
/// </summary>
public static class PlayForecast
{
    private static string Name(string codec) => codec switch { Codecs.H264 => "H.264", Codecs.Av1 => "AV1", Codecs.Vp9 => "VP9", _ => codec };

    public static Expected For(VideoCheck? check, PlayPreferences wanted, Func<int, LocalVideo?> download)
    {
        var quality = check?.BestQuality is { } best ? Math.Min(wanted.MinQuality, best) : wanted.MinQuality;
        if (download(quality) is { } local)
            return new Expected(Playing.Downloaded, $"Downloaded: plays from this server ({local.Quality}p)");
        if (check?.Files is not { } files)
        {
            if (check?.Problem is not { } why) return new Expected(Playing.Unknown, "Not checked yet: decided when you press play");
            return new Expected(Playing.Unknown, check.RetryAt is null ? $"Could not be checked: {why}" : $"Not checked yet, will be tried again: {why}");
        }

        // what a download would give, as far as the settings let it
        var take = check.Downloads is { } all ? wanted.Downloads.Pick(all, quality, wanted.Codecs) : null;
        var barred = take is null && check.Downloads is { Count: > 0 };
        if (take is not null) quality = Math.Min(quality, take.Quality);
        if (download(quality) is { } smaller)
            return new Expected(Playing.Downloaded, $"Downloaded: plays from this server ({smaller.Quality}p)");

        var codecs = Codecs.InMp4(wanted.Codecs);
        var usable = check.Sound is null ? [] : files.Where(f => codecs.Contains(f.Codec)).ToList();
        // as yt-dlp picks: the largest up to the limit, else the smallest above it; H.264 where two are alike
        var pick = usable.Where(f => f.Quality <= wanted.MaxHeight).OrderByDescending(f => f.Quality).ThenBy(f => f.Codec == Codecs.H264 ? 0 : 1).FirstOrDefault()
            ?? usable.OrderBy(f => f.Quality).ThenBy(f => f.Codec == Codecs.H264 ? 0 : 1).FirstOrDefault();
        var shown = pick ?? files.OrderByDescending(f => f.Quality).FirstOrDefault();
        var tested = pick is not null && check.Test is { } test && test.Codec == pick.Codec && test.Quality == pick.Quality ? test : null;

        if (!wanted.AllowDownloads || barred)
        {
            var why = wanted.AllowDownloads ? "the download settings allow none of its formats" : "downloading is off";
            return pick is not null && wanted.DirectPlay && tested?.Works != false
                ? new Expected(Playing.Streams, $"Can be streamed: {pick.Quality}p {Name(pick.Codec)} ({why})", pick)
                : new Expected(Playing.Repackaged, $"Streamed as HLS, repackaged by Jellyfin ({why})", shown);
        }

        if (wanted.PreferDownload) return new Expected(Playing.Download, "Downloads before playing: downloading is preferred", shown);
        if (!wanted.DirectPlay) return new Expected(Playing.Repackaged, "Streamed as HLS, repackaged by Jellyfin", shown);
        if (pick is null)
        {
            var formats = codecs.Count > 0 ? string.Join(" or ", codecs.Select(Name)) : "a format that can be streamed";
            return new Expected(Playing.Download, $"Needs download: YouTube has no MP4 file in {formats}", shown);
        }

        if (pick.Quality < quality)
            return new Expected(Playing.Download, $"Needs download: streams only at {pick.Quality}p, {quality}p is wanted", pick);
        if (tested is { Works: false })
        {
            return check.RetryAt is null
                ? new Expected(Playing.Download, $"Needs download: the stream failed its check ({tested.Problem})", pick)
                : new Expected(Playing.Unknown, $"The stream failed its check, will be tried again: {tested.Problem}", pick);
        }

        return new Expected(Playing.Streams, $"Can be streamed: {pick.Quality}p {Name(pick.Codec)}{(tested is null ? " (not tested)" : string.Empty)}", pick);
    }
}
