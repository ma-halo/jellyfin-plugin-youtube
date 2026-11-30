using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Downloads;

/// <summary>One download under way, shared by everyone waiting for it.</summary>
public sealed class DownloadJob
{
    private readonly Lock _noting = new();
    private double? _fraction;
    private string _stage = "waiting";

    internal DownloadJob(string videoId, string title, int quality)
    {
        VideoId = videoId;
        Title = title;
        Quality = quality;
    }

    public string VideoId { get; }

    public string Title { get; }

    /// <summary>The quality asked for.</summary>
    public int Quality { get; }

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
public sealed class Downloader(IYtDlp ytdlp, DownloadStore store, ILogger<Downloader> logger, Func<string, long?>? freeSpace = null) : IDisposable
{
    private const long Spare = 1_000_000_000;   // never filled: Jellyfin's database may live on the same disk
    private readonly Dictionary<string, DownloadJob> _jobs = [];
    private readonly ConcurrentDictionary<string, string> _failures = new(StringComparer.Ordinal);   // since the server started

    /// <summary>Why the last download of a video failed; null when none did, or another was started since.</summary>
    public string? Failure(string videoId) => _failures.GetValueOrDefault(videoId);

    /// <summary>A download nobody has to wait for: it runs to its end unless <see cref="Stop"/> is called.</summary>
    public DownloadJob Keep(string videoId, string title, int quality, int maxHeight, IReadOnlyList<string> codecs)
    {
        var job = Join(videoId, title, quality, maxHeight, codecs, Guid.Empty);   // no player ever leaves under this id
        _ = job.Result.ContinueWith(
            static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return job;
    }

    public IReadOnlyList<DownloadJob> Running
    {
        get { lock (_jobs) return _jobs.Values.ToList(); }
    }

    /// <summary>Starts downloading, or joins the download of this video that is at least as good.</summary>
    public DownloadJob Join(string videoId, string title, int quality, int maxHeight, IReadOnlyList<string> codecs, Guid user)
    {
        lock (_jobs)
        {
            var key = videoId + "/" + quality;
            var job = _jobs.Values.Where(j => j.VideoId == videoId && j.Quality >= quality && !j.Stop.IsCancellationRequested).MaxBy(j => j.Quality);
            if (job is null)
            {
                job = _jobs[key] = new DownloadJob(videoId, title, quality);
                _failures.TryRemove(videoId, out _);
                DebugLog.Write("download", $"{videoId}: new download, at least {quality}p, up to {Math.Max(maxHeight, quality)}p, preferring [{string.Join(", ", codecs)}], asked by {(user == Guid.Empty ? "an administrator" : DebugLog.User(user))}");
                job.Result = RunAsync(key, job, new DownloadRequest(videoId, quality, Math.Max(maxHeight, quality), codecs, string.Empty));
            }

            else
            {
                DebugLog.Write("download", $"{videoId}: {DebugLog.User(user)} joins the download under way");
            }

            job.WantedBy.Add(user);
            return job;
        }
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

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "cleaning up must not hide the download's own error")]
    private async Task<LocalVideo> RunAsync(string key, DownloadJob job, DownloadRequest request)
    {
        await Task.Yield();   // not while the lock is held
        string? folder = null;
        try
        {
            var free = Free();
            DebugLog.Write("download", $"{job.VideoId}: {(free is { } bytes ? $"{bytes / 1_000_000} MB free" : "free space unknown")}");
            if (free < Spare) throw new ToolError("there is not enough free disk space to download videos");
            var clock = Stopwatch.StartNew();
            folder = store.NewTemporary();
            var file = await ytdlp.DownloadAsync(request with { Folder = folder }, step => Check(job, step), job.Stop.Token).ConfigureAwait(false);
            var local = store.Add(job.VideoId, job.Title, ResolveParser.Quality(file.Width, file.Height) ?? job.Quality, file.Codec, file.File);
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
