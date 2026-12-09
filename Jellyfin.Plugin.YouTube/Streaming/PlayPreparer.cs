using System.Diagnostics;
using System.Globalization;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>How one user wants videos played: the server's settings with the user's own over them.</summary>
public sealed record PlayPreferences(
    int MinQuality, bool PreferDownload, bool AllowDownloads, int MaxHeight, bool DirectPlay, IReadOnlyList<string> Codecs)
{
    /// <summary>What a download may be.</summary>
    public DownloadRules Downloads { get; init; } = DownloadRules.Any;
}

/// <summary>
/// How a video will be played: a download (<c>Local</c>), or from YouTube as one file (<c>File</c>) or, with neither,
/// as HLS. <c>Resolved</c> is null only for a download: one played without asking YouTube, or of a video it no longer
/// answers for.
/// </summary>
public sealed record PlayChoice(Resolved? Resolved, VirtualMp4? File, LocalVideo? Local)
{
    /// <summary>The subtitle tracks to offer: YouTube's answer, or what the video's check noted.</summary>
    public IReadOnlyList<OfferedSubtitle> Subtitles { get; init; }
        = Resolved?.Subtitles.Select(s => new OfferedSubtitle(s.Key, s.Language, s.Label)).ToList() ?? [];
}

public enum PlayState
{
    Checking,
    Downloading,
    Ready,
    Failed,
}

public sealed record PlayStatus(PlayState State, double? Fraction = null, string? Stage = null, string? Message = null);

/// <summary>A video being made ready for one user.</summary>
public sealed class Preparation
{
    internal Preparation()
    {
    }

    public Task<PlayChoice> Result { get; internal set; } = null!;

    public DownloadJob? Download { get; internal set; }

    /// <summary>The kind of the item being played.</summary>
    internal ItemKind Kind { get; init; }

    public DateTimeOffset? EndedAt { get; internal set; }

    internal CancellationTokenSource Stop { get; } = new();

    public PlayStatus Status
    {
        get
        {
            if (Result.IsCompletedSuccessfully) return new PlayStatus(PlayState.Ready);
            if (Result.IsCompleted)
                return new PlayStatus(PlayState.Failed, Message: Result.Exception?.InnerException?.Message ?? "stopped");
            return Download is { } job
                ? new PlayStatus(PlayState.Downloading, job.Fraction, job.Stage)
                : new PlayStatus(PlayState.Checking);
        }
    }
}

/// <summary>
/// Decides, each time a video is about to be played, whether it can be streamed or has to be downloaded first:
/// <list type="bullet">
/// <item>a download on the server is used, whatever its quality (the largest of several), without asking YouTube where
/// the video's check lists its subtitles;</item>
/// <item>live streams are streamed;</item>
/// <item>a recording is streamed when YouTube has it as a file, in a format that needs no transcoding, at the wanted
/// quality (or the best it has), and that file answers;</item>
/// <item>otherwise, or when downloading is preferred, it is downloaded. If that fails, whatever can be streamed is.</item>
/// </list>
/// Where the download settings let no download be as good as wanted, a stream need not be better than what they do
/// let; where they let none at all, it is streamed.
/// </summary>
public sealed class PlayPreparer(
    IStreams streams, Downloader downloader, DownloadStore downloads, Func<Guid, PlayPreferences> preferences, ILogger<PlayPreparer> logger,
    Action<string, Resolved, bool>? learned = null,   // what a play found out: the video, YouTube's answer, whether it streamed as one file
    Action<ItemId, Video>? downloaded = null,   // a video that was downloaded because a user wanted to play it
    Func<string, VideoCheck?>? known = null)   // what is noted of a video already
{
    // the player asks how it went, then Jellyfin asks for the source: both get the one answer
    private static readonly TimeSpan Remembered = TimeSpan.FromSeconds(15);
    private readonly Dictionary<(Guid User, string Video), Preparation> _preparing = [];

    /// <summary>
    /// The preparation under way, or just ended, for this user and video, else a new one. With
    /// <paramref name="again"/> (the user pressed play) one that failed or was given up is not handed out again.
    /// </summary>
    public Preparation Start(Guid user, Video video, bool again = false, ItemKind kind = ItemKind.Recording)
    {
        lock (_preparing)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (key, old) in _preparing.Where(p => p.Value.EndedAt is { } ended && now - ended >= Remembered).ToList()) _preparing.Remove(key);
            if (_preparing.TryGetValue((user, video.Id), out var kept)
                && !Outdated(kept, video.Id)
                && !(again && (kept.Stop.IsCancellationRequested || kept.Result is { IsCompleted: true, IsCompletedSuccessfully: false })))
            {
                DebugLog.Write("play", $"{video.Id}: {DebugLog.User(user)} asks again: the preparation {(kept.EndedAt is null ? "under way" : "just ended")} answers");
                return kept;
            }

            DebugLog.Write("play", $"{video.Id}: {DebugLog.User(user)} wants to play '{video.Title}'");

            var preparation = _preparing[(user, video.Id)] = new Preparation { Kind = kind };
            preparation.Result = RunAsync(user, video, preparation);
            return preparation;
        }
    }

    // decided before a download came or went: not what would be decided now
    private bool Outdated(Preparation preparation, string videoId)
    {
        if (!preparation.Result.IsCompletedSuccessfully) return false;
        var here = downloads.Find(videoId, 0);
        var used = preparation.Result.Result.Local;
        return (here?.Quality, here?.Size) != (used?.Quality, used?.Size);
    }

    public Preparation? Find(Guid user, string videoId)
    {
        lock (_preparing) return _preparing.GetValueOrDefault((user, videoId));
    }

    /// <summary>
    /// The user no longer wants to wait. A download others wait for carries on. The preparation is remembered as given
    /// up: a request of the player's that is still on its way must not start the download again.
    /// </summary>
    public void Cancel(Guid user, string videoId)
    {
        DebugLog.Write("play", $"{videoId}: {DebugLog.User(user)} no longer wants to wait");
        Find(user, videoId)?.Stop.Cancel();
    }

    private async Task<PlayChoice> RunAsync(Guid user, Video video, Preparation preparation)
    {
        await Task.Yield();   // not while the lock is held
        var clock = Stopwatch.StartNew();
        try
        {
            var choice = await DecideAsync(user, video, preparation, preparation.Stop.Token).ConfigureAwait(false);
            if (choice.Local is { } local) downloads.Touch(local.VideoId);
            if (choice.Resolved is { IsLive: false, Processing: false } found) learned?.Invoke(video.Id, found, choice.File is not null);
            var how = choice.Local is { } file ? $"the download ({file.Quality}p {file.Codec})" : choice.File is not null ? "streamed as one file" : "streamed as HLS";
            DebugLog.Write("play", $"{video.Id}: ready after {clock.Elapsed.TotalSeconds:0.0}s: {how}");
            return choice;
        }
        catch (Exception exception)
        {
            DebugLog.Write("play", $"{video.Id}: not played after {clock.Elapsed.TotalSeconds:0.0}s: {(exception is OperationCanceledException ? "given up" : exception.Message)}");
            throw;
        }
        finally
        {
            preparation.EndedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task<PlayChoice> DecideAsync(Guid user, Video video, Preparation preparation, CancellationToken cancellationToken)
    {
        var wanted = preferences(user);
        DebugLog.Write("play", $"{video.Id}: {DebugLog.User(user)}'s settings: at least {wanted.MinQuality}p, largest {wanted.MaxHeight}p, "
            + $"no transcoding for [{string.Join(", ", wanted.Codecs)}], downloads allowed={wanted.AllowDownloads}, preferred={wanted.PreferDownload}, without repackaging={wanted.DirectPlay}");
        // what is on the server comes before anything from YouTube
        if (downloads.Find(video.Id, 0) is { } copy)
        {
            DebugLog.Write("play", $"{video.Id}: a download of {copy.Quality}p is here: using it");
            if (known?.Invoke(video.Id) is { Subtitles: { } subtitles }) return new PlayChoice(null, null, copy) { Subtitles = subtitles };
            try
            {
                // asked for the list of subtitles only
                return new PlayChoice(await streams.ResolveAsync(video.Id, cancellationToken).ConfigureAwait(false), null, copy);
            }
            catch (StreamError)
            {
                // gone from YouTube, or YouTube cannot be asked: the copy plays without them
                return new PlayChoice(null, null, copy);
            }
        }

        var resolved = await streams.ResolveAsync(video.Id, cancellationToken).ConfigureAwait(false);
        if (resolved.IsLive)
        {
            DebugLog.Write("play", $"{video.Id}: live, so streamed");
            return await StreamAsync(video.Id, cancellationToken).ConfigureAwait(false);
        }

        // no better than YouTube has it
        var quality = resolved.BestQuality is { } best ? Math.Min(wanted.MinQuality, best) : wanted.MinQuality;
        DebugLog.Write("play", $"{video.Id}: looking for {quality}p (wanted {wanted.MinQuality}p, YouTube has up to {resolved.BestQuality?.ToString(CultureInfo.InvariantCulture) ?? "?"}p)");
        if (!wanted.AllowDownloads)
        {
            DebugLog.Write("play", $"{video.Id}: downloading is not allowed, so streamed however it can be");
            return await StreamAsync(video.Id, cancellationToken).ConfigureAwait(false);
        }

        // what a download would give, as far as the settings let it: nothing has to be better than that
        var take = wanted.Downloads.Pick(resolved.Downloadable, quality, wanted.Codecs);
        var enough = take is null ? quality : Math.Min(quality, take.Quality);
        if (!wanted.PreferDownload)
        {
            // repackaging switched off by the administrator: streamed as it always was
            if (!wanted.DirectPlay)
            {
                DebugLog.Write("play", $"{video.Id}: \"without repackaging\" is off, so streamed as HLS");
                return await StreamAsync(video.Id, cancellationToken).ConfigureAwait(false);
            }

            if (await streams.TryFileAsync(video.Id, cancellationToken).ConfigureAwait(false) is { } file)
            {
                // asked again: checking may have fetched new addresses
                var current = await streams.ResolveAsync(video.Id, cancellationToken).ConfigureAwait(false);
                if (current.Quality is not { } streamed || streamed >= enough)
                {
                    DebugLog.Write("play", $"{video.Id}: the stream is {current.Quality?.ToString(CultureInfo.InvariantCulture) ?? "?"}p, good enough");
                    return new PlayChoice(current, file, null);
                }

                logger.LogInformation("video {Video} streams at {Streamed}p, {Wanted}p is wanted: downloading", video.Id, streamed, quality);
                DebugLog.Write("play", $"{video.Id}: streams only at {streamed}p, {quality}p is wanted: downloading");
            }
            else
            {
                logger.LogInformation("video {Video} cannot be streamed without transcoding: downloading", video.Id);
                DebugLog.Write("play", $"{video.Id}: cannot be streamed without transcoding: downloading");
            }
        }

        if (take is null && resolved.Downloadable.Count > 0)
        {
            DebugLog.Write("play", $"{video.Id}: the download settings allow none of what YouTube offers, so streamed");
            return await StreamAsync(video.Id, cancellationToken).ConfigureAwait(false);
        }

        if (wanted.PreferDownload) DebugLog.Write("play", $"{video.Id}: downloading is preferred");
        var job = downloader.Join(video.Id, video.Title, new DownloadWish(enough, wanted.Downloads, wanted.Codecs, Offered: resolved.Downloadable), user);
        preparation.Download = job;
        try
        {
            var made = await job.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
            downloaded?.Invoke(new ItemId(preparation.Kind, user, video.Id), video);
            return new PlayChoice(resolved, null, made);
        }
        catch (OperationCanceledException)
        {
            downloader.Leave(job, user);
            throw;
        }
        catch (ToolError error)
        {
            DebugLog.Write("play", $"{video.Id}: the download failed ({error.Message}): trying to stream");
            try
            {
                return await StreamAsync(video.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (StreamError)
            {
                throw new StreamError(502, error.Message);
            }
        }
    }

    private async Task<PlayChoice> StreamAsync(string videoId, CancellationToken cancellationToken)
    {
        var (resolved, file) = await streams.PrepareAsync(videoId, cancellationToken).ConfigureAwait(false);
        return new PlayChoice(resolved, file, null);
    }
}
