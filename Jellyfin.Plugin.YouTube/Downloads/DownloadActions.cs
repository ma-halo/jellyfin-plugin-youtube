using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Downloads;

/// <summary>Why a request about a download is turned down: the status and the words for whoever asked.</summary>
public sealed record Refused(int Status, string Detail);

/// <summary>
/// What the Videos tab and the download button on a video's page share: the qualities a video can be downloaded as, and
/// the choice of one of them.
/// </summary>
public sealed class DownloadActions(VideoIndex index, CheckStore checks, VideoChecker checker, Downloader downloader)
{
    public const string SwitchedOff = "downloading is switched off on the Downloads tab";

    /// <summary>
    /// The list to pick from, under these settings. It comes from the video's media info: YouTube is asked only when
    /// that does not say. What was noted before still serves when YouTube cannot be asked now.
    /// </summary>
    public async Task<(object? List, Refused? Refused)> OptionsAsync(Video video, PlayPreferences wanted, CancellationToken cancellationToken)
    {
        var problem = await checker.CheckNowAsync(video, cancellationToken).ConfigureAwait(false);
        if (checks.Get(video.Id) is not { Downloads: { } all } check)
            return (null, new Refused(502, problem ?? "what this video can be downloaded as is not known"));

        var rules = wanted.Downloads;
        var here = index.Download(video.Id).Files;
        var automatic = rules.Pick(all, index.Wanted(video.Id, wanted), wanted.Codecs);
        object Row(DownloadOption o) => new
        {
            o.Quality,
            o.Codec,
            o.Fps,
            o.HighFps,
            o.Hdr,
            o.Size,
            Downloaded = index.Has(video.Id, o),
            // one file for each quality: another of the same quality takes its place
            Replaces = index.Has(video.Id, o) ? null : here.Where(f => f.Quality == o.Quality)
                .Select(f => new { Codec = Codecs.Family(f.Codec), f.Fps }).FirstOrDefault(),
            Transcodes = !wanted.Codecs.Contains(o.Codec),
        };

        return (new
        {
            Options = rules.Listed(all).Select(Row),
            Hidden = all.Count(o => !rules.Allows(o)),
            Automatic = automatic is null ? null : Row(automatic),
            check.At,
        }, null);
    }

    /// <summary>The file picked from the list; null and why not when it is not one. Only what the list offered can be asked for.</summary>
    public Refused? Pick(string videoId, DownloadRules rules, int? quality, string? codec, bool highFps, out DownloadOption? picked)
    {
        picked = checks.Get(videoId)?.Downloads?.FirstOrDefault(o => o.Quality == quality && o.Codec == codec && o.HighFps == highFps);
        if (picked is null) return new Refused(422, "that is not one of the formats of this video: open the list again");
        return rules.Allows(picked) ? null : new Refused(409, "the download settings do not allow that format");
    }

    /// <summary>How a video's download stands, for the button on its page. <c>CanChoose</c>: whether it may list the qualities.</summary>
    public object State(Video video, bool canChoose)
    {
        var download = index.Download(video.Id);
        var allowed = index.DownloadsAllowed;
        return new
        {
            State = download.State.ToString().ToLowerInvariant(),
            video.Title,
            download.Quality,
            download.Stage,
            download.Fraction,
            // also beside what is already here: the download of another quality that failed
            Error = download.Error ?? (download.State == Downloading.Yes ? downloader.Failure(video.Id) : null),
            Size = download.Files.Sum(f => f.Size),
            Files = download.Files.Select(f => new { f.Quality, Codec = Codecs.Family(f.Codec), f.Size, f.Fps }),
            CanDownload = allowed && download.State is Downloading.No or Downloading.Failed,
            CanChoose = canChoose,
            Reason = allowed ? null : SwitchedOff,
        };
    }
}
