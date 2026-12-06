using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Tasks;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class ScheduleTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-schedule-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Schedule Wanted(PluginConfiguration settings, string key) => Schedules.Wanted(settings).Single(s => s.Key == key);

    private static TaskTriggerInfo Every(TimeSpan interval) => new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = interval.Ticks };

    [Fact]
    public void The_settings_say_how_often_each_task_runs()
    {
        var settings = new PluginConfiguration { VideoCheckMinutes = 120, LiveCheckMinutes = 1, CheckVideos = false, DownloadKeepDays = 0 };
        Assert.Equal(TimeSpan.FromMinutes(120), Wanted(settings, Schedules.NewVideos).Every);
        Assert.Equal(TimeSpan.FromMinutes(2), Wanted(settings, Schedules.LiveStreams).Every);
        Assert.Null(Wanted(settings, Schedules.VideoChecks).Every);
        Assert.Null(Wanted(settings, Schedules.OldDownloads).Every);

        settings.ShowLiveNow = false;
        Assert.Null(Wanted(settings, Schedules.LiveStreams).Every);
    }

    [Fact]
    public void A_task_changed_by_hand_is_set_back_and_one_that_agrees_is_left_alone()
    {
        var ten = TimeSpan.FromMinutes(10);
        var exact = new Schedule(Schedules.LiveStreams, ten, Exact: true);
        Assert.Null(Schedules.Change(exact, [Every(ten)]));
        Assert.Equal(ten.Ticks, Schedules.Change(exact, [Every(TimeSpan.FromHours(5))])!.Single().IntervalTicks);
        Assert.Single(Schedules.Change(exact, [])!);
        Assert.Single(Schedules.Change(exact, [Every(ten), new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger }])!);

        // switched off: no triggers; switched on without an interval of its own: an administrator's interval stays
        Assert.Empty(Schedules.Change(exact with { Every = null }, [Every(ten)])!);
        Assert.Null(Schedules.Change(exact with { Every = null }, []));
        var either = new Schedule(Schedules.VideoChecks, ten, Exact: false);
        Assert.Null(Schedules.Change(either, [Every(TimeSpan.FromHours(5))]));
        Assert.Single(Schedules.Change(either, [])!);
    }

    [Fact]
    public async Task Each_check_reads_its_own_tab()
    {
        var folder = new PluginFolder(_root);
        var users = new UserStore(folder);
        await users.UpdateAsync(User, u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        var read = new List<string>();
        var ytdlp = new FakeYtDlp
        {
            Listing = url =>
            {
                read.Add(url[(url.LastIndexOf('/') + 1)..]);
                return new Listing(ServiceTests.Channel, "Creator", null, []);
            },
        };
        var settings = new PluginConfiguration();
        var changes = 0;
        var checks = new CreatorChecks(
            users, new CreatorFeeds(folder, ytdlp, NullLogger<CreatorFeeds>.Instance), () => new HashSet<Guid> { User }, () => settings, () => true,
            () => changes++);

        async Task<List<string>> Reads(Func<Task> check)
        {
            read.Clear();
            await check();
            return read.Order().ToList();
        }

        // never read: both, whichever asks first
        Assert.Equal(["streams", "videos"], await Reads(() => checks.FirstReadAsync(default)));
        Assert.Empty(await Reads(() => checks.FirstReadAsync(default)));
        Assert.Empty(await Reads(() => checks.CatchUpAsync(default)));
        Assert.Equal(["videos"], await Reads(() => checks.NewVideosAsync(null, default)));
        Assert.Equal(["streams"], await Reads(() => checks.LiveStreamsAsync(null, default)));

        settings.ShowLiveNow = false;
        Assert.Empty(await Reads(() => checks.LiveStreamsAsync(null, default)));
        Assert.Equal(["streams", "videos"], await Reads(() => checks.NewVideosAsync(null, default)));
        Assert.Equal(0, changes);   // nothing appeared
    }
}
