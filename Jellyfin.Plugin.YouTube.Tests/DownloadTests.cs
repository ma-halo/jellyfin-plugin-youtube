using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class FormatTests
{
    [Fact]
    public void Only_the_chosen_formats_are_asked_for_as_files()
    {
        Assert.Equal([Codecs.H264], Codecs.Chosen(false, false, false));
        var format = ResolveParser.Format(Codecs.InMp4(Codecs.Chosen(true, true, true)));
        Assert.StartsWith("bv[ext=mp4][protocol=https][vcodec~='^(avc1|h264|av01)']+ba[ext=m4a][protocol=https]/", format);
        // only VP9 ticked: YouTube has no VP9 files that can be streamed
        Assert.DoesNotContain("ext=mp4", ResolveParser.Format(Codecs.InMp4([Codecs.Vp9])));
        Assert.StartsWith("lang,res:1080,", ResolveParser.Sort(1080));
    }

    [Fact]
    public void A_download_asks_for_exactly_the_kind_of_file_picked()
    {
        Assert.Equal("bv[vcodec~='^(avc1|h264)'][fps<=?30][dynamic_range=?SDR]+ba", ResolveParser.DownloadFormat(Codecs.H264, false, false));
        Assert.Equal("bv[vcodec~='^(av01)'][fps>30][dynamic_range!=SDR]+ba", ResolveParser.DownloadFormat(Codecs.Av1, true, true));
        Assert.StartsWith("lang,res:2160,", ResolveParser.DownloadSort(2160));
    }

    [Fact]
    public void The_wait_YouTube_asks_for_and_the_best_it_has_are_read()
    {
        var resolved = ResolveParser.Parse(JsonDocument.Parse("""
            {"requested_formats": [
               {"url": "https://r.googlevideo.com/v?expire=1800000000", "protocol": "https", "ext": "mp4", "vcodec": "avc1", "width": 1920, "height": 1080, "available_at": 1700000010},
               {"url": "https://r.googlevideo.com/a", "protocol": "https", "ext": "m4a", "acodec": "mp4a", "available_at": 1700000004}],
             "formats": [{"vcodec": "none", "acodec": "opus"}, {"vcodec": "vp9", "width": 3840, "height": 2160}, {"vcodec": "avc1", "width": 1920, "height": 1080}]}
            """).RootElement, DateTimeOffset.UtcNow);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000010), resolved.AvailableAt);
        Assert.Equal(2160, resolved.BestQuality);
        Assert.Equal(1080, resolved.Quality);
        Assert.Equal(1080, ResolveParser.Quality(1080, 1920));   // an upright video
    }

    [Fact]
    public void The_download_lines_add_up_picture_and_sound()
    {
        var output = new DownloadOutput();
        Assert.Equal(new DownloadStep(0, 1000), output.Read("YTSIZE|1000"));
        Assert.Equal(new DownloadStep(400, 1000), output.Read("YTP|137|400|800"));
        Assert.Equal(new DownloadStep(800, 1000), output.Read("YTP|137|800|800"));
        Assert.Equal(new DownloadStep(900, 1000), output.Read("YTP|140|100|200"));
        Assert.Null(output.Read("[Merger] Merging formats into \"x.mp4\""));
        Assert.Null(output.Read("YTFILE|1920|1080|avc1.640028|29.97|/tmp/a|b/video.mp4"));
        Assert.Equal(new Downloaded("/tmp/a|b/video.mp4", 1920, 1080, "avc1.640028", 29), output.File);

        var unknown = new DownloadOutput();
        unknown.Read("YTSIZE|NA");
        Assert.Equal(new DownloadStep(10, null), unknown.Read("YTP|18|10|NA"));
    }
}

public sealed class DownloadServiceTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private const string Id = "aqz-KE-bpKQ";
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-download-" + Guid.NewGuid().ToString("N")));
    private readonly FakeYtDlp _ytdlp = new() { Download = Succeed(1280, 720) };
    private readonly FakeStreams _streams = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly DownloadStore _store;
    private PlayPreferences _wanted = new(720, false, true, 1080, true, [Codecs.H264]);
    private long? _free = 100_000_000_000;

    public DownloadServiceTests() => _store = new DownloadStore(_folder, () => _now);

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private static Func<DownloadRequest, Action<DownloadStep>, CancellationToken, Task<Downloaded>> Succeed(int width, int height)
        => (request, progress, _) =>
        {
            progress(new DownloadStep(5, 10));
            var file = Path.Combine(request.Folder, "video.mp4");
            File.WriteAllBytes(file, new byte[10]);
            return Task.FromResult(new Downloaded(file, width, height, "avc1"));
        };

    private Downloader Downloader() => new(_ytdlp, _store, NullLogger<Downloader>.Instance, _ => _free);

    private PlayPreparer Preparer(Downloader? downloader = null)
        => new(_streams, downloader ?? Downloader(), _store, _ => _wanted, NullLogger<PlayPreparer>.Instance);

    private static Video Video(string id = Id) => new(id, "A video", 60, null, null, "t");

    private static DownloadWish Wish(int quality)
        => new(quality, DownloadRules.Any, [Codecs.H264], Offered: FakeStreams.Files(quality));

    private async Task<PlayChoice> Play(PlayPreparer preparer, string id = Id) => await preparer.Start(User, Video(id)).Result.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_video_that_streams_well_enough_is_not_downloaded()
    {
        var choice = await Play(Preparer());
        Assert.NotNull(choice.File);
        Assert.Null(choice.Local);
        Assert.Empty(_ytdlp.Downloads);
    }

    [Fact]
    public async Task One_that_cannot_be_streamed_is_downloaded_once()
    {
        _streams.Streamable = false;
        var preparer = Preparer();
        var choice = await Play(preparer);
        Assert.Equal((Id, 720), (choice.Local!.VideoId, choice.Local.Quality));
        Assert.True(File.Exists(_store.FileOf(choice.Local)));
        var request = Assert.Single(_ytdlp.Downloads);
        // the wanted quality, not the largest there is
        Assert.Equal((720, Codecs.H264, false), (request.Quality, request.Codec, request.HighFps));
        Assert.False(Directory.Exists(request.Folder));   // the partial folder is gone

        // the next play, also by someone else, uses the file
        Assert.NotNull((await preparer.Start(Guid.NewGuid(), Video()).Result).Local);
        Assert.Single(_ytdlp.Downloads);
    }

    [Fact]
    public async Task A_stream_below_the_wanted_quality_is_downloaded_when_YouTube_has_better()
    {
        _wanted = _wanted with { MinQuality = 2160 };
        _streams.Best = 2160;
        _ytdlp.Download = Succeed(3840, 2160);
        Assert.Equal(2160, (await Play(Preparer())).Local!.Quality);
        var request = Assert.Single(_ytdlp.Downloads);
        Assert.Equal(2160, request.Quality);
    }

    [Fact]
    public async Task But_not_when_the_stream_is_as_good_as_YouTube_has_it()
    {
        _wanted = _wanted with { MinQuality = 2160 };
        _streams.Best = 1080;
        Assert.NotNull((await Play(Preparer())).File);
        Assert.Empty(_ytdlp.Downloads);
    }

    [Fact]
    public async Task Nothing_has_to_be_better_than_the_download_settings_let_a_download_be()
    {
        _wanted = _wanted with { MinQuality = 2160, Downloads = DownloadRules.Any with { MaxQuality = 1080 } };
        _streams.Best = 2160;
        // the stream has 1080p, and a download could be no better
        Assert.NotNull((await Play(Preparer())).File);
        Assert.Empty(_ytdlp.Downloads);

        // nor is the allowed copy made again at every play
        _streams.Streamable = false;
        _ytdlp.Download = Succeed(1920, 1080);
        Assert.Equal(1080, (await Play(Preparer())).Local!.Quality);
        Assert.Equal(1080, (await Play(Preparer())).Local!.Quality);
        Assert.Equal(1080, Assert.Single(_ytdlp.Downloads).Quality);
    }

    [Fact]
    public async Task Where_the_settings_allow_no_download_of_a_video_it_is_streamed()
    {
        _wanted = _wanted with { PreferDownload = true, Downloads = DownloadRules.Any with { MaxBytes = 1000 } };
        var choice = await Play(Preparer());
        Assert.Null(choice.Local);
        Assert.Equal(1, _streams.Prepared);
        Assert.Empty(_ytdlp.Downloads);
    }

    [Fact]
    public async Task Preferring_downloads_downloads_everything_but_live_streams()
    {
        _wanted = _wanted with { PreferDownload = true };
        var preparer = Preparer();
        Assert.NotNull((await Play(preparer)).Local);
        _streams.Live = true;
        Assert.Null((await Play(preparer, "bbbbbbbbbbb")).Local);
        Assert.Single(_ytdlp.Downloads);
    }

    [Fact]
    public async Task With_downloads_not_allowed_it_is_streamed_however_it_can_be()
    {
        _wanted = _wanted with { AllowDownloads = false, PreferDownload = true };
        _streams.Streamable = false;
        var choice = await Play(Preparer());
        Assert.Null(choice.Local);
        Assert.Equal(1, _streams.Prepared);
        Assert.Empty(_ytdlp.Downloads);
    }

    [Fact]
    public async Task A_failed_download_falls_back_to_streaming_and_says_why_when_that_fails_too()
    {
        _wanted = _wanted with { PreferDownload = true };
        _ytdlp.Download = (_, _, _) => Task.FromException<Downloaded>(new ToolError("yt-dlp: refused"));
        var choice = await Play(Preparer());
        Assert.NotNull(choice.Resolved);
        Assert.Null(choice.Local);

        _streams.PrepareFails = true;
        var preparation = Preparer().Start(User, Video());
        await Assert.ThrowsAsync<StreamError>(() => preparation.Result);
        Assert.Equal((PlayState.Failed, "yt-dlp: refused"), (preparation.Status.State, preparation.Status.Message));
    }

    [Fact]
    public async Task A_download_still_plays_when_YouTube_no_longer_answers_for_the_video()
    {
        _wanted = _wanted with { PreferDownload = true };
        await Play(Preparer());
        _streams.ResolveFails = true;
        var choice = await Play(Preparer());
        Assert.NotNull(choice.Local);
        Assert.Null(choice.Resolved);
    }

    [Fact]
    public async Task A_download_of_any_quality_plays_rather_than_a_stream()
    {
        var file = Path.Combine(_store.NewTemporary(), "v.mp4");
        File.WriteAllText(file, "video");
        _store.Add(Id, "A video", 144, "avc1", file);
        VideoCheck? check = null;
        var preparer = () => new PlayPreparer(_streams, Downloader(), _store, _ => _wanted, NullLogger<PlayPreparer>.Instance, known: _ => check);
        _wanted = _wanted with { MinQuality = 1080 };

        // nothing noted of it yet: asked, for the subtitles only
        var choice = await Play(preparer());
        Assert.Equal((144, true), (choice.Local?.Quality, choice.Resolved is not null));

        check = new VideoCheck(Id, DateTimeOffset.UtcNow, 1080, [], null, null,
            Subtitles: [new OfferedSubtitle("en", "eng", "English")], Downloads: FakeStreams.Files(1080));
        _streams.ResolveFails = true;
        choice = await Play(preparer());
        Assert.Equal((144, null), (choice.Local?.Quality, choice.Resolved));
        Assert.Equal(["en"], choice.Subtitles.Select(s => s.Key));
        Assert.Equal(0, _streams.Prepared);
    }

    [Fact]
    public async Task A_user_who_started_a_download_may_leave_it_and_a_download_others_want_goes_on()
    {
        _store.ClearTemporary();
        var release = new TaskCompletionSource();
        _ytdlp.Download = async (request, _, cancellationToken) =>
        {
            await release.Task.WaitAsync(cancellationToken);
            var file = Path.Combine(request.Folder, "v.mp4");
            File.WriteAllText(file, "video");
            return new Downloaded(file, 1280, 720, "avc1");
        };
        using var downloader = Downloader();
        var alone = downloader.Keep(Id, "A video", Wish(720), User);
        downloader.Leave(alone, User);
        await Assert.ThrowsAsync<ToolError>(() => alone.Result.WaitAsync(TimeSpan.FromSeconds(10)));

        // started by an administrator (nobody in particular): another user cannot stop it, only an administrator can
        var theirs = downloader.Keep("bbbbbbbbbbb", "Another", Wish(720));
        downloader.Leave(theirs, User);
        Assert.False(theirs.Result.IsCompleted);
        Assert.Single(downloader.Running);
        await downloader.StopAsync("bbbbbbbbbbb", default);
        await Assert.ThrowsAsync<ToolError>(() => theirs.Result.WaitAsync(TimeSpan.FromSeconds(10)));
        release.SetResult();
    }

    [Fact]
    public async Task A_download_that_arrives_or_goes_is_noticed_at_the_next_play()
    {
        var preparer = Preparer();
        Assert.Null((await Play(preparer)).Local);

        var file = Path.Combine(_store.NewTemporary(), "v.mp4");
        File.WriteAllText(file, "video");
        _store.Add(Id, "A video", 144, "avc1", file);
        Assert.Equal(144, (await Play(preparer)).Local?.Quality);   // not the answer of a moment ago

        _store.Delete(Id);
        Assert.Null((await Play(preparer)).Local);
    }

    [Fact]
    public void What_Jellyfin_kept_is_dropped_when_it_no_longer_fits_the_downloads()
    {
        var folder = Path.Combine("/", "downloads");
        var copy = Path.Combine(folder, "a.144.mp4");
        MediaSourceInfo[] stream = [new() { Path = "http://127.0.0.1/YouTube/stream/t/video.mp4", Size = 900 }];
        MediaSourceInfo[] download = [new() { Path = copy, Size = 5 }];
        Assert.True(PlaybackFilter.Outdated(stream, copy, 5, folder));
        Assert.False(PlaybackFilter.Outdated(download, copy, 5, folder));
        Assert.True(PlaybackFilter.Outdated(download, copy, 6, folder));   // replaced by another of that quality
        Assert.True(PlaybackFilter.Outdated(download, Path.Combine(folder, "a.720.mp4"), 5, folder));
        Assert.True(PlaybackFilter.Outdated(download, null, null, folder));   // deleted
        Assert.False(PlaybackFilter.Outdated(stream, null, null, folder));
    }

    [Fact]
    public async Task Progress_is_shown_and_the_download_stops_only_when_nobody_wants_it()
    {
        _streams.Streamable = false;
        var finish = new TaskCompletionSource<Downloaded>();
        var stopped = new TaskCompletionSource();
        _ytdlp.Download = async (_, progress, token) =>
        {
            progress(new DownloadStep(25, 100));
            token.Register(() => stopped.TrySetResult());
            return await finish.Task.WaitAsync(token);
        };
        var preparer = Preparer();
        var other = Guid.NewGuid();
        var mine = preparer.Start(User, Video());
        var theirs = preparer.Start(other, Video());
        while (mine.Status.Fraction is null || theirs.Download is null) await Task.Delay(20);
        Assert.Equal((PlayState.Downloading, 0.25, "downloading"), (mine.Status.State, mine.Status.Fraction, mine.Status.Stage));
        Assert.Same(mine.Download, theirs.Download);
        Assert.Same(mine, preparer.Start(User, Video()));

        preparer.Cancel(User, Id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mine.Result);
        Assert.False(stopped.Task.IsCompleted);
        preparer.Cancel(other, Id);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // a request still on its way finds it given up; pressing play again starts over
        Assert.Same(mine, preparer.Start(User, Video()));
        Assert.Single(_ytdlp.Downloads);
        var next = preparer.Start(User, Video(), again: true);
        Assert.NotSame(mine, next);
        while (_ytdlp.Downloads.Count < 2) await Task.Delay(20);
        preparer.Cancel(User, Id);
    }

    [Fact]
    public async Task A_video_too_large_for_the_disk_is_not_downloaded()
    {
        _free = 2_000_000_000;
        _ytdlp.Download = async (_, progress, token) =>
        {
            progress(new DownloadStep(0, 5_000_000_000));
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        using var downloader = Downloader();
        var job = downloader.Join(Id, "A video", Wish(1080), User);
        var error = await Assert.ThrowsAsync<ToolError>(() => job.Result.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("disk space", error.Message);
        Assert.Empty(downloader.Running);

        _free = 500_000_000;
        var full = downloader.Join(Id, "A video", Wish(1080), User);
        await Assert.ThrowsAsync<ToolError>(() => full.Result);
        Assert.Single(_ytdlp.Downloads);
    }

    [Fact]
    public void Downloads_are_kept_while_watched_and_survive_a_restart()
    {
        LocalVideo Add(string id, int quality)
        {
            var file = Path.Combine(_store.NewTemporary(), "video.mp4");
            File.WriteAllBytes(file, new byte[3]);
            return _store.Add(id, "T", quality, "avc1", file);
        }

        Add(Id, 720);
        Add(Id, 1080);
        Add("bbbbbbbbbbb", 480);
        Assert.Equal(1080, _store.Find(Id, 720)!.Quality);
        Assert.Null(_store.Find("bbbbbbbbbbb", 720));

        _now += TimeSpan.FromDays(6);
        _store.Touch(Id);
        _now += TimeSpan.FromDays(2);
        var again = new DownloadStore(_folder, () => _now);
        Assert.Equal(3, again.All().Count);
        Assert.Equal(1, again.Prune(TimeSpan.FromDays(7)));
        Assert.Equal([Id, Id], again.All().Select(v => v.VideoId));
        Assert.True(again.Delete(Id));
        Assert.Empty(again.All());
        Assert.Empty(Directory.GetFiles(again.Folder));
        Assert.Throws<ArgumentException>(() => again.Delete("../secret") ? string.Empty : again.FileOf(new LocalVideo("../secret", 1, null, 0, null, _now, _now)));
    }

    [Fact]
    public async Task Search_can_be_blocked_for_one_user()
    {
        var users = new UserStore(_folder);
        var own = new UserPreferences(SearchBlocked: true, MinQuality: 1080);
        await users.UpdateAsync(User, d => d with { Preferences = own }, default);
        Assert.Equal(own, new UserStore(_folder).Get(User).Preferences);
        Assert.Contains(User, users.All().Keys);

        var searches = new SearchStore(_folder);
        var search = new SearchService(searches, users, new CreatorFeeds(_folder, _ytdlp, NullLogger<CreatorFeeds>.Instance), _ytdlp,
            new FakeShelf(searches), () => new SearchSettings(true, 5, 30), NullLogger<SearchService>.Instance);
        Assert.False(search.Allowed(User));
        Assert.True(search.Allowed(Guid.NewGuid()));
        Assert.Empty(await search.BoxAsync(User, "cats", default));
        Assert.Equal(403, (await Assert.ThrowsAsync<Refusal>(() => search.SaveAsync(User, "cats", default))).Status);
        Assert.Empty(_ytdlp.Searched);
    }
}

/// <summary>A recording at 1080p that streams, unless told otherwise.</summary>
internal sealed class FakeStreams : IStreams
{
    public bool Streamable { get; set; } = true;
    public bool Live { get; set; }
    public bool ResolveFails { get; set; }
    public bool PrepareFails { get; set; }
    public int Best { get; set; } = 1080;
    public int Prepared;

    private Resolved Resolved() => new(Live, new Rendition("https://r.googlevideo.com/v", new Dictionary<string, string>(), "avc1"), null,
        1920, 1080, 30, 1_000_000, DateTimeOffset.UtcNow.AddHours(5), true) { BestQuality = Best, Downloadable = Files(Best) };

    /// <summary>H.264 files at 30 frames up to a quality, a megabyte for each line of it.</summary>
    public static IReadOnlyList<DownloadOption> Files(int best)
        => new[] { 360, 720, 1080, 2160 }.Where(q => q <= best).Select(q => new DownloadOption(q, Codecs.H264, 30, false, q * 1_000_000L)).ToList();

    private static VirtualMp4 Layout() => (VirtualMp4)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(VirtualMp4));

    public Task<Resolved> ResolveAsync(string videoId, CancellationToken cancellationToken)
        => ResolveFails ? Task.FromException<Resolved>(new StreamError(502, "gone")) : Task.FromResult(Resolved());

    public Task<VirtualMp4?> TryFileAsync(string videoId, CancellationToken cancellationToken) => Task.FromResult(Streamable ? Layout() : null);

    public Task<(Resolved Resolved, VirtualMp4? File)> PrepareAsync(string videoId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Prepared);
        return PrepareFails
            ? Task.FromException<(Resolved, VirtualMp4?)>(new StreamError(502, "nothing to stream"))
            : Task.FromResult<(Resolved, VirtualMp4?)>((Resolved(), null));
    }
}
