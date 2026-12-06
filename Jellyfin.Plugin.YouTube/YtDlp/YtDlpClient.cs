using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.YtDlp;

/// <summary>What the rest of the plugin asks yt-dlp.</summary>
public interface IYtDlp
{
    /// <summary>The newest <paramref name="limit"/> entries of a creator's tab, nothing resolved.</summary>
    Task<Listing> ListAsync(string tabUrl, int limit, CancellationToken cancellationToken);

    /// <summary>The videos and live streams YouTube finds for a query, in its order, nothing resolved.</summary>
    Task<IReadOnlyList<Video>> SearchAsync(string query, int count, CancellationToken cancellationToken);

    /// <summary>The channels YouTube finds for some words, in its order.</summary>
    Task<IReadOnlyList<ChannelHit>> SearchChannelsAsync(string query, int count, CancellationToken cancellationToken);

    /// <summary>The first <paramref name="limit"/> videos of a playlist, in its order, nothing resolved.</summary>
    Task<Playlist> PlaylistAsync(string playlistId, int limit, CancellationToken cancellationToken);

    /// <summary>What there is to know of one video to list it; null when it cannot be played (a stream still to come).</summary>
    Task<Video?> VideoAsync(string videoId, CancellationToken cancellationToken);

    /// <summary>
    /// Fresh stream addresses for one video: its two MP4 files when it has them in one of <paramref name="mp4Codecs"/>,
    /// else HLS.
    /// </summary>
    Task<Resolved> ResolveAsync(
        string videoId, int maxHeight, IReadOnlyList<string> mp4Codecs, IReadOnlyList<string> subtitleLanguages, CancellationToken cancellationToken);

    /// <summary>Downloads one video as an MP4 file into <paramref name="request"/>'s folder.</summary>
    Task<Downloaded> DownloadAsync(DownloadRequest request, Action<DownloadStep> progress, CancellationToken cancellationToken);

    /// <summary>Whether YouTube accepts a cookie set as a signed-in account, and notes the answer on it.</summary>
    Task<CookieTest> TestCookieAsync(string cookieId, CancellationToken cancellationToken);
}

/// <summary><c>Conclusive</c> false: something else got in the way, and the cookies are not judged.</summary>
public sealed record CookieTest(bool Works, bool Conclusive, string Message);

/// <summary>The one file to download: what was picked of what YouTube offers.</summary>
public sealed record DownloadRequest(string VideoId, int Quality, string Codec, bool HighFps, bool Hdr, string Folder);

/// <summary>
/// Runs the yt-dlp program, through the administrator's proxies and signed in with their cookies
/// (<see cref="Failover"/> picks which). Proxy addresses and cookies are handed over in private files, so neither shows
/// in the system's list of processes.
/// </summary>
public sealed class YtDlpClient(
    Tools tools, IApplicationPaths paths, ILogger<YtDlpClient> logger, Failover failover, CookieStore cookies, IMediaEncoder? encoder = null)
    : IYtDlp, IDisposable
{
    // someone waiting to watch does not queue behind the background checks
    private readonly SemaphoreSlim _listing = new(2, 2);
    private readonly SemaphoreSlim _resolving = new(3, 3);
    private readonly SemaphoreSlim _searching = new(2, 2);
    private readonly SemaphoreSlim _downloading = new(2, 2);
    private const int LoggedErrorLines = 60;
    private int _runs;   // numbers the runs in the debug log

    public async Task<Listing> ListAsync(string tabUrl, int limit, CancellationToken cancellationToken)
    {
        var (json, _) = await JsonAsync(_listing,
            ["-J", "--flat-playlist", "--playlist-end", limit.ToString(CultureInfo.InvariantCulture), "--extractor-args", "youtubetab:approximate_date"],
            tabUrl, TimeSpan.FromMinutes(3), cancellationToken).ConfigureAwait(false);
        return ListingParser.Parse(json);
    }

    public async Task<IReadOnlyList<Video>> SearchAsync(string query, int count, CancellationToken cancellationToken)
    {
        var (json, _) = await JsonAsync(_searching,
            ["-J", "--flat-playlist", "--extractor-args", "youtubetab:approximate_date"],
            YoutubeAddress.Search(query, count), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        // upcoming streams cannot be played yet
        return ListingParser.Parse(json).Videos.Where(v => v.IsLive || v.IsRecording).ToList();
    }

    public async Task<IReadOnlyList<ChannelHit>> SearchChannelsAsync(string query, int count, CancellationToken cancellationToken)
    {
        var (json, _) = await JsonAsync(_searching,
            ["-J", "--flat-playlist", "--playlist-end", count.ToString(CultureInfo.InvariantCulture)],
            YoutubeAddress.ChannelSearch(query), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return ListingParser.Channels(json);
    }

    public async Task<Playlist> PlaylistAsync(string playlistId, int limit, CancellationToken cancellationToken)
    {
        var (json, _) = await JsonAsync(_searching,
            ["-J", "--flat-playlist", "--playlist-end", limit.ToString(CultureInfo.InvariantCulture), "--extractor-args", "youtubetab:approximate_date"],
            YoutubeAddress.Playlist(playlistId), TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        return ListingParser.PlaylistOf(json);
    }

    public async Task<Video?> VideoAsync(string videoId, CancellationToken cancellationToken)
    {
        // errors stay errors: a bot check has to reach the failover, not come back as a video of which nothing is known
        var (json, _) = await JsonAsync(_searching, ["-J", "--no-playlist", "--skip-download"],
            YoutubeAddress.Watch(videoId), TimeSpan.FromSeconds(45), cancellationToken).ConfigureAwait(false);
        return ListingParser.Single(json);
    }

    public async Task<Resolved> ResolveAsync(
        string videoId, int maxHeight, IReadOnlyList<string> mp4Codecs, IReadOnlyList<string> subtitleLanguages, CancellationToken cancellationToken)
    {
        var (json, route) = await JsonAsync(_resolving,
            ["-J", "--no-playlist", "--skip-download", "-f", ResolveParser.Format(mp4Codecs), "-S", ResolveParser.Sort(maxHeight)],
            YoutubeAddress.Watch(videoId), TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        try
        {
            // the addresses only answer to whoever asked for them: the video is fetched through the same proxy
            return ResolveParser.Parse(json, DateTimeOffset.UtcNow, subtitleLanguages) with { ProxyId = route.Proxy?.Id };
        }
        catch (FormatException exception)
        {
            throw new ToolError(exception.Message);
        }
    }

    public async Task<Downloaded> DownloadAsync(DownloadRequest request, Action<DownloadStep> progress, CancellationToken cancellationToken)
    {
        var output = new DownloadOutput();
        List<string> arguments =
        [
            "--no-playlist", "-f", ResolveParser.DownloadFormat(request.Codec, request.HighFps, request.Hdr), "-S", ResolveParser.DownloadSort(request.Quality),
            "--merge-output-format", "mp4", "--remux-video", "mp4", "--retries", "5", "--fragment-retries", "10", "-N", "4",
            "-o", Path.Combine(request.Folder, "video.%(ext)s"), .. DownloadOutput.Arguments,
        ];
        // Jellyfin's own ffmpeg puts picture and sound together
        if (encoder?.EncoderPath is { Length: > 0 } ffmpeg) arguments.AddRange(["--ffmpeg-location", ffmpeg]);
        await RunAsync(_downloading, arguments, YoutubeAddress.Watch(request.VideoId), TimeSpan.FromHours(6), cancellationToken, () =>
        {
            var attempt = output = new DownloadOutput();   // another route starts over
            return line =>
            {
                if (attempt.Read(line) is { } step) progress(step);
            };
        }).ConfigureAwait(false);
        return output.File is { } file && File.Exists(file.File) ? file : throw new ToolError("yt-dlp finished without a file");
    }

    public async Task<CookieTest> TestCookieAsync(string cookieId, CancellationToken cancellationToken)
    {
        var entry = cookies.Get(cookieId) ?? throw new Refusal(404, "no such cookie set");
        if (!entry.Info.SignedIn || entry.Info.Expires <= DateTimeOffset.UtcNow)
        {
            const string none = "there is no current YouTube sign-in in these cookies: export them again while signed in";
            cookies.Fail(cookieId, none);
            return new CookieTest(false, true, none);
        }

        Route route;
        ProcessResult result;
        try
        {
            route = new Route(failover.Pick().Proxy, entry);
            // the subscriptions page answers signed-in accounts only
            result = await OnceAsync(Program(), ["-J", "--flat-playlist", "--playlist-end", "1"], "https://www.youtube.com/feed/subscriptions",
                TimeSpan.FromMinutes(1), route, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolError error)
        {
            return new CookieTest(false, false, "the cookies could not be tested: " + error.Message);
        }

        if (Failover.CookiesRefused(result.Errors) || result.Errors.Contains("Login details are needed", StringComparison.OrdinalIgnoreCase))
        {
            const string refused = "YouTube does not accept these cookies as a signed-in account: export them again";
            cookies.Fail(cookieId, refused);
            return new CookieTest(false, true, refused);
        }

        if (result.ExitCode == 0)
        {
            cookies.Clear(cookieId, worked: true);
            return new CookieTest(true, true, "YouTube accepts these cookies");
        }

        var why = ErrorLine(result.Errors);
        return new CookieTest(false, false, Failover.Judge(result.Errors, route) switch
        {
            Fault.BotCheck => "YouTube asked to confirm it is not a bot, so the cookies could not be judged: try again later, or through another proxy",
            Fault.Proxy => "the proxy failed, so the cookies could not be judged: " + why,
            _ => "the cookies could not be judged: " + why,
        });
    }

    private async Task<(JsonElement Json, Route Route)> JsonAsync(
        SemaphoreSlim slots, List<string> wanted, string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var (output, route) = await RunAsync(slots, wanted, url, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(output);
            return (document.RootElement.Clone(), route);
        }
        catch (JsonException)
        {
            throw new ToolError("yt-dlp returned no result");
        }
    }

    private string Program() => tools.YtDlpPath ?? throw new ToolError("yt-dlp is not installed: an administrator can install it on the plugin's settings page");

    /// <summary>Runs yt-dlp, with other proxies and cookies when one proves unusable.</summary>
    private async Task<(string Output, Route Route)> RunAsync(
        SemaphoreSlim slots, List<string> wanted, string url, TimeSpan timeout, CancellationToken cancellationToken, Func<Action<string>>? lines = null)
    {
        var program = Program();
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (result, route) = await failover.RunAsync(
                route => OnceAsync(program, wanted, url, timeout, route, lines?.Invoke(), cancellationToken), cancellationToken).ConfigureAwait(false);
            return (result.Output, route);
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>One run with one proxy and one cookie set.</summary>
    private async Task<ProcessResult> OnceAsync(
        string program, List<string> wanted, string url, TimeSpan timeout, Route route, Action<string>? line, CancellationToken cancellationToken)
    {
        var run = Interlocked.Increment(ref _runs);
        var clock = Stopwatch.StartNew();
        CookieLease? lease = null;
        string? settings = null;
        try
        {
            var arguments = new List<string>
            {
                "--ignore-config", "--socket-timeout", "20", "--retries", "2", "--extractor-retries", "1",
                "--cache-dir", Path.Combine(paths.CachePath, "youtube-plugin"),
            };
            if (tools.DenoPath is { } deno) arguments.AddRange(["--js-runtimes", "deno:" + deno]);
            if (route.Proxy is { } proxy)
            {
                // the address holds the password: a file only we read, instead of an argument everybody can see
                settings = Path.Combine(Path.GetTempPath(), "ytplugin-" + Guid.NewGuid().ToString("N"));
                PluginFolder.Write(settings, Encoding.UTF8.GetBytes($"--proxy \"{proxy.Url}\"\n"));
                arguments.AddRange(["--config-locations", settings]);
            }

            if (route.Cookie is { } cookie)
            {
                lease = cookies.Lease(cookie.Id) ?? throw new ToolError("the cookies are gone");
                arguments.AddRange(["--cookies", lease.Path]);
            }

            arguments.AddRange(wanted);
            arguments.AddRange(["--", url]);
            if (DebugLog.On)
            {
                // the private files are named by what they hold, never with what is in them
                var shown = string.Join(' ', arguments.Select(a => a == lease?.Path ? $"<cookies '{route.Cookie!.Name}'>"
                    : a == settings ? $"<proxy '{route.Proxy!.Name}'>" : a.Contains(' ', StringComparison.Ordinal) ? $"'{a}'" : a));
                DebugLog.Write("yt-dlp", $"#{run} start: {program} {shown}");
            }

            // progress lines are summed up by the downloader
            Action<string>? heard = line is null ? null : text =>
            {
                if (!text.StartsWith("YTP|", StringComparison.Ordinal)) DebugLog.Write("yt-dlp", $"#{run} says: {text}");
                line(text);
            };
            var result = await Processes.RunAsync(program, arguments, timeout, cancellationToken, heard).ConfigureAwait(false);
            if (DebugLog.On)
            {
                DebugLog.Write("yt-dlp", $"#{run} ended: exit {result.ExitCode} after {clock.Elapsed.TotalSeconds:0.0}s, {result.Output.Length} characters of answer");
                foreach (var error in result.Errors.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).TakeLast(LoggedErrorLines))
                    DebugLog.Write("yt-dlp", $"#{run} stderr: {error}");
            }

            if (result.ExitCode != 0) logger.LogDebug("yt-dlp failed for {Url}: {Reason}", url, ErrorLine(result.Errors));
            else if (lease is not null && !Failover.CookiesRefused(result.Errors)) cookies.KeepChanges(lease);
            return result;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            DebugLog.Write("yt-dlp", $"#{run} could not be run: {exception.Message}");
            throw new ToolError("yt-dlp could not be run: " + exception.Message);
        }
        catch (Exception exception) when (exception is ToolError or OperationCanceledException)
        {
            DebugLog.Write("yt-dlp", $"#{run} {(exception is ToolError ? "failed: " + exception.Message : "was stopped")} after {clock.Elapsed.TotalSeconds:0.0}s");
            throw;
        }
        finally
        {
            lease?.Dispose();
            if (settings is not null) File.Delete(settings);
        }
    }

    /// <summary>yt-dlp's own last error, short enough to show.</summary>
    public static string ErrorLine(string errors)
    {
        var lines = errors.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var line = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "failed";
        var text = "yt-dlp: " + line.Replace("ERROR: ", string.Empty, StringComparison.Ordinal);
        return text.Length > 300 ? text[..300] : text;
    }

    public void Dispose()
    {
        _listing.Dispose();
        _resolving.Dispose();
        _searching.Dispose();
        _downloading.Dispose();
    }
}
