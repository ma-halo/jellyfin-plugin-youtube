using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

internal sealed class FakeInspector : IStreamInspector
{
    public List<string> Asked { get; } = [];
    public Func<string, Inspection> Answer { get; set; } = _ => new Inspection(CheckTests.Answer(), new FileTest(Codecs.H264, 1080, true, null), null);

    /// <summary>Set to keep the answers back until it completes.</summary>
    public Task? Hold { get; set; }

    public async Task<Inspection> InspectAsync(string videoId, CancellationToken cancellationToken)
    {
        Asked.Add(videoId);
        if (Hold is { } held) await held;
        return Answer(videoId);
    }
}

public sealed class CheckTests : IDisposable
{
    private const string First = "aaaaaaaaaaa", Second = "bbbbbbbbbbb", Third = "ccccccccccc", Found = "ddddddddddd";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-checks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    internal static Resolved Answer(bool live = false, int best = 2160, params OfferedFile[] files) => new(
        live, new Rendition("https://r.googlevideo.com/v", new Dictionary<string, string>(), "avc1.640028"), null, 1920, 1080, 30, 1_000_000, Now.AddHours(5), true)
    {
        BestQuality = best,
        Offered = files.Length > 0 ? files : [File(Codecs.H264, 1080), File(Codecs.H264, 360), File(Codecs.Av1, 2160)],
        Sound = new OfferedSound(130, 44100, 2, 1_000),
    };

    private static OfferedFile File(string codec, int quality) => new(codec, quality, quality * 16 / 9, quality, 30, quality, quality * 1000L);

    private static PlayPreferences Wanted(
        int min = 720, bool prefer = false, bool allow = true, int max = 1080, bool direct = true, params string[] codecs)
        => new(min, prefer, allow, max, direct, codecs.Length > 0 ? codecs : [Codecs.H264]);

    private static VideoCheck Checked(Resolved answer, FileTest? test = null)
        => new(First, Now, answer.BestQuality, answer.Offered, answer.Sound, test);

    [Fact]
    public void The_offered_files_are_read_from_the_whole_list_whatever_was_asked_for()
    {
        const string json = """
            {"live_status":"not_live","requested_formats":[
              {"url":"https://r.googlevideo.com/a?expire=2000000000","protocol":"https","ext":"mp4","vcodec":"avc1.4D401F","width":1280,"height":720},
              {"url":"https://r.googlevideo.com/b","protocol":"https","ext":"m4a","acodec":"mp4a.40.2","vcodec":"none"}],
             "formats":[
              {"protocol":"https","ext":"mp4","vcodec":"avc1.4D401F","acodec":"none","width":1280,"height":720,"tbr":900,"filesize":5000,"fps":30},
              {"protocol":"https","ext":"mp4","vcodec":"avc1.4D401F","acodec":"none","width":1280,"height":720,"tbr":2000,"filesize_approx":9000},
              {"protocol":"https","ext":"mp4","vcodec":"av01.0.12M.08","acodec":"none","width":3840,"height":2160,"tbr":8000},
              {"protocol":"https","ext":"webm","vcodec":"vp9","acodec":"none","width":3840,"height":2160},
              {"protocol":"m3u8_native","ext":"mp4","vcodec":"avc1.640028","acodec":"none","width":1920,"height":1080},
              {"protocol":"https","ext":"mp4","vcodec":"avc1.42001E","acodec":"mp4a.40.2","width":640,"height":360},
              {"protocol":"https","ext":"m4a","acodec":"mp4a.40.2","vcodec":"none","tbr":200,"language_preference":-1},
              {"protocol":"https","ext":"m4a","acodec":"mp4a.40.2","vcodec":"none","tbr":129,"language_preference":10,"asr":44100,"audio_channels":2}]}
            """;
        using var document = JsonDocument.Parse(json);
        var answer = ResolveParser.Parse(document.RootElement, Now);
        Assert.Equal([(Codecs.Av1, 2160, (long?)null), (Codecs.H264, 720, 9000L)], answer.Offered.Select(f => (f.Codec, f.Quality, f.Size)));
        Assert.Equal((129, 44100, 2), (answer.Sound!.Kbps, answer.Sound.SampleRate, answer.Sound.Channels));
        Assert.Equal(2160, answer.BestQuality);
        Assert.False(answer.Processing);
    }

    [Fact]
    public void The_forecast_follows_the_settings_of_the_day()
    {
        var check = Checked(Answer(), new FileTest(Codecs.H264, 1080, true, null));
        Expected For(PlayPreferences wanted, VideoCheck? of = null) => PlayForecast.For(of ?? check, wanted, _ => null);

        Assert.Equal((Playing.Streams, "Can be streamed: 1080p H.264"), (For(Wanted()).How, For(Wanted()).Words));
        // a larger limit and AV1 ticked: another file would be picked, which was not tested
        Assert.Equal("Can be streamed: 2160p AV1 (not tested)", For(Wanted(max: 2160, codecs: [Codecs.H264, Codecs.Av1])).Words);
        Assert.Equal(Playing.Download, For(Wanted(prefer: true)).How);
        Assert.Equal(Playing.Repackaged, For(Wanted(direct: false)).How);
        Assert.Equal(Playing.Download, For(Wanted(codecs: [Codecs.Vp9])).How);
        Assert.Contains("no MP4 file in H.264", For(Wanted(), Checked(Answer(files: [File(Codecs.Av1, 1080)]))).Words);
        var low = Checked(Answer(files: [File(Codecs.H264, 360)]));
        Assert.Equal("Needs download: streams only at 360p, 720p is wanted", For(Wanted(), low).Words);
        // with downloading off, the same video is streamed
        Assert.Equal(Playing.Streams, For(Wanted(allow: false), low).How);
        // no better than YouTube has it
        Assert.Equal(Playing.Streams, For(Wanted(), Checked(Answer(best: 360, files: [File(Codecs.H264, 360)]))).How);
        var failed = Checked(Answer(), new FileTest(Codecs.H264, 1080, false, "the index of a file could not be read"));
        Assert.Equal("Needs download: the stream failed its check (the index of a file could not be read)", For(Wanted(), failed).Words);
        Assert.Equal(Playing.Unknown, For(Wanted(), failed with { RetryAt = Now }).How);
    }

    [Fact]
    public void A_download_of_any_quality_is_what_plays()
    {
        var local = new LocalVideo(First, 144, "avc1.4d400c", 1234, "t", Now, Now);
        var expected = PlayForecast.For(Checked(Answer()), Wanted(), _ => local);
        Assert.Equal((Playing.Downloaded, "Downloaded: plays from this server (144p)"), (expected.How, expected.Words));
        Assert.Equal(Playing.Downloaded, PlayForecast.For(null, Wanted(), _ => local).How);
        Assert.Equal(Playing.Unknown, PlayForecast.For(null, Wanted(), _ => null).How);
    }

    [Fact]
    public void A_check_is_kept_across_restarts_and_forgotten_with_its_video()
    {
        var folder = new PluginFolder(_root);
        var store = new CheckStore(folder);
        store.Learn(First, Answer(), new FileTest(Codecs.H264, 1080, true, null), Now);
        store.Learn(Second, Answer(), null, Now);
        // a later answer without a test keeps the earlier one
        store.Learn(First, Answer(), null, Now.AddDays(1));

        var again = new CheckStore(folder);
        Assert.True(again.Get(First)!.Test!.Works);
        Assert.Equal(3, again.Get(First)!.Files!.Count);
        Assert.Equal(1, again.Keep(new HashSet<string> { First }));
        Assert.Null(again.Get(Second));
        Assert.Null(new CheckStore(folder).Get(Second));
        Assert.NotNull(new CheckStore(folder).Get(First));
    }

    [Fact]
    public void A_play_that_tests_nothing_leaves_a_failed_test_to_be_repeated()
    {
        var store = new CheckStore(new PluginFolder(_root));
        store.Learn(First, Answer(), new FileTest(Codecs.H264, 1080, false, "no answer"), Now, "no answer");
        Assert.NotNull(store.Learn(First, Answer(), null, Now).RetryAt);
        var passed = store.Learn(First, Answer(), new FileTest(Codecs.H264, 1080, true, null), Now);
        Assert.Equal((null, null, 0), (passed.RetryAt, passed.Problem, passed.Failures));
    }

    [Fact]
    public void A_video_that_cannot_be_checked_is_tried_a_few_times_only()
    {
        var store = new CheckStore(new PluginFolder(_root));
        Assert.Equal(Now.AddHours(1), store.Failed(First, "members only", Now).RetryAt);
        Assert.Equal(Now.AddHours(6), store.Failed(First, "members only", Now).RetryAt);
        var last = store.Failed(First, "members only", Now);
        Assert.Null(last.RetryAt);
        Assert.Equal("Could not be checked: members only", PlayForecast.For(last, Wanted(), _ => null).Words);
    }

#pragma warning disable xUnit1031 // setting up: nothing else runs
    private (VideoChecker Checker, FakeInspector Inspector, CheckStore Store, UserStore Users, CreatorFeeds Feeds, SearchStore Searches) Made(
        Func<bool>? enabled = null, Func<DateTimeOffset>? clock = null, TimeSpan? between = null)
    {
        var folder = new PluginFolder(_root);
        Video Recording(string id, int daysAgo) => new(id, id, 60, Now.AddDays(-daysAgo), null, "https://i.ytimg.com/x.jpg");
        PluginFolder.Save(Path.Combine(folder.Feeds, ServiceTests.Channel + ".json"), new Feed(
            ServiceTests.Channel, "Creator", null,
            [Recording(Second, 2), Recording(First, 1), Recording(Third, 3)],
            [new Video("liveliveliv", "live", null, null, "is_live", "https://i.ytimg.com/x.jpg")], Now, Now, null));
        var users = new UserStore(folder);
        users.UpdateAsync(Guid.NewGuid(), u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default).Wait();
        var feeds = new CreatorFeeds(folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance);
        var store = new CheckStore(folder);
        var inspector = new FakeInspector();
        var checker = new VideoChecker(store, inspector, users, feeds, () => new CheckSettings(enabled?.Invoke() ?? true, between ?? TimeSpan.FromSeconds(30), 30), () => true,
            NullLogger<VideoChecker>.Instance, clock ?? (() => Now));
        return (checker, inspector, store, users, feeds, new SearchStore(folder));
    }
#pragma warning restore xUnit1031

    [Fact]
    public async Task Followed_recordings_are_checked_newest_first_and_once()
    {
        var made = Made();
        for (var i = 0; i < 3; i++) Assert.Equal(TimeSpan.FromSeconds(30), await made.Checker.StepAsync(default));
        Assert.Equal(VideoChecker.Idle, await made.Checker.StepAsync(default));
        Assert.Equal([First, Second, Third], made.Inspector.Asked);   // no live stream among them
        Assert.NotNull(made.Store.Get(Third)!.Test);
    }

    private sealed class Reported : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    [Fact]
    public async Task A_run_of_the_task_checks_what_waits_and_ends_when_resting()
    {
        // no pause, so the test does not wait
        var made = Made(between: TimeSpan.Zero);
        var progress = new Reported();
        await made.Checker.RunAsync(progress, default);
        Assert.Equal([First, Second, Third], made.Inspector.Asked);
        Assert.Equal(100, progress.Values[^1]);
        await made.Checker.RunAsync(progress, default);
        Assert.Equal(3, made.Inspector.Asked.Count);
    }

    [Fact]
    public async Task A_run_stops_at_a_bot_check()
    {
        var made = Made(between: TimeSpan.Zero);
        made.Inspector.Answer = _ => throw new StreamError(502, Failover.NoProxy);
        await made.Checker.RunAsync(new Reported(), default);
        Assert.Single(made.Inspector.Asked);
    }

    [Fact]
    public async Task Nothing_is_asked_when_checking_is_off()
    {
        var made = Made(enabled: () => false);
        Assert.Equal(VideoChecker.Idle, await made.Checker.StepAsync(default));
        Assert.Empty(made.Inspector.Asked);
    }

    [Theory]
    [InlineData("yt-dlp: [youtube] x: Sign in to confirm you're not a bot.")]
    [InlineData("yt-dlp: HTTP Error 429: Too Many Requests")]
    [InlineData(Failover.NoProxy)]
    public async Task A_bot_check_rests_the_checking_and_counts_against_no_video(string refusal)
    {
        var made = Made();
        made.Inspector.Answer = _ => throw new StreamError(502, refusal);
        Assert.Equal(VideoChecker.Rest, await made.Checker.StepAsync(default));
        Assert.Null(made.Store.Get(First));
    }

    [Fact]
    public async Task A_failure_of_one_video_moves_on_to_the_next_and_comes_back_later()
    {
        var now = Now;
        var made = Made(clock: () => now);
        made.Inspector.Answer = id => id == First ? throw new StreamError(502, "yt-dlp: Private video") : new Inspection(Answer(), null, null);
        await made.Checker.StepAsync(default);
        await made.Checker.StepAsync(default);
        Assert.Equal([First, Second], made.Inspector.Asked);
        Assert.Equal(1, made.Store.Get(First)!.Failures);
        now = now.AddHours(2);
        Assert.Equal(First, made.Checker.Due()[0].Id);
    }

    private static Video Listed(string id) => new(id, id, 60, Now, null, "https://i.ytimg.com/x.jpg");

    [Fact]
    public async Task A_check_of_an_earlier_version_is_asked_about_once_more_for_what_can_be_downloaded()
    {
        var made = Made();
        Assert.Null(await made.Checker.CheckNowAsync(Listed(First), default));
        var check = made.Store.Get(First)!;
        // as stored before: nothing about downloads
        PluginFolder.Save(Path.Combine(new PluginFolder(_root).Checks, First + ".json"), check with { Downloads = null });
        var again = Made();   // a restart
        Assert.Null(await again.Checker.CheckNowAsync(Listed(First), default));
        Assert.Null(await again.Checker.CheckNowAsync(Listed(First), default));
        Assert.Single(again.Inspector.Asked);
        Assert.NotNull(again.Store.Get(First)!.Downloads);
    }

    [Fact]
    public async Task A_video_whose_media_info_is_asked_for_is_checked_at_once_and_only_once()
    {
        var made = Made(enabled: () => false);   // checking in advance being off does not matter to somebody asking
        var held = new TaskCompletionSource();
        made.Inspector.Hold = held.Task;
        var first = made.Checker.CheckNowAsync(Listed(Third), default);
        var second = made.Checker.CheckNowAsync(Listed(Third), default);
        Assert.False(first.IsCompleted);
        held.SetResult();
        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Null(await made.Checker.CheckNowAsync(Listed(Third), default));
        Assert.Equal([Third], made.Inspector.Asked);
        Assert.NotNull(made.Store.Get(Third)!.Files);
        Assert.Null(await made.Checker.CheckNowAsync(Listed(First) with { LiveStatus = "is_live" }, default));
        Assert.Single(made.Inspector.Asked);
    }

    [Fact]
    public async Task Somebody_who_stops_waiting_does_not_stop_the_check()
    {
        var made = Made();
        var held = new TaskCompletionSource();
        made.Inspector.Hold = held.Task;
        using var gone = new CancellationTokenSource();
        var left = made.Checker.CheckNowAsync(Listed(First), gone.Token);
        var stayed = made.Checker.CheckNowAsync(Listed(First), default);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        held.SetResult();
        Assert.Null(await stayed);
        Assert.NotNull(made.Store.Get(First));
    }

    [Fact]
    public async Task A_refusal_when_asked_rests_all_checking()
    {
        var now = Now;
        var made = Made(clock: () => now);
        const string refusal = "yt-dlp: [youtube] x: Sign in to confirm you're not a bot.";
        made.Inspector.Answer = _ => throw new StreamError(502, refusal);
        Assert.Equal(refusal, await made.Checker.CheckNowAsync(Listed(First), default));
        Assert.Equal(refusal, await made.Checker.CheckNowAsync(Listed(Second), default));
        Assert.Equal(VideoChecker.Rest, await made.Checker.StepAsync(default));
        Assert.Equal([First], made.Inspector.Asked);
        Assert.Null(made.Store.Get(First));

        now += VideoChecker.Rest;
        made.Inspector.Answer = _ => throw new StreamError(502, "yt-dlp: Private video");
        Assert.Equal("yt-dlp: Private video", await made.Checker.CheckNowAsync(Listed(Second), default));
        Assert.Equal(1, made.Store.Get(Second)!.Failures);
    }

    [Fact]
    public void The_day_a_video_came_out_is_read_and_kept()
    {
        static DateTimeOffset? Of(string fields)
        {
            using var document = JsonDocument.Parse($$"""
                {"live_status":"not_live",{{fields}}"protocol":"m3u8_native","url":"https://r.googlevideo.com/a.m3u8"}
                """);
            return ResolveParser.Parse(document.RootElement, Now).Published;
        }

        // a premiere came out when it started, not when it was uploaded
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_790_000_000), Of("\"timestamp\":1780000000,\"release_timestamp\":1790000000,"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_780_000_000), Of("\"timestamp\":1780000000,\"upload_date\":\"20200101\","));
        Assert.Equal(new DateTimeOffset(2026, 3, 9, 12, 0, 0, TimeSpan.Zero), Of("\"upload_date\":\"20260309\","));
        Assert.Null(Of(string.Empty));

        var store = new CheckStore(new PluginFolder(_root));
        var day = Now.AddDays(-40);
        Assert.Equal(day, store.Learn(First, Answer() with { Published = day }, null, Now).Published);
        // an answer without it, or none at all, loses nothing
        Assert.Equal(day, store.Learn(First, Answer(), null, Now).Published);
        Assert.Equal(day, store.Failed(First, "no answer", Now).Published);
        Assert.Equal(day, new CheckStore(new PluginFolder(_root)).Get(First)!.Published);
    }

    [Fact]
    public async Task What_the_plugin_lists_is_what_followed_creators_and_searches_hold()
    {
        var made = Made();
        await made.Searches.UpdateAsync(Guid.NewGuid(), d => d.Record("q", [new Video(Found, "f", 5, null, null, "https://i.ytimg.com/x.jpg")], () => new HashSet<string>(), DateTimeOffset.UtcNow), default);
        // search results are listed, but never queued to be checked in advance
        Assert.DoesNotContain(made.Checker.Due(), v => v.Id == Found);
        Assert.Equal([First, Second, Third, Found, "liveliveliv"],
            SyncService.Listed(made.Users, made.Feeds, made.Searches).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Media_info_describes_the_check_and_leaves_the_source_a_placeholder()
    {
        var check = Checked(Answer(), new FileTest(Codecs.H264, 1080, true, null));
        var source = new MediaSourceInfo { Id = "item", Name = "title", Type = MediaSourceType.Placeholder };
        MediaInfoFilter.Describe(source, PlayForecast.For(check, Wanted(), _ => null), check, null);
        Assert.Equal(("item", MediaSourceType.Placeholder, "mp4"), (source.Id, source.Type, source.Container));
        Assert.Equal("Can be streamed: 1080p H.264 · checked 2026-11-28", source.Name);
        Assert.Equal(1_081_000, source.Size);
        Assert.Equal([MediaStreamType.Video, MediaStreamType.Audio], source.MediaStreams.Select(s => s.Type));
        Assert.StartsWith("MP4 files: H264 up to 1080p, AV1 up to 2160p; 2160p at best", source.MediaStreams[0].DisplayTitle);

        var downloaded = new MediaSourceInfo { Id = "item", Type = MediaSourceType.Placeholder };
        var local = new LocalVideo(check.VideoId, 1080, "avc1", 10, null, default, default);
        MediaInfoFilter.Describe(downloaded, PlayForecast.For(check, Wanted(), _ => local), check, local);
        Assert.Equal([MediaStreamType.Video, MediaStreamType.Audio], downloaded.MediaStreams.Select(s => s.Type));

        var unchecked_ = new MediaSourceInfo { Id = "item", Type = MediaSourceType.Placeholder };
        MediaInfoFilter.Describe(unchecked_, PlayForecast.For(null, Wanted(), _ => null), null, null);
        Assert.Equal("Not checked yet: decided when you press play", unchecked_.Name);
        Assert.Empty(unchecked_.MediaStreams);
        Assert.Null(unchecked_.Container);
    }
}
