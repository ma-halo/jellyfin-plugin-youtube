using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Library;

public sealed record CheckSettings(bool Enabled, TimeSpan Between, int VideosPerCreator, bool LiveNow = true);

/// <summary>
/// Finds out in advance, for every recording in a followed creator's folder, whether it can be streamed or has to be
/// downloaded: one video at a time with a pause between, newest first, and each only once. A video somebody opens the
/// Media Info of is checked at once (<see cref="CheckNowAsync"/>). When YouTube starts asking whether this is a bot,
/// or no proxy can be used, it rests.
/// </summary>
public sealed class VideoChecker(
    CheckStore checks, IStreamInspector streams, UserStore users, CreatorFeeds feeds, Func<CheckSettings> settings, Func<bool> ready,
    ILogger<VideoChecker> logger, Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(30);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, Task<Looked>> _looking = new(StringComparer.Ordinal);   // one question per video at a time
    private DateTimeOffset _restUntil;   // with _restReason, under the lock of _looking
    private string _restReason = string.Empty;

    /// <summary>How one look went: why nothing was learnt, and whether that stops further looks for a while.</summary>
    private sealed record Looked(string? Problem, bool Stopped = false);

    /// <summary>The videos still to be checked, in the order they will be.</summary>
    public IReadOnlyList<Video> Due()
    {
        var limit = settings().VideosPerCreator;
        var now = _clock();
        return users.All().Values.SelectMany(u => u.Creators).Select(c => c.ChannelId).Distinct()
            .SelectMany(channel => feeds.Peek(channel)?.Recordings.Take(limit) ?? [])
            .DistinctBy(v => v.Id)
            .Where(v => checks.Get(v.Id) is not { } check || check.RetryAt <= now || check.NeedsSubtitles || check.NeedsDescription)
            .OrderByDescending(v => v.Published ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Checks a video because somebody wants to see what is known of it (its media info, or what it can be downloaded
    /// as), whether or not checking in advance is on. Nothing is asked when that is known already, or while checking
    /// rests. Null when it is known now, else why not.
    /// </summary>
    public async Task<string?> CheckNowAsync(Video video, CancellationToken cancellationToken)
    {
        if (video.IsLive || checks.Get(video.Id) is { Files: not null, Subtitles: not null, Description: not null } known && known.KnowsDownloads(_clock())) return null;
        if (!ready()) return "yt-dlp is not installed yet";
        Task<Looked>? look;
        lock (_looking)
        {
            if (!_looking.TryGetValue(video.Id, out look))
            {
                if (_restUntil > _clock()) return _restReason;
                DebugLog.Write("check", $"{video.Id}: checking '{video.Title}' now: somebody asked about it");
                // not the asker's to cancel: others may be waiting for the same answer
                look = Look(video, CancellationToken.None);
            }
        }

        return (await look.WaitAsync(cancellationToken).ConfigureAwait(false)).Problem;
    }

    /// <summary>Checks the next video, if there is one to check; how long to wait before the one after.</summary>
    public async Task<TimeSpan> StepAsync(CancellationToken cancellationToken)
    {
        var wanted = settings();
        if (!wanted.Enabled || !ready()) return Idle;
        TimeSpan resting;
        lock (_looking) resting = _restUntil - _clock();
        if (resting > TimeSpan.Zero) return resting;
        var due = Due();
        if (due.Count == 0) return Idle;
        var video = due[0];
        DebugLog.Write("check", $"{video.Id}: checking '{video.Title}' ({due.Count - 1} more to go)");
        Task<Looked> look;
        lock (_looking) look = _looking.GetValueOrDefault(video.Id) ?? Look(video, cancellationToken);
        return (await look.WaitAsync(cancellationToken).ConfigureAwait(false)).Stopped ? Rest : wanted.Between;
    }

    // call with the lock of _looking held
    private Task<Looked> Look(Video video, CancellationToken cancellationToken) => _looking[video.Id] = AskAsync(video, cancellationToken);

    private async Task<Looked> AskAsync(Video video, CancellationToken cancellationToken)
    {
        await Task.Yield();   // not while the lock is held
        try
        {
            var found = await streams.InspectAsync(video.Id, cancellationToken).ConfigureAwait(false);
            if (found.Resolved.IsLive)
            {
                // the listing is behind: it will drop out of the recordings, or be asked about again later
                checks.Failed(video.Id, "it is live", _clock());
                return new Looked("it is live");
            }

            var check = checks.Learn(video.Id, found.Resolved, found.Test, _clock(), found.Problem);
            DebugLog.Write("check", $"{video.Id}: {(check.Problem is { } why ? $"not settled: {why}" : "stored")} (best {check.BestQuality}p, "
                + $"{check.Files?.Count ?? 0} MP4 picture file(s), test: {(check.Test is null ? "none" : check.Test.Works ? "passed" : "failed")})");
            return new Looked(null);
        }
        catch (StreamError error) when (Failover.Stops(error.Message))
        {
            // not the video's fault, and asking for more would make it worse
            logger.LogWarning("checking videos rests for {Minutes} minutes: {Reason}", (int)Rest.TotalMinutes, error.Message);
            DebugLog.Write("check", $"resting for {Rest.TotalMinutes:0} minutes: {error.Message}");
            lock (_looking) (_restUntil, _restReason) = (_clock() + Rest, error.Message);
            return new Looked(error.Message, Stopped: true);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var check = checks.Failed(video.Id, exception.Message, _clock());
            DebugLog.Write("check", $"{video.Id}: {exception.Message}; {(check.RetryAt is { } again ? $"tried again after {again:u}" : "not tried again")}");
            return new Looked(exception.Message);
        }
        finally
        {
            lock (_looking) _looking.Remove(video.Id);
        }
    }

    /// <summary>
    /// Checks what is waiting, one video after another with the pause the settings ask for, until nothing waits or
    /// checking rests. Run as a scheduled task.
    /// </summary>
    public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // no more than wait now: whatever arrives meanwhile is for the next run
        var most = settings().Enabled && ready() ? Due().Count : 0;
        for (var done = 1; done <= most; done++)
        {
            var wait = await StepAsync(cancellationToken).ConfigureAwait(false);
            progress.Report(100.0 * done / most);
            bool resting;
            lock (_looking) resting = _restUntil > _clock();
            if (resting || done == most || !settings().Enabled || !ready() || Due().Count == 0) break;
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }
}
