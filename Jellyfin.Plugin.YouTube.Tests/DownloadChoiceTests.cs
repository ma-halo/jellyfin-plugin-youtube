using System.Text.Json;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class DownloadChoiceTests : IDisposable
{
    private const string Id = "aaaaaaaaaaa";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-choice-" + Guid.NewGuid().ToString("N"));
    private readonly FakeYtDlp _ytdlp = new();

    public DownloadChoiceTests()
    {
        // a download that runs until it is stopped
        _ytdlp.Download = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private (DownloadStore Store, Downloader Downloader) Made()
    {
        var store = new DownloadStore(new PluginFolder(_root));
        return (store, new Downloader(_ytdlp, store, NullLogger<Downloader>.Instance, _ => long.MaxValue));
    }

    [Fact]
    public void Each_quality_format_and_kind_of_frame_rate_is_offered_once_with_the_size_of_picture_and_sound()
    {
        using var info = JsonDocument.Parse("""
            { "formats": [
              { "protocol": "https", "ext": "m4a", "acodec": "mp4a.40.2", "vcodec": "none", "tbr": 129, "filesize": 100 },
              { "protocol": "https", "ext": "mp4", "acodec": "none", "vcodec": "avc1.64002a", "width": 1280, "height": 720, "fps": 30, "tbr": 2000, "filesize": 2000 },
              { "protocol": "https", "ext": "mp4", "acodec": "none", "vcodec": "avc1.64002a", "width": 1280, "height": 720, "fps": 60, "tbr": 3000, "filesize": 3000 },
              { "protocol": "https", "ext": "webm", "acodec": "none", "vcodec": "vp09.00.40.08", "width": 1280, "height": 720, "fps": 60, "dynamic_range": "SDR", "filesize": 500 },
              { "protocol": "https", "ext": "webm", "acodec": "none", "vcodec": "vp09.02.40.10", "width": 1280, "height": 720, "fps": 60, "dynamic_range": "HDR10", "filesize": 900 },
              { "protocol": "m3u8_native", "ext": "mp4", "acodec": "none", "vcodec": "vp09.00.40.08", "width": 1920, "height": 1080, "fps": 30 },
              { "protocol": "https", "ext": "webm", "acodec": "none", "vcodec": "vp09.02.51.10", "width": 3840, "height": 2160, "fps": 30, "dynamic_range": "HDR10", "filesize_approx": 9000 },
              { "protocol": "https", "ext": "mp4", "acodec": "none", "vcodec": "av01.0.08M.08", "width": 1080, "height": 1920, "fps": 25 },
              { "protocol": "https", "ext": "mp4", "acodec": "mp4a.40.2", "vcodec": "avc1.42001E", "width": 640, "height": 360 },
              { "protocol": "mhtml", "ext": "mhtml", "acodec": "none", "vcodec": "none", "width": 160, "height": 90 }
            ] }
            """);

        Assert.Equal(
        [
            new DownloadOption(2160, Codecs.Vp9, 30, true, 9100),
            new DownloadOption(1080, Codecs.Vp9, 30, false, null),
            new DownloadOption(1080, Codecs.Av1, 25, false, null),   // upright: its shorter side
            new DownloadOption(720, Codecs.H264, 30, false, 2100),
            new DownloadOption(720, Codecs.H264, 60, false, 3100),
            new DownloadOption(720, Codecs.Vp9, 60, false, 600),   // plain before HDR
        ], ResolveParser.Options(info.RootElement));
    }

    // what YouTube offers of a video filmed at 60 frames
    private static readonly DownloadOption[] Offered =
    [
        new(2160, Codecs.Vp9, 60, false, 3_700_000_000),
        new(1080, Codecs.H264, 60, false, 430_000_000),
        new(1080, Codecs.Av1, 60, false, 300_000_000),
        new(720, Codecs.H264, 30, false, 125_000_000),
        new(720, Codecs.H264, 60, false, 216_000_000),
        new(720, Codecs.Vp9, 30, false, 200_000_000),
        new(480, Codecs.H264, 30, false, 40_000_000),
        new(480, Codecs.Av1, 30, false, 56_000_000),
    ];

    private static string? Picked(int wanted, DownloadRules? rules = null, params string[] playable)
        => (rules ?? DownloadRules.Any).Pick(Offered, wanted, playable.Length > 0 ? playable : [Codecs.H264]) is { } o ? $"{o.Quality} {o.Codec} {o.Fps}" : null;

    [Fact]
    public void Without_a_pick_it_is_the_wanted_quality_in_H264_at_30_frames()
    {
        Assert.Equal("720 h264 30", Picked(720));
        Assert.Equal("1080 h264 60", Picked(1080));   // there is nothing slower
        Assert.Equal("2160 vp9 60", Picked(2160));   // the quality before the format
        Assert.Equal("720 h264 30", Picked(600));   // the next larger
        Assert.Equal("2160 vp9 60", Picked(4320));   // the largest there is
    }

    [Fact]
    public void The_download_settings_leave_formats_qualities_and_sizes_out()
    {
        var any = DownloadRules.Any;
        Assert.Equal("720 h264 30", Picked(1080, any with { MaxQuality = 720 }));
        Assert.Equal("720 vp9 30", Picked(720, any with { Codecs = [Codecs.Vp9, Codecs.Av1] }));
        Assert.Equal("480 h264 30", Picked(1080, any with { MaxBytes = 100_000_000 }));
        Assert.Null(Picked(720, any with { MaxBytes = 1_000_000 }));
        Assert.Null(Picked(720, any with { Codecs = [Codecs.Av1], MaxQuality = 360 }));
    }

    [Fact]
    public void Resolutions_below_the_smallest_set_are_neither_listed_nor_picked()
    {
        var rules = DownloadRules.Any with { MinQuality = 720 };
        Assert.Equal([2160, 1080, 1080, 720, 720, 720], rules.Listed(Offered).Select(o => o.Quality));
        Assert.Equal("720 h264 30", Picked(360, rules));
        Assert.Null(Picked(360, rules with { Codecs = [Codecs.Av1], MaxQuality = 1080, MaxBytes = 100_000_000 }));
        // a smallest above the largest let does not leave everything out
        Assert.Equal("480 h264 30", Picked(1080, rules with { MaxQuality = 480 }));
        Assert.Equal(Offered.Length, DownloadRules.Any.Listed(Offered).Count());
    }

    [Fact]
    public void The_preferred_resolution_is_asked_for_up_to_the_largest_allowed()
    {
        Assert.Equal(720, DownloadRules.Any.PreferredQuality);
        var rules = DownloadRules.Any with { PreferredQuality = 1080, MaxQuality = 720 };
        // the picker takes what it is asked for, no more than is allowed
        Assert.Equal("720 h264 30", Picked(rules.PreferredQuality, rules));
        Assert.Equal("1080 h264 60", Picked(rules.PreferredQuality, DownloadRules.Any with { PreferredQuality = 1080 }));
    }

    [Fact]
    public void The_preferred_format_comes_before_the_preferred_frame_rate()
    {
        var av1First = DownloadRules.Any with { Codecs = Codecs.InOrder(DownloadRules.Any.Codecs, "av1, h264") };
        Assert.Equal([Codecs.Av1, Codecs.H264, Codecs.Vp9], av1First.Codecs);
        DownloadOption[] offered =
        [
            new(720, Codecs.H264, 30, false, null),
            new(720, Codecs.H264, 60, false, null),
            new(720, Codecs.Av1, 60, false, null),
        ];
        string[] both = [Codecs.H264, Codecs.Av1];
        Assert.Equal(offered[2], av1First.Pick(offered, 720, both));   // AV1 has no 30
        Assert.Equal(offered[0], av1First.Pick(offered, 720, [Codecs.H264]));   // AV1 would be transcoded
        Assert.Equal(offered[0], DownloadRules.Any.Pick(offered, 720, both));
        Assert.Equal(offered[1], (DownloadRules.Any with { PreferredFps = 60 }).Pick(offered, 720, both));
        Assert.Equal([offered[2], offered[0], offered[1]], av1First.Listed(offered));
    }

    [Theory]
    [InlineData(30, 60, 60)]   // nothing slower at that quality
    [InlineData(30, 50, 50)]
    [InlineData(60, 30, 30)]
    [InlineData(30, 24, 24)]
    [InlineData(60, 24, 24)]
    [InlineData(60, 25, 25)]
    public void A_quality_that_has_no_file_at_the_preferred_rate_is_taken_at_the_rate_it_has(int preferred, int there, int taken)
    {
        // other qualities at the preferred rate do not draw the pick to them
        DownloadOption[] offered = [new(1080, Codecs.H264, preferred, false, null), new(720, Codecs.H264, there, false, null), new(480, Codecs.H264, preferred, false, null)];
        Assert.Equal(taken, (DownloadRules.Any with { PreferredFps = preferred }).Pick(offered, 720, [Codecs.H264])!.Fps);
    }

    [Fact]
    public async Task A_picked_file_is_asked_for_as_it_is_and_joins_only_its_like()
    {
        var (_, downloader) = Made();
        using var _ = downloader;
        DownloadJob Pick(DownloadOption option) => downloader.Keep(Id, "A video", new DownloadWish(option.Quality, DownloadRules.Any, [], option));
        var first = Pick(Offered[3]);

        Assert.Same(first, Pick(Offered[3] with { }));
        Assert.NotSame(first, Pick(Offered[4]));   // the same quality at 60 frames
        Assert.NotSame(first, Pick(Offered[6]));
        Assert.Equal(3, downloader.Running.Count);

        // each starts a moment later
        for (var i = 0; i < 500 && _ytdlp.Downloads.Count < 3; i++) await Task.Delay(10);
        var asked = _ytdlp.Downloads.Single(d => d.Quality == 720 && d.HighFps);
        Assert.Equal(Codecs.H264, asked.Codec);
        await downloader.StopAsync(Id, default);
    }

    [Fact]
    public async Task A_download_larger_than_allowed_is_given_up_when_its_size_shows()
    {
        _ytdlp.Download = async (_, progress, token) =>
        {
            progress(new DownloadStep(0, 900_000_000));
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        var (_, downloader) = Made();
        using var _ = downloader;
        // YouTube named no size beforehand
        var wish = new DownloadWish(720, DownloadRules.Any with { MaxBytes = 500_000_000 }, [Codecs.H264], Offered: [new(720, Codecs.H264, 30, false, null)]);
        var error = await Assert.ThrowsAsync<Jellyfin.Plugin.YouTube.YtDlp.ToolError>(() => downloader.Keep(Id, "A video", wish).Result);
        Assert.Contains("more than the download settings allow", error.Message);
    }

    [Fact]
    public async Task Nothing_is_run_when_the_settings_allow_none_of_what_there_is()
    {
        var (_, downloader) = Made();
        using var _ = downloader;
        var wish = new DownloadWish(720, DownloadRules.Any with { MaxQuality = 360 }, [Codecs.H264], Offered: Offered);
        var error = await Assert.ThrowsAsync<Jellyfin.Plugin.YouTube.YtDlp.ToolError>(() => downloader.Keep(Id, "A video", wish).Result);
        Assert.Contains("allow none", error.Message);
        Assert.Empty(_ytdlp.Downloads);
    }

    [Fact]
    public void What_can_be_downloaded_is_noted_with_the_media_info_and_read_back_after_a_restart()
    {
        var folder = new PluginFolder(_root);
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var resolved = CheckTests.Answer(best: 1080) with { Downloadable = Offered };
        new CheckStore(folder).Learn(Id, resolved, null, now);

        var check = new CheckStore(folder).Get(Id)!;
        Assert.Equal(Offered, check.Downloads);
        Assert.True(check.KnowsDownloads(now.AddDays(30)));
        // checks of earlier versions say nothing about it
        Assert.False((check with { Downloads = null }).KnowsDownloads(now));
        // read soon after the video came out: YouTube may have more by now
        var early = check with { Published = now.AddHours(-2) };
        Assert.True(early.KnowsDownloads(now.AddMinutes(30)));
        Assert.False(early.KnowsDownloads(now.AddHours(2)));
        Assert.True((check with { Published = now.AddDays(-3) }).KnowsDownloads(now.AddHours(2)));
    }

    [Fact]
    public async Task Stopping_ends_the_download_without_calling_it_failed_and_keeps_what_is_here()
    {
        var (store, downloader) = Made();
        using var _ = downloader;
        var file = Path.Combine(_root, "made.mp4");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(file, "video");
        store.Add(Id, "A video", 360, "avc1", file);

        var job = downloader.Keep(Id, "A video", new DownloadWish(1080, DownloadRules.Any, [Codecs.H264], Offered[1]));
        await downloader.StopAsync(Id, default);

        Assert.True(job.Result.IsCompleted);
        Assert.Empty(downloader.Running);
        Assert.Null(downloader.Failure(Id));
        Assert.NotNull(store.Find(Id, 360));
    }
}
