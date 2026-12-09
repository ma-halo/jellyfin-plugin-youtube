using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class VideoIndexTests : IDisposable
{
    private const string New = "aaaaaaaaaaa", Old = "bbbbbbbbbbb", Found = "ddddddddddd", Live = "liveliveliv";
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid(), Gone = Guid.NewGuid();
    private static readonly HashSet<Guid> Existing = [Alice, Bob];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-index-" + Guid.NewGuid().ToString("N"));
    private readonly FakeYtDlp _ytdlp = new();
    private bool _checking = true;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Video Recording(string id, int daysAgo, string? channel = null)
        => new(id, "Title " + id, 60, Now.AddDays(-daysAgo), null, "https://i.ytimg.com/x.jpg", channel);

    private async Task<(VideoIndex Index, CheckStore Checks, DownloadStore Store, Downloader Downloader)> MadeAsync()
    {
        var folder = new PluginFolder(_root);
        PluginFolder.Save(Path.Combine(folder.Feeds, ServiceTests.Channel + ".json"), new Feed(
            ServiceTests.Channel, "Creator", null, [Recording(Old, 5), Recording(New, 1)],
            [new Video(Live, "On air", null, null, "is_live", "https://i.ytimg.com/x.jpg")], Now, Now, null));
        var users = new UserStore(folder);
        foreach (var user in new[] { Alice, Gone })
            await users.UpdateAsync(user, u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        var searches = new SearchStore(folder);
        await searches.UpdateAsync(Bob, d => d.Record("q", [Recording(Found, 3, "Someone"), Recording(New, 1, "Creator")], () => new HashSet<string>(), DateTimeOffset.UtcNow), default);
        var checks = new CheckStore(folder);
        var store = new DownloadStore(folder);
        var downloader = new Downloader(_ytdlp, store, NullLogger<Downloader>.Instance, _ => 100_000_000_000,
            (_, _) => Task.FromResult(FakeStreams.Files(1080)));
        var index = new VideoIndex(
            users, new CreatorFeeds(folder, _ytdlp, NullLogger<CreatorFeeds>.Instance), searches, checks, store, downloader,
            () => new PlayPreferences(720, false, true, 1080, true, [Codecs.H264]),
            () => new CheckSettings(_checking, TimeSpan.FromSeconds(30), 30));
        return (index, checks, store, downloader);
    }

    [Fact]
    public async Task Each_video_is_listed_once_with_everyone_who_has_it()
    {
        var made = await MadeAsync();
        var all = made.Index.All(Existing);
        Assert.Equal([Live, New, Found, Old], all.Select(v => v.Video.Id));   // live first, then the newest
        Assert.Equal([new Holder(Alice, true, false), new Holder(Bob, false, true)], all[1].Holders.OrderByDescending(h => h.Follows));
        Assert.Equal(("Someone", false), (all[2].Creator, all[2].Holders.Single().Follows));
        Assert.DoesNotContain(all.SelectMany(v => v.Holders), h => h.User == Gone);
    }

    [Fact]
    public async Task The_check_of_each_video_is_summed_up()
    {
        var made = await MadeAsync();
        var all = made.Index.All(Existing).ToDictionary(v => v.Video.Id);
        Assert.Equal(Checked.Live, made.Index.Check(all[Live]).State);
        Assert.Equal(Checked.Waiting, made.Index.Check(all[Old]).State);
        Assert.Equal((Checked.No, "Search results are checked when played"), (made.Index.Check(all[Found]).State, made.Index.Check(all[Found]).Words));
        _checking = false;
        Assert.Equal(Checked.No, made.Index.Check(all[Old]).State);

        made.Checks.Learn(New, CheckTests.Answer(), new FileTest(Codecs.H264, 1080, true, null), Now);
        Assert.Equal((Checked.Yes, "Can be streamed: 1080p H.264", Now), (made.Index.Check(all[New]).State, made.Index.Check(all[New]).Words, made.Index.Check(all[New]).At));
        made.Checks.Failed(Old, "private", Now);
        Assert.Equal(Checked.Retrying, made.Index.Check(all[Old]).State);
        made.Checks.Failed(Old, "private", Now);
        made.Checks.Failed(Old, "private", Now);
        Assert.Equal(Checked.Failed, made.Index.Check(all[Old]).State);
    }

    [Fact]
    public async Task A_download_asked_for_here_runs_without_anyone_waiting_and_shows_its_end()
    {
        var made = await MadeAsync();
        var listed = made.Index.All(Existing).First(v => v.Video.Id == New);
        made.Checks.Learn(New, CheckTests.Answer(best: 480), null, Now);
        var finish = new TaskCompletionSource<Downloaded>();
        _ytdlp.Download = (_, _, _) => finish.Task;

        var job = made.Index.Fetch(listed);
        Assert.Equal(480, job.Quality);   // no better than YouTube has it
        Assert.Equal(Downloading.Running, made.Index.Download(New).State);
        // a player that joins and gives up does not stop it
        var player = made.Downloader.Join(New, "t", new DownloadWish(360, DownloadRules.Any, [Codecs.H264]), Alice);
        made.Downloader.Leave(player, Alice);
        Assert.Same(job, player);
        Assert.False(job.Result.IsCompleted);

        finish.SetException(new ToolError("yt-dlp: no luck"));
        await Assert.ThrowsAsync<ToolError>(() => job.Result);
        Assert.Equal((Downloading.Failed, "yt-dlp: no luck"), (made.Index.Download(New).State, made.Index.Download(New).Error));

        // another try clears the old failure; stopping it is no failure
        _ytdlp.Download = async (_, _, stop) => { await Task.Delay(Timeout.Infinite, stop); throw new InvalidOperationException(); };
        var again = made.Index.Fetch(listed);
        Assert.Equal(Downloading.Running, made.Index.Download(New).State);
        made.Downloader.Stop(New);
        await Assert.ThrowsAsync<ToolError>(() => again.Result);
        Assert.Equal(Downloading.No, made.Index.Download(New).State);

        var file = Path.Combine(_root, "video.mp4");
        File.WriteAllText(file, "video");
        made.Store.Add(New, "t", 480, "avc1", file);
        Assert.Equal((Downloading.Yes, 480), (made.Index.Download(New).State, made.Index.Download(New).Quality));
    }

    [Fact]
    public async Task A_download_without_a_pick_is_of_the_preferred_resolution_no_better_than_the_video_has()
    {
        var made = await MadeAsync();
        var video = made.Index.All(Existing).First(v => v.Video.Id == New).Video;
        made.Checks.Learn(New, CheckTests.Answer(best: 2160), null, Now);
        _ytdlp.Download = async (_, _, stop) => { await Task.Delay(Timeout.Infinite, stop); throw new InvalidOperationException(); };
        // what the viewer wants to play is another matter than what is downloaded by itself
        var job = made.Index.Fetch(video, new PlayPreferences(360, false, true, 1440, true, [Codecs.H264])
        {
            Downloads = DownloadRules.Any with { PreferredQuality = 1080 },
        });
        Assert.Equal(1080, job.Quality);
        made.Downloader.Stop(New);
        await Assert.ThrowsAsync<ToolError>(() => job.Result);
        Assert.Equal(480, made.Index.Wanted(New, new PlayPreferences(360, false, true, 1440, true, [Codecs.H264]) { Downloads = DownloadRules.Any with { PreferredQuality = 480 } }));
        made.Checks.Learn(New, CheckTests.Answer(best: 360), null, Now);
        Assert.Equal(360, made.Index.Wanted(New, new PlayPreferences(1080, false, true, 1440, true, [Codecs.H264])));
    }
}
