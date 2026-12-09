using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Downloads;

/// <summary>
/// <c>Count</c>: how many of a channel for everyone's newest videos are downloaded where the channel names no number of
/// its own. <c>Followed</c>: whether the channels users follow themselves are downloaded too, <c>FollowedCount</c> of
/// the newest videos of each. What they are downloaded as is in the server's download rules: the preferred quality (no
/// larger than the largest allowed), the formats and the frame rate.
/// </summary>
public sealed record AutoDownloadSettings(bool Allowed, int Count, int VideosPerCreator, bool Followed = false, int FollowedCount = 0);

/// <summary>How a channel's automatic downloads stand: how many it is to have, how many are here, and what is in the way.</summary>
public sealed record ChannelDownloads(int Wanted, int Here, string? Problem);

/// <summary>
/// Keeps the newest videos of the channels for everyone, and where that is set of the channels users follow, downloaded,
/// one download at a time. A video with a copy of any quality is left as it is. What drops out of a channel's newest is from then on a download like any other.
/// </summary>
public sealed class AutoDownloads(
    UserStore users, CreatorFeeds feeds, DownloadStore downloads, Downloader downloader, Func<AutoDownloadSettings> settings,
    Func<PlayPreferences> server, Func<bool> ready, ILogger<AutoDownloads> logger, Func<DateTimeOffset>? clock = null,
    Func<IReadOnlySet<Guid>>? audience = null)   // the accounts whose followed channels count: those the plugin lets in
{
    private static readonly TimeSpan[] Waits = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];
    private static readonly TimeSpan BotRest = TimeSpan.FromMinutes(30), Rest = TimeSpan.FromHours(1);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _noting = new();
    private readonly Dictionary<string, (int Times, DateTimeOffset RetryAt, string Problem)> _failed = new(StringComparer.Ordinal);
    private DateTimeOffset _restUntil;   // with _restReason, under the lock
    private string? _restReason;

    /// <summary>The recordings of one channel that are to be here.</summary>
    private IEnumerable<Video> Newest(GlobalCreator channel)
    {
        var current = settings();
        if (!current.Allowed || channel.Disabled) return [];
        // no more than the folder lists
        var count = Math.Clamp(channel.Download ?? current.Count, 0, current.VideosPerCreator);
        return feeds.Peek(channel.ChannelId)?.Recordings.Take(count) ?? [];
    }

    /// <summary>
    /// The newest of the channels users follow themselves. A channel for everyone has its own number, so it is not
    /// among them.
    /// </summary>
    private IEnumerable<Video> NewestFollowed()
    {
        var current = settings();
        if (!current.Allowed || !current.Followed) return [];
        var count = Math.Clamp(current.FollowedCount, 0, current.VideosPerCreator);
        var everyone = users.Global.Enabled.Select(c => c.ChannelId).ToHashSet(StringComparer.Ordinal);
        return users.ChannelIds(audience?.Invoke()).Where(id => !everyone.Contains(id))
            .SelectMany(id => feeds.Peek(id)?.Recordings.Take(count) ?? []);
    }

    private List<Video> Wanted() => users.Global.All().SelectMany(Newest).Concat(NewestFollowed()).DistinctBy(v => v.Id).ToList();

    private HashSet<string> Here() => downloads.All().Select(d => d.VideoId).ToHashSet(StringComparer.Ordinal);

    /// <summary>What is to be downloaded now, newest first.</summary>
    public IReadOnlyList<Video> Pending()
    {
        var now = _clock();
        lock (_noting)
        {
            if (!ready() || _restUntil > now) return [];
        }

        var wanted = Wanted();
        if (wanted.Count == 0) return [];
        var here = Here();
        var running = downloader.Running.Select(j => j.VideoId).ToHashSet(StringComparer.Ordinal);
        lock (_noting)
        {
            return wanted.Where(v => !here.Contains(v.Id) && !running.Contains(v.Id) && !(_failed.TryGetValue(v.Id, out var f) && f.RetryAt > now))
                .OrderByDescending(v => v.Published ?? DateTimeOffset.MinValue).ToList();
        }
    }

    public ChannelDownloads Of(GlobalCreator channel)
    {
        var wanted = Newest(channel).ToList();
        var here = Here();
        var missing = wanted.Where(v => !here.Contains(v.Id)).ToList();
        lock (_noting)
        {
            var problem = missing.Count == 0 ? null
                : _restUntil > _clock() && _restReason is { } reason ? reason
                : missing.Select(v => _failed.TryGetValue(v.Id, out var f) ? f.Problem : null).FirstOrDefault(p => p is not null);
            return new ChannelDownloads(wanted.Count, wanted.Count - missing.Count, problem);
        }
    }

    /// <summary>Downloads what is missing. Run as a scheduled task; stopping it rests it for a while.</summary>
    public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal);
        while (!cancellationToken.IsCancellationRequested)
        {
            // asked anew each time: the settings or a channel may have changed meanwhile
            var due = Pending().Where(v => !tried.Contains(v.Id)).ToList();
            if (due.Count == 0) break;
            if (downloads.Problem() is { } unwritable)
            {
                Pause(Rest, unwritable);
                break;
            }

            var video = due[0];
            tried.Add(video.Id);
            var wanted = server();
            var quality = wanted.Downloads.PreferredQuality;
            DebugLog.Write("download", $"{video.Id}: downloading '{video.Title}' by itself, preferring {quality}p up to {wanted.Downloads.MaxQuality}p ({due.Count - 1} more to go)");
            var job = downloader.Join(video.Id, video.Title, new DownloadWish(quality, wanted.Downloads, wanted.Codecs), Downloader.Automatic);
            try
            {
                await job.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_noting) _failed.Remove(video.Id);
            }
            catch (OperationCanceledException)
            {
                downloader.Leave(job, Downloader.Automatic);
                Pause(Rest, null);
                throw;
            }
            catch (ToolError error) when (Failover.Stops(error.Message))
            {
                // not the video's fault, and asking for more would make it worse
                logger.LogWarning("automatic downloads rest for {Minutes} minutes: {Reason}", (int)BotRest.TotalMinutes, error.Message);
                Pause(BotRest, error.Message);
                break;
            }
            catch (ToolError error)
            {
                lock (_noting)
                {
                    var times = (_failed.TryGetValue(video.Id, out var before) ? before.Times : 0) + 1;
                    _failed[video.Id] = (times, _clock() + Waits[Math.Min(times, Waits.Length) - 1], error.Message);
                }
            }

            progress.Report(100.0 * tried.Count / (tried.Count + due.Count - 1));
        }

        progress.Report(100);
    }

    private void Pause(TimeSpan time, string? reason)
    {
        lock (_noting) (_restUntil, _restReason) = (_clock() + time, reason);
    }

    /// <summary>
    /// Removes what nobody has watched for this long, except what is to be here: that would only be downloaded again.
    /// Nothing is removed while the channels for everyone cannot be read.
    /// </summary>
    public int RemoveUnwatched(TimeSpan unwatched)
    {
        if (users.Global.Damaged) return 0;
        var wanted = Wanted().Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        return downloads.Prune(unwatched, wanted.Contains);
    }
}
