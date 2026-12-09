using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Downloads;

/// <summary>
/// What somebody wants of a video: <c>Quality</c>, of what <c>Rules</c> let, preferring the formats in <c>Playable</c>.
/// <c>Picked</c> is the one they chose themselves. <c>Offered</c> is what YouTube has, when the asker just heard it.
/// </summary>
public sealed record DownloadWish(
    int Quality, DownloadRules Rules, IReadOnlyList<string> Playable, DownloadOption? Picked = null, IReadOnlyList<DownloadOption>? Offered = null);

/// <summary>One download under way, shared by everyone waiting for it.</summary>
public sealed class DownloadJob
{
    private readonly Lock _noting = new();
    private double? _fraction;
    private string _stage = "waiting";

    internal DownloadJob(string videoId, string title, int quality, DownloadOption? picked)
    {
        Picked = picked;
        VideoId = videoId;
        Title = title;
        Quality = quality;
    }

    public string VideoId { get; }

    public string Title { get; }

    /// <summary>The quality asked for.</summary>
    public int Quality { get; }

    /// <summary>What somebody picked; null where the settings choose.</summary>
    public DownloadOption? Picked { get; }

    public Task<LocalVideo> Result { get; internal set; } = null!;

    /// <summary>From 0 to 1; null while the size is not known.</summary>
    public double? Fraction
    {
        get { lock (_noting) return _fraction; }
    }

    /// <summary>"waiting", "downloading" or "finishing".</summary>
    public string Stage
    {
        get { lock (_noting) return _stage; }
    }

    internal CancellationTokenSource Stop { get; } = new();

    /// <summary>The last tenth the debug log told of.</summary>
    internal int Told { get; set; } = -1;

    internal HashSet<Guid> WantedBy { get; } = [];

    /// <summary>The largest the settings let it be.</summary>
    internal long? MaxBytes { get; set; }

    /// <summary>Why it was stopped, when the plugin stopped it itself.</summary>
    internal string? Refusal { get; set; }

    internal void Note(DownloadStep step)
    {
        lock (_noting)
        {
            // never backwards: the total grows when the sound's size becomes known
            if (step.Total is > 0 and var total) _fraction = Math.Max(_fraction ?? 0, Math.Min(1.0, (double)step.Bytes / total));
            _stage = _fraction >= 1.0 ? "finishing" : "downloading";
        }
    }
}

/// <summary>Downloads videos, one run for everyone who wants the same one. A download nobody wants any more is stopped.</summary>
public sealed class Downloader(
    IYtDlp ytdlp, DownloadStore store, ILogger<Downloader> logger, Func<string, long?>? freeSpace = null,
    // what YouTube has of a video, from what is stored where it can be
    Func<string, CancellationToken, Task<IReadOnlyList<DownloadOption>>>? offered = null) : IDisposable
{
    /// <summary>Who waits for a download the plugin makes by itself (see <see cref="AutoDownloads"/>).</summary>
    public static readonly Guid Automatic = new("a0706d4c-5b1e-4f0e-9d3a-7c2b1e8f4a60");

    private const long Spare = 1_000_000_000;   // never filled: Jellyfin's database may live on the same disk
    private readonly Dictionary<string, DownloadJob> _jobs = [];
    private readonly ConcurrentDictionary<string, string> _failures = new(StringComparer.Ordinal);   // since the server started

    /// <summary>Why the last download of a video failed; null when none did, or another was started since.</summary>
    public string? Failure(string videoId) => _failures.GetValueOrDefault(videoId);

    /// <summary>
    /// A download nobody has to wait for: it runs to its end unless <see cref="Stop"/> is called. <paramref name="by"/>
    /// is the user who asked for it, who may then <see cref="Leave"/> it; none (an administrator's) is left only by
    /// stopping it.
    /// </summary>
    public DownloadJob Keep(string videoId, string title, DownloadWish wish, Guid by = default)
    {
        var job = Join(videoId, title, wish, by);   // no player ever leaves under the empty id
        _ = job.Result.ContinueWith(
            static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return job;
    }

    public IReadOnlyList<DownloadJob> Running
    {
        get { lock (_jobs) return _jobs.Values.ToList(); }
    }

    /// <summary>
    /// Starts downloading, or joins the download of this video that is at least as good. Where somebody picked a file,
    /// only a download of that very one is joined.
    /// </summary>
    public DownloadJob Join(string videoId, string title, DownloadWish wish, Guid user)
    {
        lock (_jobs)
        {
            var picked = wish.Picked;
            var quality = picked?.Quality ?? wish.Quality;
            var key = $"{videoId}/{quality}/{picked?.Codec}/{picked?.HighFps}";
            var job = _jobs.Values.Where(j => j.VideoId == videoId && !j.Stop.IsCancellationRequested
                && (picked is null ? j.Quality >= quality : j.Picked == picked)).MaxBy(j => j.Quality);
            if (job is null)
            {
                job = _jobs[key] = new DownloadJob(videoId, title, quality, picked) { MaxBytes = wish.Rules.MaxBytes };
                _failures.TryRemove(videoId, out _);
                DebugLog.Write("download", $"{videoId}: new download, {(picked is null ? $"about {quality}p" : $"{Words(picked)} as picked")}, asked by {(user == Guid.Empty ? "an administrator" : user == Automatic ? "the automatic downloads" : DebugLog.User(user))}");
                job.Result = RunAsync(key, job, wish);
            }

            else
            {
                DebugLog.Write("download", $"{videoId}: {DebugLog.User(user)} joins the download under way");
            }

            job.WantedBy.Add(user);
            return job;
        }
    }

    private static string Words(DownloadOption option)
        => $"{option.Quality}p {option.Codec} {option.Fps}fps{(option.Hdr ? " HDR" : string.Empty)}";

    private async Task<DownloadOption> ChooseAsync(DownloadJob job, DownloadWish wish)
    {
        if (wish.Picked is { } picked) return picked;
        var all = wish.Offered is { Count: > 0 } known ? known
            : offered is null ? [] : await offered(job.VideoId, job.Stop.Token).ConfigureAwait(false);
        var take = wish.Rules.Pick(all, wish.Quality, wish.Playable)
            ?? throw new ToolError(all.Count == 0 ? "YouTube offers no file of this video that can be downloaded"
                : "the download settings allow none of the formats YouTube offers of this video");
        DebugLog.Write("download", $"{job.VideoId}: taking {Words(take)}");
        return take;
    }

    /// <summary>One of those waiting no longer wants it.</summary>
    public void Leave(DownloadJob job, Guid user)
    {
        lock (_jobs)
        {
            if (!job.WantedBy.Remove(user)) return;
            DebugLog.Write("download", $"{job.VideoId}: {DebugLog.User(user)} left, {job.WantedBy.Count} still waiting{(job.WantedBy.Count == 0 && !job.Result.IsCompleted ? ": stopping it" : string.Empty)}");
            if (job.WantedBy.Count == 0 && !job.Result.IsCompleted) job.Stop.Cancel();
        }
    }

    /// <summary>Stops every download of a video, whoever waits for it.</summary>
    public void Stop(string videoId)
    {
        _failures.TryRemove(videoId, out _);
        lock (_jobs)
        {
            foreach (var job in _jobs.Values.Where(j => j.VideoId == videoId)) job.Stop.Cancel();
        }
    }

    /// <summary>Stops every download of a video and waits, not for ever, until they have ended.</summary>
    public async Task StopAsync(string videoId, CancellationToken cancellationToken)
    {
        var ending = Running.Where(j => j.VideoId == videoId).Select(j => (Task)j.Result).ToList();
        Stop(videoId);
        // WhenAny: that they end in an error is the point
        await Task.WhenAny(Task.WhenAll(ending), Task.Delay(TimeSpan.FromSeconds(5), cancellationToken)).ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "cleaning up must not hide the download's own error")]
    private async Task<LocalVideo> RunAsync(string key, DownloadJob job, DownloadWish wish)
    {
        await Task.Yield();   // not while the lock is held
        string? folder = null;
        try
        {
            if (store.Problem() is { } problem) throw new ToolError(problem);
            var free = Free();
            DebugLog.Write("download", $"{job.VideoId}: {(free is { } bytes ? $"{bytes / 1_000_000} MB free" : "free space unknown")}");
            if (free < Spare) throw new ToolError("there is not enough free disk space to download videos");
            var take = await ChooseAsync(job, wish).ConfigureAwait(false);
            var clock = Stopwatch.StartNew();
            folder = store.NewTemporary();
            var request = new DownloadRequest(job.VideoId, take.Quality, take.Codec, take.HighFps, take.Hdr, folder);
            var file = await ytdlp.DownloadAsync(request, step => Check(job, step), job.Stop.Token).ConfigureAwait(false);
            var local = store.Add(job.VideoId, job.Title, ResolveParser.Quality(file.Width, file.Height) ?? take.Quality, file.Codec, file.File, file.Fps ?? take.Fps);
            logger.LogInformation("downloaded video {Video} ({Quality}p, {Size} bytes)", local.VideoId, local.Quality, local.Size);
            DebugLog.Write("download", $"{local.VideoId}: stored {local.Quality}p {local.Codec}, {local.Size} bytes, after {clock.Elapsed.TotalSeconds:0.0}s");
            return local;
        }
        catch (OperationCanceledException)
        {
            DebugLog.Write("download", $"{job.VideoId}: stopped{(job.Refusal is { } reason ? ": " + reason : string.Empty)}");
            if (job.Refusal is { } refused) _failures[job.VideoId] = refused;
            throw job.Refusal is { } why ? new ToolError(why) : new ToolError("the download was stopped");
        }
        catch (ToolError error)
        {
            logger.LogWarning("video {Video} could not be downloaded: {Reason}", job.VideoId, error.Message);
            DebugLog.Write("download", $"{job.VideoId}: failed: {error.Message}");
            _failures[job.VideoId] = error.Message;
            throw;
        }
        catch (IOException error)
        {
            logger.LogWarning(error, "video {Video} could not be stored", job.VideoId);
            DebugLog.Write("download", $"{job.VideoId}: could not be stored: {error.Message}");
            _failures[job.VideoId] = "the downloaded video could not be stored: " + error.Message;
            throw new ToolError(_failures[job.VideoId]);
        }
        finally
        {
            lock (_jobs)
            {
                if (_jobs.GetValueOrDefault(key) == job) _jobs.Remove(key);
            }

            try
            {
                if (folder is not null && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "a partial download could not be removed");
            }
        }
    }

    private void Check(DownloadJob job, DownloadStep step)
    {
        if (step.Total > job.MaxBytes)
        {
            job.Refusal = $"this video is {step.Total / 1_000_000} MB: more than the download settings allow ({job.MaxBytes / 1_000_000} MB)";
            job.Stop.Cancel();
            return;
        }

        // putting picture and sound together needs the space a second time
        if (step.Total is { } total && Free() is { } free && free + step.Bytes < 2 * total + Spare)
        {
            job.Refusal = $"there is not enough free disk space for this video ({total / 1_000_000} MB)";
            job.Stop.Cancel();
            return;
        }

        job.Note(step);
        if (job.Fraction is { } fraction && (int)(fraction * 10) is var tenth && tenth > job.Told)
        {
            job.Told = tenth;
            DebugLog.Write("download", $"{job.VideoId}: {tenth * 10}% ({step.Bytes} of {step.Total} bytes)");
        }
    }

    private long? Free()
    {
        if (freeSpace is not null) return freeSpace(store.Folder);
        try
        {
            Directory.CreateDirectory(store.Folder);
            return new DriveInfo(store.Folder).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;   // unknown: the download is tried
        }
    }

    public void Dispose()
    {
        lock (_jobs)
        {
            foreach (var job in _jobs.Values) job.Stop.Cancel();
        }
    }
}
