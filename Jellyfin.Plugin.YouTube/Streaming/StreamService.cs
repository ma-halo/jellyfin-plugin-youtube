using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary><c>Codecs</c>: the picture formats that need no transcoding (see <see cref="Youtube.Codecs"/>); null = H.264.</summary>
public sealed record StreamSettings(
    int MaxHeight, double ReadAheadSeconds, double ReadAheadSpeed, bool DirectPlay = true, string SubtitleLanguages = "en",
    IReadOnlyList<string>? Codecs = null);

/// <summary>What deciding how to play a video needs of streaming it.</summary>
public interface IStreams
{
    /// <summary>The video's current addresses, usable now.</summary>
    Task<Resolved> ResolveAsync(string videoId, CancellationToken cancellationToken);

    /// <summary>The video as one file, checked to answer now; null when it cannot be streamed that way.</summary>
    Task<VirtualMp4?> TryFileAsync(string videoId, CancellationToken cancellationToken);

    /// <summary>The video as one file where that works, else as HLS.</summary>
    Task<(Resolved Resolved, VirtualMp4? File)> PrepareAsync(string videoId, CancellationToken cancellationToken);
}

/// <summary>
/// What checking a video in advance found. <c>Test</c> is null when there are no files to test; <c>Problem</c> is set
/// when the answer may be different another time.
/// </summary>
public sealed record Inspection(Resolved Resolved, FileTest? Test, string? Problem);

public interface IStreamInspector
{
    /// <summary>What YouTube offers of a video, and whether it can be streamed as one file.</summary>
    Task<Inspection> InspectAsync(string videoId, CancellationToken cancellationToken);
}

public sealed class StreamError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    /// <summary>YouTube answered 403: it will not hand out what it listed.</summary>
    public bool Forbidden { get; init; }

    /// <summary>No connection was made: another proxy may do better.</summary>
    public bool Unreachable { get; init; }
}

/// <summary>What fetching through the administrator's proxies needs.</summary>
public sealed record Routing(ProxyStore Proxies, IProxyCheck Check, Func<ProxyEntry, HttpMessageHandler> Handler);

/// <summary>
/// Serves a video: resolves it with yt-dlp (once for everyone watching, again when the addresses run out), and fetches
/// from YouTube only the parts a player asks for. A recording is one file (<see cref="VirtualMp4"/>); a live stream, and
/// a recording YouTube has no MP4 files for, is HLS.
/// </summary>
public sealed partial class StreamService(
    IYtDlp ytdlp, PlaybackWatcher watcher, Func<StreamSettings> settings, HttpMessageHandler handler, ILogger<StreamService> logger,
    Routing? routing = null) : IStreams, IStreamInspector, IDisposable
{
    private readonly ConcurrentDictionary<string, HttpClient> _proxied = new();   // by proxy address

    private static readonly TimeSpan LongestStart = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);   // a trickle, so no player gives the connection up
    private static readonly TimeSpan Forgotten = TimeSpan.FromHours(6);
    private const int HeadBytes = 262_144, MaxHeadBytes = 16_000_000;
    private readonly FragmentCache _fragments = new(192_000_000);
    private readonly HttpClient _http = new(handler) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly ConcurrentDictionary<string, Slot> _videos = new();
    private readonly ConcurrentDictionary<string, Playback> _playbacks = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Resolution? Current { get; set; }
        public DateTimeOffset UsedAt { get; set; }

        /// <summary>The MP4 files of this video could not be used: ask for HLS from now on.</summary>
        public volatile bool HlsOnly;
    }

    private sealed class Resolution(Resolved resolved, DateTimeOffset goodUntil, string asked)
    {
        /// <summary>The settings it was asked for with.</summary>
        public string Asked { get; } = asked;

        public Resolved Resolved { get; } = resolved;
        public DateTimeOffset GoodUntil { get; } = goodUntil;
        public volatile bool Refused;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<string, MediaPlaylist> Playlists { get; } = [];
        public Dictionary<string, string> Subtitles { get; } = [];
        public VirtualMp4? Layout { get; set; }
    }

    private sealed class Playback(ReadAhead video, ReadAhead audio)
    {
        public ReadAhead Video { get; } = video;
        public ReadAhead Audio { get; } = audio;
        public DateTimeOffset UsedAt { get; set; }
    }

    /// <summary>The video's current addresses; also how a play is checked before Jellyfin is told about it.</summary>
    public async Task<Resolved> ResolveAsync(string videoId, CancellationToken cancellationToken)
        => (await ResolutionAsync(videoId, cancellationToken).ConfigureAwait(false)).Resolved;

    private async Task<Resolution> ResolutionAsync(string videoId, CancellationToken cancellationToken)
    {
        Prune();
        var slot = _videos.GetOrAdd(videoId, _ => new Slot());
        slot.UsedAt = DateTimeOffset.UtcNow;
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var wanted = settings();
            var mp4 = wanted.DirectPlay && !slot.HlsOnly ? Codecs.InMp4(wanted.Codecs ?? [Codecs.H264]) : [];
            var asked = $"{wanted.MaxHeight}/{string.Join(',', mp4)}/{wanted.SubtitleLanguages}";
            if (slot.Current is { Refused: false } current && current.Asked == asked && current.GoodUntil > now && RouteStands(current.Resolved)) return current;
            if (slot.Current is { } old)
            {
                var why = old.Refused ? "stopped working" : !RouteStands(old.Resolved) ? "were asked for through a proxy that is not to be used any more"
                    : old.Asked != asked ? "were asked for with other settings" : "have run out";
                DebugLog.Write("stream", $"{videoId}: the addresses kept {why}: asking again");
            }

            Resolved resolved;
            try
            {
                DebugLog.Write("stream", $"{videoId}: resolving (largest {wanted.MaxHeight}p, MP4 files in [{string.Join(", ", mp4)}], else HLS)");
                resolved = await ytdlp.ResolveAsync(videoId, wanted.MaxHeight, mp4,
                    Youtube.Subtitles.Languages(wanted.SubtitleLanguages), cancellationToken).ConfigureAwait(false);
            }
            catch (ToolError error)
            {
                logger.LogWarning("video {Video} could not be resolved: {Reason}", videoId, error.Message);
                DebugLog.Write("stream", $"{videoId}: could not be resolved: {error.Message}");
                throw new StreamError(502, error.Message);
            }

            if (DebugLog.On) DebugLog.Write("stream", $"{videoId}: resolved: {Describe(resolved)}");
            if (resolved.AvailableAt is { } from && from - DateTimeOffset.UtcNow is { Ticks: > 0 } early)
            {
                var wait = early + TimeSpan.FromMilliseconds(500);
                logger.LogDebug("video {Video}: waiting {Seconds:0.0}s before YouTube answers", videoId, wait.TotalSeconds);
                DebugLog.Write("stream", $"{videoId}: YouTube answers to these addresses in {wait.TotalSeconds:0.0}s: waiting");
                await Task.Delay(wait < LongestStart ? wait : LongestStart, cancellationToken).ConfigureAwait(false);
            }

            // renewed ten minutes before YouTube stops answering; a live stream's often, in case it moved
            var longest = now + (resolved.IsLive ? TimeSpan.FromHours(1) : TimeSpan.FromHours(5));
            var until = resolved.Expires - TimeSpan.FromMinutes(10);
            return slot.Current = new Resolution(resolved, until < longest ? until : longest, asked);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// Whether addresses may still be used the way they were asked for: through a proxy that is still usable, or
    /// directly while no proxy is set up.
    /// </summary>
    private bool RouteStands(Resolved resolved) => routing is null
        || (resolved.ProxyId is { } id ? ProxyStore.Usable(routing.Proxies.Get(id)) : !routing.Proxies.Configured);

    /// <summary>The connection to YouTube for addresses: never a direct one when they came through a proxy.</summary>
    private HttpClient Client(Resolved resolved)
    {
        if (routing is null) return _http;
        if (!RouteStands(resolved)) throw new StreamError(502, "the proxy for this video is no longer to be used") { Unreachable = true };
        if (resolved.ProxyId is not { } id) return _http;
        var proxy = routing.Proxies.Get(id) ?? throw new StreamError(502, "the proxy for this video is gone") { Unreachable = true };
        return _proxied.GetOrAdd(proxy.Url, _ => new HttpClient(routing.Handler(proxy)) { Timeout = TimeSpan.FromSeconds(60) });
    }

    /// <summary>The address list a player starts with. Each call is a new playback, with its own read-ahead.</summary>
    public async Task<string> MasterAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        var r = (await ResolutionAsync(ticket.VideoId, cancellationToken).ConfigureAwait(false)).Resolved;
        var session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return Hls.Master(session, r.Bandwidth, r.Width, r.Height, r.Fps, r.Audio is not null);
    }

    public async Task<string> PlaylistAsync(Ticket ticket, string track, CancellationToken cancellationToken)
    {
        var resolution = await ResolutionAsync(ticket.VideoId, cancellationToken).ConfigureAwait(false);
        return (await PlaylistAsync(resolution, track, reload: resolution.Resolved.IsLive, cancellationToken).ConfigureAwait(false)).Text;
    }

    private async Task<MediaPlaylist> PlaylistAsync(Resolution resolution, string track, bool reload, CancellationToken cancellationToken)
    {
        var rendition = track switch
        {
            Hls.Video => resolution.Resolved.Video,
            Hls.Audio when resolution.Resolved.Audio is { } audio => audio,
            _ => throw new StreamError(404, "no such track"),
        };
        await resolution.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var had = resolution.Playlists.GetValueOrDefault(track);
            if (had is not null && !reload) return had;   // a recording's list never changes
            using var response = await FetchAsync(resolution, rendition.Url, rendition.Headers, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                resolution.Refused = true;
                throw new StreamError(502, $"YouTube answered {(int)response.StatusCode} for the playlist");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            MediaPlaylist playlist;
            try
            {
                playlist = Hls.Rewrite(text, response.RequestMessage?.RequestUri ?? new Uri(rendition.Url), track);
            }
            catch (FormatException exception)
            {
                throw new StreamError(502, exception.Message);
            }

            // a live list moves on while ffmpeg still wants the segments just before: keep their addresses
            if (had is not null && resolution.Resolved.IsLive)
            {
                var kept = playlist.Segments.ToDictionary();
                var oldest = kept.Count > 0 ? kept.Keys.Min() - 100 : 0;
                foreach (var (number, segment) in had.Segments)
                {
                    if (number >= oldest) kept.TryAdd(number, segment);
                }

                playlist = playlist with { Segments = kept };
            }

            return resolution.Playlists[track] = playlist;
        }
        finally
        {
            resolution.Gate.Release();
        }
    }

    /// <summary>
    /// One segment (<paramref name="number"/> null: the initialisation segment), waiting first when the player is far
    /// enough ahead. The caller disposes the response.
    /// </summary>
    public async Task<HttpResponseMessage> SegmentAsync(
        Ticket ticket, string session, string track, long? number, CancellationToken cancellationToken)
    {
        var paced = false;
        for (var attempt = 1; ; attempt++)
        {
            var resolution = await ResolutionAsync(ticket.VideoId, cancellationToken).ConfigureAwait(false);
            var playlist = await PlaylistAsync(resolution, track, reload: false, cancellationToken).ConfigureAwait(false);
            var segment = number is null ? playlist.Init : playlist.Segments.GetValueOrDefault(number.Value);
            if (segment is null && resolution.Resolved.IsLive)
            {
                playlist = await PlaylistAsync(resolution, track, reload: true, cancellationToken).ConfigureAwait(false);
                segment = number is null ? playlist.Init : playlist.Segments.GetValueOrDefault(number.Value);
            }

            if (segment is null) throw new StreamError(404, "no such segment");
            if (!paced && number is not null && !resolution.Resolved.IsLive)
            {
                await PaceAsync(ticket, session, track, number.Value, segment.Start, cancellationToken).ConfigureAwait(false);
                paced = true;
                attempt--;   // the wait may have outlived the addresses: look them up again before fetching
                continue;
            }

            var rendition = track == Hls.Video ? resolution.Resolved.Video : resolution.Resolved.Audio!;
            HttpResponseMessage response;
            try
            {
                response = await FetchAsync(resolution, segment.Url, rendition.Headers, cancellationToken).ConfigureAwait(false);
            }
            catch (StreamError error) when (attempt == 1 && error.Unreachable)
            {
                continue;   // new addresses, through another proxy if that one has failed
            }

            if (response.IsSuccessStatusCode)
            {
                logger.LogDebug("segment {Track}/{Number} of {Video}", track, number, ticket.VideoId);
                return response;
            }

            var status = response.StatusCode;
            response.Dispose();
            // an address YouTube no longer honours: get new ones once
            if (attempt == 1 && Expired(status))
            {
                resolution.Refused = true;
                continue;
            }

            throw new StreamError(502, $"YouTube answered {(int)status} for a segment");
        }
    }

    private Playback PlaybackOf(string key)
    {
        var now = settings();
        var playback = _playbacks.GetOrAdd(key,
            _ => new Playback(new ReadAhead(now.ReadAheadSeconds, now.ReadAheadSpeed), new ReadAhead(now.ReadAheadSeconds, now.ReadAheadSpeed)));
        playback.UsedAt = DateTimeOffset.UtcNow;
        return playback;
    }

    private async Task PaceAsync(Ticket ticket, string session, string track, long number, double start, CancellationToken cancellationToken)
    {
        var playback = PlaybackOf($"{ticket.VideoId}/{ticket.Owner:N}/{session}");
        var pace = track == Hls.Video ? playback.Video : playback.Audio;
        pace.Request(number, start, _clock.Elapsed);
        await WaitAsync(ticket, pace, start, cancellationToken).ConfigureAwait(false);
    }

    private async Task PaceAsync(Ticket ticket, double start, CancellationToken cancellationToken)
    {
        var pace = PlaybackOf($"{ticket.VideoId}/{ticket.Owner:N}/file").Video;
        pace.RequestAt(start, _clock.Elapsed);
        await WaitAsync(ticket, pace, start, cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitAsync(Ticket ticket, ReadAhead pace, double start, CancellationToken cancellationToken)
    {
        var began = _clock.Elapsed;
        while (!pace.MayServe(start, _clock.Elapsed, watcher.IsPaused(ticket.Owner, ticket.VideoId)) && _clock.Elapsed - began < LongestWait)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        if (_clock.Elapsed - began > TimeSpan.FromSeconds(1))
            DebugLog.Write("stream", $"{ticket.VideoId}: held a reader {(_clock.Elapsed - began).TotalSeconds:0.0}s at {start:0}s into the video (read-ahead{(watcher.IsPaused(ticket.Owner, ticket.VideoId) ? ", paused" : string.Empty)})");
    }

    // ── a recording as one file ──────────────────────────────────────────────

    /// <summary>
    /// What a video resolved to, with the layout of its one file when it can be served that way. A video whose MP4
    /// files cannot be used is resolved again as HLS.
    /// </summary>
    public async Task<(Resolved Resolved, VirtualMp4? File)> PrepareAsync(string videoId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var resolution = await ResolutionAsync(videoId, cancellationToken).ConfigureAwait(false);
            if (!resolution.Resolved.Mp4) return (resolution.Resolved, null);
            try
            {
                return (resolution.Resolved, await LayoutAsync(videoId, resolution, cancellationToken).ConfigureAwait(false));
            }
            // when YouTube will not hand out the files after all, its HLS addresses may still work
            catch (StreamError error) when (attempt == 1 && error.Unreachable)
            {
                DebugLog.Write("stream", $"{videoId}: {error.Message}: asking again");
            }
            catch (Exception exception) when (attempt == 1 && exception is FormatException or StreamError { Forbidden: true })
            {
                logger.LogWarning("video {Video} will be served as HLS: {Reason}", videoId, exception.Message);
                DebugLog.Write("stream", $"{videoId}: will be served as HLS: {exception.Message}");
                _videos.GetOrAdd(videoId, _ => new Slot()).HlsOnly = true;
                resolution.Refused = true;
            }
        }
    }

    public async Task<VirtualMp4?> TryFileAsync(string videoId, CancellationToken cancellationToken)
        => (await CheckFileAsync(videoId, cancellationToken).ConfigureAwait(false)).File;

    public async Task<Inspection> InspectAsync(string videoId, CancellationToken cancellationToken)
    {
        // what a play would do; the addresses are kept, so one soon after starts sooner
        var resolved = await ResolveAsync(videoId, cancellationToken).ConfigureAwait(false);
        const string processing = "YouTube is still processing this stream";
        if (resolved.IsLive || !resolved.Mp4) return new Inspection(resolved, null, resolved.Processing ? processing : null);
        var (file, problem, settled) = await CheckFileAsync(videoId, cancellationToken).ConfigureAwait(false);
        var test = new FileTest(Youtube.Codecs.Family(resolved.Video.Codec) ?? string.Empty, resolved.Quality ?? 0, file is not null, problem);
        return new Inspection(resolved, test, resolved.Processing ? processing : settled ? null : problem);
    }

    /// <summary>
    /// The video as one file, when it can be streamed that way now; else why not, and whether that is how it will stay.
    /// </summary>
    private async Task<(VirtualMp4? File, string? Problem, bool Settled)> CheckFileAsync(string videoId, CancellationToken cancellationToken)
    {
        var problem = "a file did not answer";
        // a second time with new addresses, in case the ones kept have stopped working
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var resolution = await ResolutionAsync(videoId, cancellationToken).ConfigureAwait(false);
            if (!resolution.Resolved.Mp4)
            {
                DebugLog.Write("stream", $"{videoId}: check: YouTube offers it only as HLS here, not as MP4 files");
                return (null, "YouTube offers it only as HLS", attempt == 1);
            }

            try
            {
                var layout = await LayoutAsync(videoId, resolution, cancellationToken).ConfigureAwait(false);
                if (await AnswersAsync(resolution, resolution.Resolved.Video, cancellationToken).ConfigureAwait(false)
                    && await AnswersAsync(resolution, resolution.Resolved.Audio!, cancellationToken).ConfigureAwait(false))
                {
                    DebugLog.Write("stream", $"{videoId}: check: both files answer, it can be streamed as one file");
                    return (layout, null, true);
                }

                DebugLog.Write("stream", $"{videoId}: check {attempt}: a file did not answer");
            }
            catch (FormatException exception)
            {
                logger.LogWarning("video {Video} cannot be streamed as one file: {Reason}", videoId, exception.Message);
                DebugLog.Write("stream", $"{videoId}: check: cannot be streamed as one file: {exception.Message}");
                return (null, exception.Message, true);
            }
            catch (StreamError error)
            {
                problem = error.Message;
                logger.LogWarning("video {Video} cannot be streamed as one file: {Reason}", videoId, error.Message);
                DebugLog.Write("stream", $"{videoId}: check {attempt}: {error.Message}");
            }

            resolution.Refused = true;
        }

        return (null, problem, false);
    }

    private async Task<bool> AnswersAsync(Resolution resolution, Rendition rendition, CancellationToken cancellationToken)
    {
        using var response = await FetchAsync(resolution, rendition.Url, rendition.Headers, cancellationToken, (0, 1)).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.PartialContent;
    }

    /// <summary>The layout of the video's one file; 404 when it has none.</summary>
    public async Task<VirtualMp4> FileAsync(string videoId, CancellationToken cancellationToken)
        => (await PrepareAsync(videoId, cancellationToken).ConfigureAwait(false)).File ?? throw new StreamError(404, "this video is not served as a file");

    private async Task<VirtualMp4> LayoutAsync(string videoId, Resolution resolution, CancellationToken cancellationToken)
    {
        await resolution.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (resolution.Layout is { } made) return made;
            var video = await HeadAsync(resolution, resolution.Resolved.Video, cancellationToken).ConfigureAwait(false);
            var audio = await HeadAsync(resolution, resolution.Resolved.Audio!, cancellationToken).ConfigureAwait(false);
            resolution.Layout = VirtualMp4.Build(video, audio);
            DebugLog.Write("stream", $"{videoId}: one file made of the two: {resolution.Layout.Length} bytes in {resolution.Layout.Fragments.Count} fragments");
            return resolution.Layout;
        }
        finally
        {
            resolution.Gate.Release();
        }
    }

    private async Task<Mp4Source> HeadAsync(Resolution resolution, Rendition rendition, CancellationToken cancellationToken)
    {
        long wanted = HeadBytes;
        while (true)
        {
            using var response = await FetchAsync(resolution, rendition.Url, rendition.Headers, cancellationToken, (0, wanted - 1)).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.Length is not { } length)
            {
                resolution.Refused = true;
                throw new StreamError(502, $"YouTube answered {(int)response.StatusCode} for the start of a file")
                {
                    Forbidden = response.StatusCode == HttpStatusCode.Forbidden,
                };
            }

            var head = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (VirtualMp4.Read(head, length, out var needed) is { } source) return source;
            if (needed <= head.Length || needed > MaxHeadBytes) throw new FormatException("the index of a file could not be read");
            wanted = needed;
        }
    }

    /// <summary>
    /// Writes bytes <paramref name="from"/> up to <paramref name="to"/> of the file. <paramref name="paced"/>: the reader
    /// would take it all at once (Jellyfin's ffmpeg), so hold it near the player; a player reading for itself sets its
    /// own pace.
    /// </summary>
    public async Task WriteAsync(Ticket ticket, VirtualMp4 file, long from, long to, Stream output, bool paced, CancellationToken cancellationToken)
    {
        var position = from;
        if (position < file.Header.Length)
        {
            var count = (int)(Math.Min(to, file.Header.Length) - position);
            await output.WriteAsync(file.Header.AsMemory((int)position, count), cancellationToken).ConfigureAwait(false);
            position += count;
        }

        for (var index = file.FragmentAt(position); position < Math.Min(to, file.FragmentsEnd) && index < file.Fragments.Count; index++)
        {
            var fragment = file.Fragments[index];
            if (paced) await PaceAsync(ticket, fragment.Start, cancellationToken).ConfigureAwait(false);
            var data = FragmentAsync(ticket.VideoId, file, index);
            // the one after is fetched while this one is sent
            if (!paced && index + 1 < file.Fragments.Count && file.Fragments[index + 1].Offset < to) _ = FragmentAsync(ticket.VideoId, file, index + 1);
            var bytes = await data.WaitAsync(cancellationToken).ConfigureAwait(false);
            var skip = (int)(position - fragment.Offset);
            var count = (int)Math.Min(fragment.Size - skip, to - position);
            await output.WriteAsync(bytes.AsMemory(skip, count), cancellationToken).ConfigureAwait(false);
            position += count;
        }

        if (position < to)
            await output.WriteAsync(file.Tail.AsMemory((int)(position - file.FragmentsEnd), (int)(to - position)), cancellationToken).ConfigureAwait(false);
    }

    // not tied to one reader's request: others may be waiting for the same download
    private Task<byte[]> FragmentAsync(string videoId, VirtualMp4 file, int index)
        => _fragments.GetAsync((videoId, file.Length, index), file.Fragments[index].Size, () => LoadAsync(videoId, file, index));

    private async Task<byte[]> LoadAsync(string videoId, VirtualMp4 file, int index)
    {
        var wanted = file.Fragments[index];
        for (var attempt = 1; ; attempt++)
        {
            var resolution = await ResolutionAsync(videoId, CancellationToken.None).ConfigureAwait(false);
            if (!resolution.Resolved.Mp4) throw new StreamError(502, "YouTube no longer offers this file");
            var now = await LayoutAsync(videoId, resolution, CancellationToken.None).ConfigureAwait(false);
            if (now.Length != file.Length || now.Fragments[index] != wanted) throw new StreamError(502, "the file changed at YouTube");
            var rendition = wanted.Track == 1 ? resolution.Resolved.Video : resolution.Resolved.Audio!;
            HttpResponseMessage fetched;
            try
            {
                fetched = await FetchAsync(
                    resolution, rendition.Url, rendition.Headers, CancellationToken.None, (wanted.SourceOffset, wanted.SourceOffset + wanted.Size - 1)).ConfigureAwait(false);
            }
            catch (StreamError error) when (attempt == 1 && error.Unreachable)
            {
                continue;
            }

            using var response = fetched;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length != wanted.Size) throw new StreamError(502, "YouTube sent part of a fragment");
                VirtualMp4.Patch(bytes, wanted.Sequence, wanted.Track);
                logger.LogDebug("fragment {Index} ({Start:0}s) of {Video}", index, wanted.Start, videoId);
                return bytes;
            }

            if (attempt == 1 && Expired(response.StatusCode))
            {
                resolution.Refused = true;
                continue;
            }

            throw new StreamError(502, $"YouTube answered {(int)response.StatusCode} for a fragment");
        }
    }

    // ── subtitles ────────────────────────────────────────────────────────────

    /// <summary>One subtitle track as SubRip, fetched from YouTube the first time somebody picks it.</summary>
    public async Task<string> SubtitleAsync(Ticket ticket, string key, CancellationToken cancellationToken)
    {
        var resolution = await ResolutionAsync(ticket.VideoId, cancellationToken).ConfigureAwait(false);
        var track = resolution.Resolved.Subtitles.FirstOrDefault(s => s.Key == key) ?? throw new StreamError(404, "no such subtitles");
        await resolution.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (resolution.Subtitles.TryGetValue(key, out var made)) return made;
            using var response = await FetchAsync(resolution, track.Url, resolution.Resolved.Video.Headers, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("subtitles {Key} of {Video}: YouTube answered {Status}", key, ticket.VideoId, (int)response.StatusCode);
                throw new StreamError(502, $"YouTube answered {(int)response.StatusCode} for the subtitles");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return resolution.Subtitles[key] = Youtube.Subtitles.ToSrt(text, track.Automatic);
            }
            catch (FormatException exception)
            {
                logger.LogWarning("subtitles {Key} of {Video}: {Reason}", key, ticket.VideoId, exception.Message);
                throw new StreamError(502, exception.Message);
            }
        }
        finally
        {
            resolution.Gate.Release();
        }
    }

    private static bool Expired(HttpStatusCode status)
        => status is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized;

    /// <summary>Only YouTube is ever fetched, whatever an answer or a redirect says.</summary>
    public static bool IsYoutubeMedia(Uri url) => url.Scheme == Uri.UriSchemeHttps
        && (url.Host == "youtube.com" || url.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
            || url.Host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase));

    private async Task<HttpResponseMessage> FetchAsync(
        Resolution resolution, string address, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken,
        (long From, long To)? range = null)
    {
        var url = new Uri(address);
        var http = Client(resolution.Resolved);
        try
        {
            for (var hop = 0; hop < 5; hop++)
            {
                if (!IsYoutubeMedia(url)) throw new StreamError(502, "an address that is not YouTube's was refused");
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
                if (range is { } wanted) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(wanted.From, wanted.To);
                var clock = Stopwatch.StartNew();
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (DebugLog.On)
                {
                    // never the address itself: it carries a signature
                    var part = range is { } asked ? $" bytes {asked.From}-{asked.To}" : string.Empty;
                    DebugLog.Write("youtube", $"GET {url.Host}{Itag(url)}{part} → {(int)response.StatusCode} in {clock.ElapsedMilliseconds} ms");
                }

                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } next) return response;
                response.Dispose();
                url = new Uri(url, next);
            }

            throw new StreamError(502, "too many redirects");
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            DebugLog.Write("youtube", $"GET {url.Host}{Itag(url)} failed: {exception.Message}");
            if (routing is not null && resolution.Resolved.ProxyId is { } id && routing.Proxies.Get(id) is { } proxy)
            {
                resolution.Refused = true;
                // it may have been YouTube: the proxy is only marked failed when it fails a check of its own
                if (await routing.Check.ProblemAsync(proxy, cancellationToken).ConfigureAwait(false) is { } problem) routing.Proxies.Fail(id, problem);
            }

            throw new StreamError(502, "YouTube could not be reached") { Unreachable = true };
        }
    }

    /// <summary>YouTube's number for the format an address is of, which says nothing secret.</summary>
    private static string Itag(Uri url)
        => ItagPattern().Match(url.PathAndQuery) is { Success: true } found ? " itag " + found.Groups[1].Value : string.Empty;

    [GeneratedRegex(@"[?&/]itag[=/](\d{1,5})")]
    private static partial Regex ItagPattern();

    private static string Describe(Resolved r)
    {
        static string Track(Rendition t) => $"{t.Codec}{(Uri.TryCreate(t.Url, UriKind.Absolute, out var url) ? Itag(url) : string.Empty)}";
        var kind = r.IsLive ? "live, HLS" : r.Mp4 ? "MP4 files" : "HLS";
        return $"{kind}; picture {r.Width}x{r.Height} {r.Fps:0.#} fps {Track(r.Video)}; sound {(r.Audio is { } audio ? Track(audio) : "in the picture's stream")}; "
            + $"the best YouTube has is {r.BestQuality?.ToString(CultureInfo.InvariantCulture) ?? "?"}p; {r.Subtitles.Count} subtitle track(s); addresses end {r.Expires:u}";
    }

    private void Prune()
    {
        var old = DateTimeOffset.UtcNow - Forgotten;
        foreach (var (key, slot) in _videos)
        {
            if (slot.UsedAt != default && slot.UsedAt < old) _videos.TryRemove(key, out _);
        }

        foreach (var (key, playback) in _playbacks)
        {
            if (playback.UsedAt < old) _playbacks.TryRemove(key, out _);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var client in _proxied.Values) client.Dispose();
    }
}
