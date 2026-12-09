using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

/// <summary>The newest videos of the channels for everyone, downloaded by themselves.</summary>
public sealed class AutoDownloadTests : IDisposable
{
    private const string Channel = ServiceTests.Channel;
    private const string Newest = "aaaaaaaaaaa", Middle = "bbbbbbbbbbb", Oldest = "ccccccccccc";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-auto-" + Guid.NewGuid().ToString("N"));
    private readonly FakeYtDlp _ytdlp = new();
    private readonly UserStore _users;
    private readonly CreatorFeeds _feeds;
    private readonly DownloadStore _downloads;
    private readonly Downloader _downloader;
    private readonly AutoDownloads _auto;
    private IReadOnlySet<Guid> _audience = new HashSet<Guid>();
    private AutoDownloadSettings _settings = new(true, 2, 30);
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public AutoDownloadTests()
    {
        var folder = new PluginFolder(_root);
        _users = new UserStore(folder);
        _feeds = new CreatorFeeds(folder, _ytdlp, NullLogger<CreatorFeeds>.Instance);
        _downloads = new DownloadStore(folder, () => _now);
        _downloader = new Downloader(_ytdlp, _downloads, NullLogger<Downloader>.Instance, _ => long.MaxValue,
            offered: (_, _) => Task.FromResult<IReadOnlyList<DownloadOption>>(
                [new DownloadOption(1080, Codecs.H264, 30, false, 10), new DownloadOption(720, Codecs.H264, 30, false, 5)]));
        _auto = new AutoDownloads(_users, _feeds, _downloads, _downloader, () => _settings,
            () => new PlayPreferences(1080, false, true, 1080, true, [Codecs.H264]), () => true,
            NullLogger<AutoDownloads>.Instance, () => _now, () => _audience);
        _ytdlp.Download = Succeed;
        _ytdlp.Listing = url => new Listing(Channel, "Creator", null, url.EndsWith("/videos", StringComparison.Ordinal)
            ? [Video(Newest, 1), Video(Middle, 2), Video(Oldest, 3)]
            : []);
    }

    public void Dispose()
    {
        _downloader.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Video Video(string id, int daysOld)
        => new(id, id, 60, DateTimeOffset.UtcNow.AddDays(-daysOld), null, "https://i.ytimg.com/x.jpg");

    private static Task<Downloaded> Succeed(DownloadRequest request, Action<DownloadStep> progress, CancellationToken cancellationToken)
    {
        var file = Path.Combine(request.Folder, "video.mp4");
        File.WriteAllText(file, "film");
        return Task.FromResult(new Downloaded(file, null, request.Quality, "avc1", 30));
    }

    private async Task Add(int? count = null)
    {
        _users.Global.Update(_ => [new GlobalCreator(Channel, "Creator", null, Download: count)]);
        await _feeds.GetAsync(Channel, 30, default);
    }

    private Task Run() => _auto.RunAsync(new Progress<double>(), default);

    private IEnumerable<string> Here => _downloads.All().Select(d => d.VideoId).Order();

    [Fact]
    public async Task The_newest_are_downloaded_no_better_than_asked_and_only_once()
    {
        await Add();
        await Run();
        Assert.Equal([Newest, Middle], Here);
        Assert.All(_ytdlp.Downloads, d => Assert.Equal(720, d.Quality));
        Assert.Equal(new ChannelDownloads(2, 2, null), _auto.Of(_users.Global.All()[0]));

        Assert.Empty(_auto.Pending());
        await Run();
        Assert.Equal(2, _ytdlp.Downloads.Count);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(50, 3)]
    public async Task A_channels_own_number_goes_before_the_servers(int? count, int expected)
    {
        await Add(count);
        Assert.Equal(expected, _auto.Pending().Count);
    }

    private static readonly Guid Fan = Guid.NewGuid(), Shut = Guid.NewGuid();

    private async Task Follow(Guid user)
    {
        await _users.UpdateAsync(user, d => d with { Creators = [new Creator(Channel, "Creator", null)] }, default);
        await _feeds.GetAsync(Channel, 30, default);
    }

    [Fact]
    public async Task The_channels_users_follow_are_downloaded_when_that_is_on_most_recent_first()
    {
        await Follow(Fan);
        _audience = new HashSet<Guid> { Fan };
        Assert.Empty(_auto.Pending());   // off

        _settings = _settings with { Followed = true, FollowedCount = 2 };
        Assert.Equal([Newest, Middle], _auto.Pending().Select(v => v.Id));

        _settings = _settings with { FollowedCount = 1 };
        await Run();
        Assert.Equal([Newest], Here);
        // as asked for: the preferred quality, the first of the formats let
        Assert.All(_ytdlp.Downloads, d => Assert.Equal((720, "h264"), (d.Quality, d.Codec == "h264" ? "h264" : d.Codec)));

        _settings = _settings with { FollowedCount = 0 };
        Assert.Empty(_auto.Pending());
    }

    [Fact]
    public async Task Only_what_users_the_plugin_lets_in_follow_counts_and_the_channels_own_number_goes_before()
    {
        _settings = _settings with { Followed = true, FollowedCount = 3 };
        await Follow(Fan);
        _audience = new HashSet<Guid> { Shut };   // the follower is not let in
        Assert.Empty(_auto.Pending());

        _audience = new HashSet<Guid> { Fan, Shut };
        Assert.Equal(3, _auto.Pending().Count);

        // a channel for everyone keeps its own number, whatever followers it has
        await Add(count: 1);
        Assert.Equal([Newest], _auto.Pending().Select(v => v.Id));

        // not while downloading is off
        _settings = _settings with { Allowed = false };
        Assert.Empty(_auto.Pending());
    }

    [Fact]
    public async Task The_cleanup_keeps_the_newest_of_followed_channels_too()
    {
        _settings = _settings with { Followed = true, FollowedCount = 1 };
        await Follow(Fan);
        _audience = new HashSet<Guid> { Fan };
        await Run();
        _now += TimeSpan.FromDays(30);
        Assert.Equal(0, _auto.RemoveUnwatched(TimeSpan.FromDays(7)));
        _settings = _settings with { Followed = false };
        Assert.Equal(1, _auto.RemoveUnwatched(TimeSpan.FromDays(7)));
    }

    [Fact]
    public async Task Nothing_is_downloaded_for_a_disabled_channel_or_while_downloading_is_off()
    {
        await Add();
        _users.Global.Update(list => [list[0] with { Disabled = true }]);
        Assert.Empty(_auto.Pending());

        _users.Global.Update(list => [list[0] with { Disabled = false }]);
        _settings = _settings with { Allowed = false };
        Assert.Empty(_auto.Pending());
    }

    [Fact]
    public async Task The_cleanup_leaves_the_newest_and_takes_what_dropped_out()
    {
        await Add();
        await Run();
        _now += TimeSpan.FromDays(30);
        Assert.Equal(0, _auto.RemoveUnwatched(TimeSpan.FromDays(7)));

        await Add(count: 1);
        Assert.Equal(1, _auto.RemoveUnwatched(TimeSpan.FromDays(7)));
        Assert.Equal([Newest], Here);

        // while the list cannot be read, what is to stay is not known
        File.WriteAllText(_users.Global.File, "cut");
        _users.Reload();
        Assert.Equal(0, _auto.RemoveUnwatched(TimeSpan.FromDays(7)));
    }

    [Fact]
    public async Task A_video_that_fails_waits_and_the_others_are_still_downloaded()
    {
        _ytdlp.Download = (request, progress, token) => request.VideoId == Newest
            ? Task.FromException<Downloaded>(new ToolError("yt-dlp: members only"))
            : Succeed(request, progress, token);
        await Add();
        await Run();
        Assert.Equal([Middle], Here);
        Assert.Equal(new ChannelDownloads(2, 1, "yt-dlp: members only"), _auto.Of(_users.Global.All()[0]));
        Assert.Empty(_auto.Pending());

        _now += TimeSpan.FromHours(2);
        Assert.Equal([Newest], _auto.Pending().Select(v => v.Id));
    }

    [Fact]
    public async Task When_YouTube_asks_whether_this_is_a_bot_everything_rests()
    {
        _ytdlp.Download = (_, _, _) => Task.FromException<Downloaded>(new ToolError("Sign in to confirm you're not a bot"));
        await Add();
        await Run();
        Assert.Single(_ytdlp.Downloads);
        Assert.Empty(_auto.Pending());
        _now += TimeSpan.FromHours(1);
        Assert.Equal(2, _auto.Pending().Count);
    }

    [Fact]
    public async Task Stopping_the_task_stops_the_download_and_it_is_not_started_again_at_once()
    {
        var started = new TaskCompletionSource();
        _ytdlp.Download = async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        await Add();
        using var stop = new CancellationTokenSource();
        var run = _auto.RunAsync(new Progress<double>(), stop.Token);
        await started.Task;
        var job = Assert.Single(_downloader.Running);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await Assert.ThrowsAsync<ToolError>(() => job.Result);
        Assert.Empty(_auto.Pending());
    }

    [Fact]
    public async Task A_channels_number_is_kept_and_has_limits()
    {
        await Add();
        var library = new MyLibrary(_users, _feeds, _ytdlp, () => 5, () => { });
        library.DownloadForEveryone(Channel, 5);
        Assert.Equal(5, new GlobalCreators(new PluginFolder(_root)).All()[0].Download);
        library.DownloadForEveryone(Channel, null);
        Assert.Null(_users.Global.All()[0].Download);
        Assert.Equal(422, Assert.Throws<Refusal>(() => library.DownloadForEveryone(Channel, -1)).Status);
        Assert.Equal(422, Assert.Throws<Refusal>(() => library.DownloadForEveryone(Channel, 201)).Status);
        Assert.Equal(404, Assert.Throws<Refusal>(() => library.DownloadForEveryone("UCbbbbbbbbbbbbbbbbbbbbbb", 1)).Status);
    }
}
