using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// A user who has a video listed, and why: they follow its creator, or a search of theirs turned it up. With neither,
/// it is only in their history.
/// </summary>
public sealed record Holder(Guid User, bool Follows, bool Searched);

public sealed record Listed(Video Video, string? Creator, IReadOnlyList<Holder> Holders);

public enum Checked
{
    /// <summary>Not checked, and not going to be in advance.</summary>
    No,

    Waiting,
    Yes,
    Retrying,
    Failed,
    Live,
}

/// <summary><c>Words</c> is how it can be expected to play with the server's settings.</summary>
public sealed record CheckState(Checked State, string Words, DateTimeOffset? At);

public enum Downloading
{
    No,
    Running,
    Yes,
    Failed,
}

public sealed record DownloadState(
    Downloading State, IReadOnlyList<LocalVideo> Files, int? Quality = null, string? Stage = null, double? Fraction = null, string? Error = null);

/// <summary>
/// Every video the plugin lists for somebody, as the administrator sees it: who has it, what its check found, and
/// whether it is downloaded.
/// </summary>
public sealed class VideoIndex(
    UserStore users, CreatorFeeds feeds, SearchStore searches, CheckStore checks, DownloadStore downloads, Downloader downloader,
    Func<PlayPreferences> server, Func<CheckSettings> settings, HistoryStore? history = null)
{
    /// <summary>The videos in these users' folders, newest first.</summary>
    public IReadOnlyList<Listed> All(IReadOnlySet<Guid> existing)
    {
        var limit = settings().VideosPerCreator;
        var videos = new Dictionary<string, (Video Video, string? Creator)>(StringComparer.Ordinal);
        var holders = new Dictionary<string, Dictionary<Guid, Holder>>(StringComparer.Ordinal);
        void Add(Video video, string? creator, Guid user, bool follows, bool searched)
        {
            videos.TryAdd(video.Id, (video, creator));
            if (!holders.TryGetValue(video.Id, out var of)) holders[video.Id] = of = [];
            var had = of.GetValueOrDefault(user) ?? new Holder(user, false, false);
            of[user] = had with { Follows = had.Follows || follows, Searched = had.Searched || searched };
        }

        // followed creators first: their listing says more about a video than a search result does
        var holding = users.Global.Enabled.Count > 0 ? existing : users.All().Keys.Where(existing.Contains);
        foreach (var user in holding)
        {
            foreach (var creator in users.Followed(user))
            {
                if (feeds.Peek(creator.ChannelId) is not { } feed) continue;
                foreach (var video in (settings().LiveNow ? feed.Live : []).Concat(feed.Recordings.Take(limit))) Add(video, creator.Title, user, follows: true, searched: false);
            }
        }

        foreach (var user in searches.Owners().Where(existing.Contains))
        {
            foreach (var video in searches.Get(user).Videos) Add(video, video.Channel, user, follows: false, searched: true);
        }

        foreach (var user in history?.Owners().Where(existing.Contains) ?? [])
        {
            foreach (var kept in history!.Get(user).All.Where(k => k.Video.IsRecording))
                Add(kept.Video, kept.Video.Channel, user, follows: false, searched: false);
        }

        return videos.Values
            .Select(v => new Listed(v.Video, v.Creator, holders[v.Video.Id].Values.ToList()))
            .OrderByDescending(v => v.Video.IsLive).ThenByDescending(v => v.Video.Published ?? DateTimeOffset.MinValue)
            .ThenBy(v => v.Video.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public CheckState Check(Listed listed)
    {
        if (listed.Video.IsLive) return new CheckState(Checked.Live, "Live streams are not checked", null);
        var check = checks.Get(listed.Video.Id);
        if (check is null)
        {
            if (!listed.Holders.Any(h => h.Follows))
            {
                return new CheckState(Checked.No, listed.Holders.Any(h => h.Searched)
                    ? "Search results are checked when played"
                    : "Videos only in a history are checked when played", null);
            }
            return settings().Enabled
                ? new CheckState(Checked.Waiting, "Waiting to be checked", null)
                : new CheckState(Checked.No, "Checking in advance is switched off", null);
        }

        var words = PlayForecast.For(check, server(), _ => null).Words;
        var state = check.RetryAt is not null ? Checked.Retrying : check.Files is null ? Checked.Failed : Checked.Yes;
        return new CheckState(state, words, check.At);
    }

    public DownloadState Download(string videoId)
    {
        var files = downloads.All().Where(d => d.VideoId == videoId).OrderByDescending(d => d.Quality).ToList();
        if (downloader.Running.Where(j => j.VideoId == videoId).MaxBy(j => j.Quality) is { } job)
            return new DownloadState(Downloading.Running, files, job.Quality, job.Stage, job.Fraction);
        if (files.Count > 0) return new DownloadState(Downloading.Yes, files, files[0].Quality);
        return downloader.Failure(videoId) is { } error
            ? new DownloadState(Downloading.Failed, files, Error: error)
            : new DownloadState(Downloading.No, files);
    }

    /// <summary>Downloads a listed recording as the server's settings say, whether or not anybody waits for it.</summary>
    public DownloadJob Fetch(Listed listed) => Fetch(listed.Video, server());

    /// <summary>
    /// Downloads a recording as these settings ask for, whether or not anybody waits for it. <paramref name="by"/> is
    /// the user who asked, if one did.
    /// </summary>
    public DownloadJob Fetch(Video video, PlayPreferences wanted, Guid by = default)
        => downloader.Keep(video.Id, video.Title, new DownloadWish(Wanted(video.Id, wanted), wanted.Downloads, wanted.Codecs), by);

    /// <summary>The quality downloads ask of a video where nobody picked: the preferred one, no better than it has.</summary>
    public int Wanted(string videoId, PlayPreferences wanted)
        => checks.Get(videoId)?.BestQuality is { } best ? Math.Min(wanted.Downloads.PreferredQuality, best) : wanted.Downloads.PreferredQuality;

    /// <summary>Downloads exactly the file somebody picked.</summary>
    public DownloadJob Fetch(Video video, DownloadOption picked, PlayPreferences wanted, Guid by = default)
        => downloader.Keep(video.Id, video.Title, new DownloadWish(picked.Quality, wanted.Downloads, wanted.Codecs, picked), by);

    /// <summary>
    /// Whether this quality, format and kind of frame rate of a video is on the server. A copy whose frame rate was not
    /// noted counts for either.
    /// </summary>
    public bool Has(string videoId, DownloadOption option)
        => downloads.All().Any(d => d.VideoId == videoId && d.Quality == option.Quality && Codecs.Family(d.Codec) == option.Codec
            && (d.Fps is not { } fps || fps > DownloadOption.StandardFps == option.HighFps));

    public bool DownloadsAllowed => server().AllowDownloads;
}
