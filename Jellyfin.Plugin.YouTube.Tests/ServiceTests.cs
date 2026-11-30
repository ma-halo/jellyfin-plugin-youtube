using System.Net;
using System.Text;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Google;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

internal sealed class FakeYtDlp : IYtDlp
{
    public int Resolves;
    public Func<string, Listing> Listing { get; set; } = _ => new Listing(ServiceTests.Channel, "Creator", null, []);
    public bool Live { get; set; }
    public bool Mp4 { get; set; }
    public List<bool> AskedForMp4 { get; } = [];

    public Task<Listing> ListAsync(string tabUrl, int limit, CancellationToken cancellationToken) => Task.FromResult(Listing(tabUrl));

    public Func<string, CancellationToken, Task<IReadOnlyList<Video>>> Search { get; set; } = (_, _) => Task.FromResult<IReadOnlyList<Video>>([]);
    public List<string> Searched { get; } = [];

    public Task<IReadOnlyList<Video>> SearchAsync(string query, int count, CancellationToken cancellationToken)
    {
        lock (Searched) Searched.Add(query);
        return Search(query, cancellationToken);
    }

    public Func<DownloadRequest, Action<DownloadStep>, CancellationToken, Task<Downloaded>> Download { get; set; }
        = (_, _, _) => Task.FromException<Downloaded>(new ToolError("yt-dlp: nothing to download"));
    public List<DownloadRequest> Downloads { get; } = [];

    public Task<Downloaded> DownloadAsync(DownloadRequest request, Action<DownloadStep> progress, CancellationToken cancellationToken)
    {
        lock (Downloads) Downloads.Add(request);
        return Download(request, progress, cancellationToken);
    }

    public DateTimeOffset? AvailableAt { get; set; }
    public Func<string?>? ProxyId { get; set; }

    public Task<CookieTest> TestCookieAsync(string cookieId, CancellationToken cancellationToken)
        => Task.FromResult(new CookieTest(true, true, "fine"));

    public Task<Resolved> ResolveAsync(
        string videoId, int maxHeight, IReadOnlyList<string> mp4Codecs, IReadOnlyList<string> subtitleLanguages, CancellationToken cancellationToken)
    {
        var mp4 = mp4Codecs.Count > 0;
        var n = Interlocked.Increment(ref Resolves);
        AskedForMp4.Add(mp4);
        var headers = new Dictionary<string, string>();
        var file = Mp4 && mp4;
        return Task.FromResult(new Resolved(Live, new Rendition($"https://m.googlevideo.com/{n}/v.{(file ? "mp4" : "m3u8")}", headers, "avc1"),
            file ? new Rendition($"https://m.googlevideo.com/{n}/a.mp4", headers, "mp4a") : null, 640, 360, 30, 1_000_000,
            DateTimeOffset.UtcNow.AddHours(6), file) { AvailableAt = AvailableAt, ProxyId = ProxyId?.Invoke() });
    }
}

/// <summary>Answers requests from a function, and remembers them.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
{
    public List<string> Asked { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Asked) Asked.Add(request.RequestUri!.AbsoluteUri);
        var (status, body) = answer(request);
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8), RequestMessage = request };
        if ((int)status is >= 300 and < 400) response.Headers.Location = new Uri(body);
        return Task.FromResult(response);
    }
}

public sealed class ServiceTests : IDisposable
{
    internal const string Channel = "UCLA_DiR1FfKNvjuUpBHmylQ";
    private static readonly Guid User = Guid.NewGuid();
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-test-" + Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private static string Media(int resolve) => "#EXTM3U\n#EXTINF:5,\nhttps://r.googlevideo.com/" + resolve + "/0\n#EXTINF:5,\nhttps://r.googlevideo.com/" + resolve + "/1\n#EXT-X-ENDLIST\n";

    private static StreamService Streams(FakeYtDlp ytdlp, FakeHttp http)
        => new(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), http, NullLogger<StreamService>.Instance);

    [Fact]
    public async Task Players_are_served_from_one_resolve_and_a_refused_address_is_renewed()
    {
        var ytdlp = new FakeYtDlp();
        var refuseFirst = true;
        var http = new FakeHttp(request =>
        {
            var url = request.RequestUri!.AbsolutePath;
            if (url.EndsWith(".m3u8", StringComparison.Ordinal)) return (HttpStatusCode.OK, Media(int.Parse(url.Split('/')[1], null)));
            if (url == "/1/1" && refuseFirst) return (HttpStatusCode.Forbidden, string.Empty);
            return (HttpStatusCode.OK, "bytes of " + url);
        });
        using var streams = Streams(ytdlp, http);
        var ticket = new Ticket(User, "aqz-KE-bpKQ", false);

        await streams.MasterAsync(ticket, default);
        Assert.Contains("v/1.ts", await streams.PlaylistAsync(ticket, "v", default));
        using (var first = await streams.SegmentAsync(ticket, "s", "v", 0, default))
            Assert.Equal("bytes of /1/0", await first.Content.ReadAsStringAsync());
        Assert.Equal(1, ytdlp.Resolves);

        using (var second = await streams.SegmentAsync(ticket, "s", "v", 1, default))
            Assert.Equal("bytes of /2/1", await second.Content.ReadAsStringAsync());
        Assert.Equal(2, ytdlp.Resolves);

        Assert.Equal(404, (await Assert.ThrowsAsync<StreamError>(() => streams.SegmentAsync(ticket, "s", "v", 9, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<StreamError>(() => streams.PlaylistAsync(ticket, "a", default))).Status);
    }

    [Fact]
    public async Task A_redirect_away_from_youtube_is_not_followed()
    {
        var http = new FakeHttp(_ => (HttpStatusCode.Redirect, "https://internal.example/secret"));
        using var streams = Streams(new FakeYtDlp(), http);
        await Assert.ThrowsAsync<StreamError>(() => streams.PlaylistAsync(new Ticket(User, "aqz-KE-bpKQ", false), "v", default));
        Assert.Single(http.Asked);
    }

    [Fact]
    public void Paused_means_every_player_of_it_has_paused()
    {
        var watcher = new PlaybackWatcher(null!);
        Assert.False(watcher.IsPaused(User, "a"));
        watcher.Report("one", User, "a", paused: true);
        Assert.True(watcher.IsPaused(User, "a"));
        watcher.Report("two", User, "a", paused: false);
        Assert.False(watcher.IsPaused(User, "a"));
        watcher.Forget("two");
        Assert.True(watcher.IsPaused(User, "a"));
        Assert.False(watcher.IsPaused(Guid.NewGuid(), "a"));
    }

    [Fact]
    public async Task A_failed_read_keeps_what_was_known()
    {
        var fail = false;
        var ytdlp = new FakeYtDlp
        {
            Listing = url => fail ? throw new ToolError("yt-dlp: no answer")
                : url.EndsWith("/videos", StringComparison.Ordinal)
                    ? new Listing(Channel, "Creator", null, [new Video("aaaaaaaaaaa", "One", 10, null, null, "t")])
                    : throw new ToolError("yt-dlp: This channel does not have a streams tab"),
        };
        var feeds = new CreatorFeeds(_folder, ytdlp, NullLogger<CreatorFeeds>.Instance);
        var read = await feeds.GetAsync(Channel, 10, default);
        Assert.Single(read.Recordings);
        var revision = feeds.Revision(Channel);

        fail = true;
        var after = await feeds.RefreshAsync(Channel, TimeSpan.Zero, TimeSpan.Zero, 10, default);
        Assert.Single(after.Recordings);
        Assert.NotNull(after.Error);
        Assert.Equal(revision, feeds.Revision(Channel));

        // and it survives a restart; a creator never read throws instead of listing nothing
        var restarted = new CreatorFeeds(_folder, ytdlp, NullLogger<CreatorFeeds>.Instance);
        Assert.Single((await restarted.GetAsync(Channel, 10, default)).Recordings);
        await Assert.ThrowsAsync<ToolError>(() => restarted.GetAsync("UCxxxxxxxxxxxxxxxxxxxxxx", 10, default));
    }

    [Fact]
    public async Task A_sign_in_is_kept_when_the_subscriptions_cannot_be_listed()
    {
        var now = DateTimeOffset.UtcNow;
        var enabled = false;
        var http = new FakeHttp(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/device/code", StringComparison.Ordinal))
                return (HttpStatusCode.OK, """{"device_code":"secret","user_code":"ABCD","verification_url":"https://www.google.com/device","expires_in":600,"interval":1}""");
            if (url.EndsWith("/token", StringComparison.Ordinal)) return (HttpStatusCode.OK, """{"access_token":"a","refresh_token":"r"}""");
            if (!enabled) return (HttpStatusCode.Forbidden, """{"error":{"message":"YouTube Data API v3 is disabled"}}""");
            return url.Contains("/subscriptions", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, """{"items":[{"snippet":{"title":"Creator","resourceId":{"channelId":"CHANNEL"}}}]}""".Replace("CHANNEL", Channel, StringComparison.Ordinal))
                : (HttpStatusCode.OK, """{"items":[{"snippet":{"title":"Me"}}]}""");
        });
        var users = new UserStore(_folder);
        var feeds = new CreatorFeeds(_folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance);
        var google = new GoogleClient(new HttpClient(http), new GoogleAddresses("https://oauth.test", "https://api.test"));
        var mine = new MyLibrary(users, feeds, new FakeYtDlp(), google, () => new GoogleApp("id", "secret"), () => 5, () => { }, () => now);

        await mine.StartSignInAsync(User, default);
        now = now.AddSeconds(2);
        var error = await Assert.ThrowsAsync<GoogleError>(() => mine.PollSignInAsync(User, default));
        Assert.Contains("YouTube Data API v3 is disabled", error.Message);
        Assert.Contains("Refresh subscriptions", error.Message);
        Assert.Equal("r", users.Get(User).Google!.RefreshToken);

        enabled = true;
        var after = await mine.RefreshSubscriptionsAsync(User, default);
        Assert.Equal("Me", after.Google!.AccountName);
        Assert.Single(after.Google.Subscriptions);
    }

    [Fact]
    public async Task Google_sign_in_by_code_then_follow_and_disconnect()
    {
        var now = DateTimeOffset.UtcNow;
        var approved = false;
        var http = new FakeHttp(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/device/code", StringComparison.Ordinal))
                return (HttpStatusCode.OK, """{"device_code":"secret","user_code":"ABCD-EFGH","verification_url":"https://www.google.com/device","expires_in":600,"interval":5}""");
            if (url.EndsWith("/token", StringComparison.Ordinal))
                return approved ? (HttpStatusCode.OK, """{"access_token":"a","refresh_token":"r"}""") : (HttpStatusCode.PreconditionRequired, """{"error":"authorization_pending"}""");
            if (url.Contains("/subscriptions", StringComparison.Ordinal))
                return (HttpStatusCode.OK, """{"items":[{"snippet":{"title":"Creator","resourceId":{"channelId":"CHANNEL"}}}]}""".Replace("CHANNEL", Channel, StringComparison.Ordinal));
            return (HttpStatusCode.OK, """{"items":[{"snippet":{"title":"Me"}}]}""");
        });
        var users = new UserStore(_folder);
        var feeds = new CreatorFeeds(_folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance);
        var google = new GoogleClient(new HttpClient(http), new GoogleAddresses("https://oauth.test", "https://api.test"));
        var mine = new MyLibrary(users, feeds, new FakeYtDlp(), google, () => new GoogleApp("id", "secret"), () => 5, () => { }, () => now);

        var started = await mine.StartSignInAsync(User, default);
        Assert.Equal("ABCD-EFGH", started.UserCode);
        Assert.Equal(PollState.Pending, await mine.PollSignInAsync(User, default));
        Assert.Single(http.Asked);   // not before Google's interval

        now = now.AddSeconds(6);
        Assert.Equal(PollState.Pending, await mine.PollSignInAsync(User, default));
        approved = true;
        now = now.AddSeconds(6);
        Assert.Equal(PollState.Connected, await mine.PollSignInAsync(User, default));
        Assert.Equal("Me", users.Get(User).Google!.AccountName);
        Assert.Equal(PollState.Expired, await mine.PollSignInAsync(Guid.NewGuid(), default));

        await Assert.ThrowsAsync<Refusal>(() => mine.FollowSubscriptionsAsync(User, ["UCnotsubscribedtoxxxxxxx"], default));
        Assert.True((await mine.FollowSubscriptionsAsync(User, [Channel], default)).Follows(Channel));
        var gone = await mine.DisconnectAsync(User, default);
        Assert.Null(gone.Google);
        Assert.Empty(gone.Creators);
        Assert.Contains(http.Asked, u => u.EndsWith("/revoke", StringComparison.Ordinal));
    }
}

public class AvailabilityTests
{
    [Fact]
    public async Task Addresses_are_not_used_before_YouTube_answers_to_them()
    {
        var ytdlp = new FakeYtDlp { AvailableAt = DateTimeOffset.UtcNow.AddSeconds(1.5) };
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), new SocketsHttpHandler(), NullLogger<StreamService>.Instance);
        var began = DateTimeOffset.UtcNow;
        await Task.WhenAll(streams.ResolveAsync("aqz-KE-bpKQ", default), streams.ResolveAsync("aqz-KE-bpKQ", default));
        Assert.True(DateTimeOffset.UtcNow - began >= TimeSpan.FromSeconds(1.4), "did not wait");
        Assert.Equal(1, ytdlp.Resolves);
    }
}
