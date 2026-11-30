using System.Net;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

internal static class Sample
{
    /// <summary>A cookies.txt of a signed-in account (made up).</summary>
    public static string SignedIn(string value = "abc", long expires = 4102444800) => string.Join('\n',
        "# Netscape HTTP Cookie File",
        $"#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t{expires}\tLOGIN_INFO\t{value}",
        $".youtube.com\tTRUE\t/\tTRUE\t{expires}\t__Secure-3PAPISID\t{value}-session",
        ".google.com\tTRUE\t/\tFALSE\t0\tNID\tn1",
        ".example.com\tTRUE\t/\tFALSE\t0\tother\tnot-kept", string.Empty);

    public const string Visitor = ".youtube.com\tTRUE\t/\tTRUE\t4102444800\tVISITOR_INFO1_LIVE\tv\n";
}

public class CookieTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_cookies_file_keeps_only_YouTubes_and_Googles()
    {
        var cookies = CookieText.Parse(Sample.SignedIn());
        Assert.Equal(["LOGIN_INFO", "__Secure-3PAPISID", "NID"], cookies.Select(c => c.Name));
        Assert.True(cookies[0].HttpOnly);
        Assert.Equal(new CookieInfo(3, true, DateTimeOffset.FromUnixTimeSeconds(4102444800)), CookieText.Describe(cookies, Now));
        // what is written reads back the same
        Assert.Equal(cookies, CookieText.Parse(CookieText.Write(cookies)));
        Assert.DoesNotContain("not-kept", CookieText.Write(cookies));
    }

    [Fact]
    public void A_file_whose_tabs_became_spaces_is_read()
        => Assert.Equal(3, CookieText.Parse(Sample.SignedIn().Replace('\t', ' ')).Count);

    [Fact]
    public void A_browser_extensions_json_is_read()
    {
        var cookies = CookieText.Parse("""
            [{"domain": ".youtube.com", "name": "LOGIN_INFO", "value": "x", "path": "/", "secure": true, "httpOnly": true, "expirationDate": 4102444800.5, "hostOnly": false},
             {"domain": "www.youtube.com", "name": "SAPISID", "value": "y", "hostOnly": true, "session": true},
             {"domain": "evil.test", "name": "z", "value": "z"}]
            """);
        Assert.Equal(("#HttpOnly_.youtube.com\tTRUE\t/\tTRUE\t4102444800\tLOGIN_INFO\tx", "www.youtube.com\tFALSE\t/\tFALSE\t0\tSAPISID\ty"),
            (CookieText.Write(cookies).Split('\n')[1], CookieText.Write(cookies).Split('\n')[2]));
        Assert.True(CookieText.Describe(cookies, Now).SignedIn);
    }

    [Fact]
    public void Signed_in_needs_both_kinds_and_not_run_out()
    {
        Assert.False(CookieText.Describe(CookieText.Parse(Sample.Visitor), Now).SignedIn);
        var old = CookieText.Describe(CookieText.Parse(Sample.SignedIn(expires: 1000)), Now);
        Assert.Equal((false, DateTimeOffset.FromUnixTimeSeconds(1000)), (old.SignedIn, old.Expires));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello there")]
    [InlineData("[1, 2]")]
    [InlineData("[{\"domain\": ")]
    [InlineData(".example.com\tTRUE\t/\tFALSE\t0\ta\tb")]
    public void Anything_else_is_refused(string text) => Assert.Throws<FormatException>(() => CookieText.Parse(text));
}

public sealed class StoreTests : IDisposable
{
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-net-" + Guid.NewGuid().ToString("N")));
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private ProxyStore Proxies() => new(_folder, () => _now);

    private CookieStore Cookies() => new(_folder, () => _now);

    private static ProxyForm Form(string? scheme = null, string? host = null, int? port = null, string? user = null, string? password = null, bool? on = null, string? name = null)
        => new(name, scheme, host, port, user, password, on);

    [Theory]
    [InlineData("http", "proxy.test", 8080, "http://proxy.test:8080")]
    [InlineData("HTTPS", "10.0.0.1", 443, "https://10.0.0.1:443")]
    [InlineData("socks4", "p", 1080, "socks4://p:1080")]
    [InlineData("socks4a", "p", 1080, "socks4a://p:1080")]
    [InlineData("socks5", "::1", 1080, "socks5://[::1]:1080")]
    [InlineData("socks5h", "p.local", 9050, "socks5h://p.local:9050")]
    public void Every_kind_of_proxy_yt_dlp_takes(string scheme, string host, int port, string url)
    {
        var proxy = Proxies().Add(Form(scheme, host, port));
        Assert.Equal((url, url), (proxy.Url, proxy.Address));
        // what fetching the video itself uses: only the names .NET 10 (Jellyfin's) takes
        var used = proxy.ToWebProxy().GetProxy(new Uri("https://www.youtube.com/"))!;
        Assert.Contains(used.Scheme, new[] { "http", "https", "socks4", "socks4a", "socks5" });
        Assert.Equal(proxy.Port, used.Port);
    }

    [Theory]
    [InlineData("ftp", "p", 21)]
    [InlineData("http", "bad host", 80)]
    [InlineData("http", "p\" --exec x", 80)]
    [InlineData("http", "p", 0)]
    [InlineData("http", "p", 70000)]
    [InlineData("http", "", 80)]
    public void Nonsense_is_refused(string scheme, string host, int port) => Assert.Equal(422, Assert.Throws<Refusal>(() => Proxies().Add(Form(scheme, host, port))).Status);

    [Fact]
    public void Credentials_are_encoded_and_a_whole_address_can_be_pasted()
    {
        var proxy = Proxies().Add(Form("http", "p", 80, "us@er", "p:w d\""));
        Assert.Equal("http://us%40er:p%3Aw%20d%22@p:80", proxy.Url);
        Assert.Equal("http://p:80", proxy.Address);
        var pasted = Proxies().Add(Form(host: "socks5://a%40b:s%20s@host.test:1081"));
        Assert.Equal(("socks5", "host.test", 1081, "a@b", "s s", "host.test:1081"),
            (pasted.Scheme, pasted.Host, pasted.Port, pasted.Username, pasted.Password, pasted.Name));
    }

    [Fact]
    public void A_failed_proxy_stays_out_until_it_is_changed_not_just_renamed()
    {
        var store = Proxies();
        var first = store.Add(Form("http", "one", 80, "u", "secret"));
        var second = store.Add(Form("http", "two", 80));
        store.Fail(first.Id, "dead");
        Assert.Equal(second.Id, store.Pick()!.Id);
        Assert.True(Proxies().Get(first.Id)!.Health.Failed);   // also after a restart

        Assert.True(store.Change(first.Id, Form(name: "renamed", on: false)).Health.Failed);
        store.Worked(first.Id);
        Assert.True(store.Get(first.Id)!.Health.Failed);
        var changed = store.Change(first.Id, Form(port: 81, on: true));
        Assert.Equal((false, "secret"), (changed.Health.Failed, changed.Password));   // a password left out is kept
        Assert.Equal(first.Id, store.Pick()!.Id);
        Assert.Null(store.Change(first.Id, Form(user: "")).Password);                  // no user, no password
    }

    [Fact]
    public void The_order_decides_and_a_resting_one_goes_last()
    {
        var store = Proxies();
        var (a, b, c) = (store.Add(Form("http", "a", 1)), store.Add(Form("http", "b", 1)), store.Add(Form("http", "c", 1)));
        store.Reorder([c.Id, a.Id]);
        Assert.Equal(["c", "a", "b"], store.All().Select(p => p.Host));
        store.Refused(c.Id, "bot");
        Assert.Equal(a.Id, store.Pick()!.Id);
        Assert.Equal(c.Id, store.Pick(new HashSet<string> { a.Id, b.Id })!.Id);   // better than nothing
        _now += ProxyStore.Rest + TimeSpan.FromSeconds(1);
        Assert.Equal(c.Id, store.Pick()!.Id);
        store.Change(c.Id, Form(on: false));
        Assert.Equal(a.Id, store.Pick()!.Id);
    }

    [Fact]
    public void Cookies_are_stored_privately_judged_and_replaced()
    {
        var store = Cookies();
        var good = store.Add("Main", Sample.SignedIn("first"));
        var visitor = store.Add(null, Sample.Visitor);
        Assert.False(good.Health.Failed);
        Assert.True(visitor.Health.Failed);
        Assert.Contains("sign-in", visitor.Health.Problem);
        Assert.Equal("Account 2", visitor.Name);
        var file = Path.Combine(_folder.Cookies, good.Id + ".json");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Contains("first", File.ReadAllText(file));   // one file for the set, cookies and all
        Assert.DoesNotContain("first", good.ToString());

        var fixedOne = store.Change(visitor.Id, null, Sample.SignedIn("second"), null);
        Assert.Equal((false, 2), (fixedOne.Health.Failed, fixedOne.Version));
        Assert.Equal(422, Assert.Throws<Refusal>(() => store.Change(good.Id, null, "rubbish", null)).Status);
        Assert.True(store.Remove(good.Id));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_sign_in_that_runs_out_is_marked_failed()
    {
        var store = Cookies();
        var soon = store.Add("Soon", Sample.SignedIn(expires: _now.ToUnixTimeSeconds() + 60));
        Assert.Equal(soon.Id, store.Pick()!.Id);
        _now = _now.AddMinutes(2);
        Assert.Null(store.Pick());
        Assert.Contains("run out", store.Get(soon.Id)!.Health.Problem);
    }

    [Fact]
    public void Changes_YouTube_makes_are_kept_while_signed_in()
    {
        var store = Cookies();
        var entry = store.Add("Main", Sample.SignedIn("old"));
        var file = Path.Combine(_folder.Cookies, entry.Id + ".json");
        using (var lease = store.Lease(entry.Id)!)
        {
            File.WriteAllText(lease.Path, Sample.SignedIn("rotated"));
            store.KeepChanges(lease);
            Assert.Contains("rotated", File.ReadAllText(file));
            // signed out meanwhile: what was there stays
            File.WriteAllText(lease.Path, Sample.Visitor);
            store.KeepChanges(lease);
            Assert.Contains("rotated", File.ReadAllText(file));
        }

        using var stale = store.Lease(entry.Id)!;
        store.Change(entry.Id, null, Sample.SignedIn("replaced"), null);
        File.WriteAllText(stale.Path, Sample.SignedIn("late"));
        store.KeepChanges(stale);
        Assert.Contains("replaced", File.ReadAllText(file));
        stale.Dispose();
        Assert.False(File.Exists(stale.Path));
    }

    [Fact]
    public void The_cookies_file_of_before_is_taken_in()
    {
        Directory.CreateDirectory(_folder.Root);
        var old = Path.Combine(_folder.Root, "cookies.txt");
        File.WriteAllText(old, Sample.SignedIn());
        var entry = Assert.Single(Cookies().All());
        Assert.Equal(("cookies.txt", true), (entry.Name, entry.Info.SignedIn));
        Assert.False(File.Exists(old));
        Assert.Single(Cookies().All());
    }

    [Fact]
    public void The_debug_log_hides_proxy_passwords_and_quoted_cookies()
    {
        Assert.Equal("--proxy http://…@p:80 socks5h://…@h:1", DebugLogFile.Clean("--proxy http://u:p%40ss@p:80 socks5h://user@h:1"));
        Assert.Equal("https://www.youtube.com/@NASA", DebugLogFile.Clean("https://www.youtube.com/@NASA"));
        Assert.Equal("WARNING: skipping cookie file entry due to invalid expires at x: …",
            DebugLogFile.Clean("WARNING: skipping cookie file entry due to invalid expires at x: '.youtube.com\\tTRUE\\tSID\\tSECRET'"));
    }
}

internal sealed class FakeCheck : IProxyCheck
{
    public Dictionary<string, string> Broken { get; } = [];
    public List<string> Checked { get; } = [];

    public Task<string?> ProblemAsync(ProxyEntry proxy, CancellationToken cancellationToken)
    {
        Checked.Add(proxy.Name);
        return Task.FromResult(Broken.GetValueOrDefault(proxy.Name));
    }
}

public sealed class FailoverTests : IDisposable
{
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-fail-" + Guid.NewGuid().ToString("N")));
    private readonly ProxyStore _proxies;
    private readonly CookieStore _cookies;
    private readonly FakeCheck _check = new();
    private readonly Failover _failover;
    private readonly List<string> _tried = [];

    public FailoverTests()
    {
        _proxies = new ProxyStore(_folder);
        _cookies = new CookieStore(_folder);
        _failover = new Failover(_proxies, _cookies, _check);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private ProxyEntry Proxy(string name) => _proxies.Add(new ProxyForm(name, "http", name, 80, null, null, true));

    private CookieEntry Cookie(string name) => _cookies.Add(name, Sample.SignedIn(name));

    private static ProcessResult Ok(string errors = "") => new(0, "{}", errors);

    private static ProcessResult Error(string error) => new(1, string.Empty, "WARNING: Retrying (1/1)...\nERROR: " + error);

    // what yt-dlp 2026.11 says
    private const string ProxyRefused = "[youtube] x: Unable to download API page: ('Unable to connect to proxy', NewConnectionError(\"...\")) (caused by ProxyError('...'))";
    private const string SocksRefused = "[youtube] x: Unable to download API page: ('[Errno 5] Connection refused', Socks5Error(5, 'Connection refused'))";
    private const string SocksUnreachable = "[youtube] x: Unable to download API page: SocksHTTPSConnection(host='www.youtube.com', port=443): Failed to establish a new connection: [Errno 111] Connection refused";
    private const string Bot = "[youtube] x: Sign in to confirm you’re not a bot. This helps protect our community.";
    private const string Rotated = "WARNING: [youtube] The provided YouTube account cookies are no longer valid. They have likely been rotated";

    private Task<(ProcessResult Result, Route Route)> Run(Func<Route, ProcessResult> answer) => _failover.RunAsync(route =>
    {
        _tried.Add($"{route.Proxy?.Name ?? "-"}/{route.Cookie?.Name ?? "-"}");
        return Task.FromResult(answer(route));
    }, default);

    [Theory]
    [InlineData(ProxyRefused)]
    [InlineData(SocksRefused)]
    [InlineData(SocksUnreachable)]
    public async Task A_proxy_that_cannot_connect_is_marked_failed_and_the_next_one_used(string error)
    {
        var (first, _) = (Proxy("one"), Proxy("two"));
        var (_, route) = await Run(r => r.Proxy!.Name == "one" ? Error(error) : Ok());
        Assert.Equal("two", route.Proxy!.Name);
        Assert.True(_proxies.Get(first.Id)!.Health.Failed);
        await Run(_ => Ok());
        Assert.Equal(["one/-", "two/-", "two/-"], _tried);
    }

    [Fact]
    public async Task With_proxies_set_up_nothing_ever_goes_direct()
    {
        Proxy("one");
        var error = await Assert.ThrowsAsync<ToolError>(() => Run(_ => Error(ProxyRefused)));
        Assert.StartsWith(Failover.NoProxy, error.Message);
        Assert.Contains("(last: yt-dlp:", error.Message);
        await Assert.ThrowsAsync<ToolError>(() => Run(_ => Ok()));
        Assert.Equal(["one/-"], _tried);
        // switched off counts the same
        _proxies.Clear(_proxies.All()[0].Id, worked: false);
        _proxies.Update(_proxies.All()[0].Id, p => p with { Enabled = false });
        await Assert.ThrowsAsync<ToolError>(() => Run(_ => Ok()));
    }

    [Fact]
    public async Task Cookies_YouTube_drops_are_marked_failed_even_when_the_run_succeeds()
    {
        var first = Cookie("a");
        Cookie("b");
        var (result, _) = await Run(_ => Ok(Rotated));
        Assert.Equal(0, result.ExitCode);
        Assert.True(_cookies.Get(first.Id)!.Health.Failed);
        await Run(_ => Ok());
        Assert.Equal(["-/a", "-/b"], _tried);
    }

    [Fact]
    public async Task Bad_cookies_give_way_to_the_next_and_then_to_none()
    {
        Cookie("a");
        Cookie("b");
        var (_, route) = await Run(r => r.Cookie is null ? Ok() : Error("'x' does not look like a Netscape format cookies file"));
        Assert.Null(route.Cookie);
        Assert.Equal(["-/a", "-/b", "-/-"], _tried);
        Assert.All(_cookies.All(), c => Assert.True(c.Health.Failed));
    }

    [Fact]
    public async Task A_bot_check_rests_what_was_used_and_marks_nothing_failed()
    {
        Proxy("one");
        Proxy("two");
        Cookie("a");
        var (_, route) = await Run(r => r.Proxy!.Name == "one" ? Error(Bot) : Ok());
        Assert.Equal("two", route.Proxy!.Name);
        Assert.DoesNotContain(_proxies.All(), p => p.Health.Failed);
        Assert.True(_proxies.Resting(_proxies.All()[0]));
        Assert.False(_cookies.All()[0].Health.Failed);

        // refused everywhere: each route once, then the error
        _tried.Clear();
        var error = await Assert.ThrowsAsync<ToolError>(() => Run(_ => Error(Bot)));
        Assert.Contains("not a bot", error.Message);
        Assert.Equal(_tried.Distinct().Count(), _tried.Count);
        Assert.InRange(_tried.Count, 1, 3);
    }

    [Fact]
    public async Task An_account_too_young_for_a_video_gives_way_without_being_marked()
    {
        Cookie("a");
        Cookie("b");
        var (_, route) = await Run(r => r.Cookie?.Name == "a" ? Error("[youtube] x: Sign in to confirm your age.") : Ok());
        Assert.Equal("b", route.Cookie!.Name);
        Assert.All(_cookies.All(), c => Assert.Equal(Health.Unknown.Failed, c.Health.Failed));
    }

    [Fact]
    public async Task A_broken_connection_is_the_proxys_fault_only_when_the_proxy_fails_its_check()
    {
        Proxy("one");
        Proxy("two");
        var slow = "[youtube] x: Unable to download webpage: TransportError: The read operation timed out";
        await Assert.ThrowsAsync<ToolError>(() => Run(_ => Error(slow)));
        Assert.Equal(["one/-"], _tried);
        Assert.False(_proxies.All()[0].Health.Failed);

        _check.Broken["one"] = "the proxy did not answer in time";
        var (_, route) = await Run(r => r.Proxy!.Name == "one" ? Error(slow) : Ok());
        Assert.Equal("two", route.Proxy!.Name);
        Assert.Equal("the proxy did not answer in time", _proxies.All()[0].Health.Problem);
    }

    [Fact]
    public async Task A_video_that_is_gone_is_not_tried_other_ways()
    {
        Proxy("one");
        Proxy("two");
        await Assert.ThrowsAsync<ToolError>(() => Run(_ => Error("[youtube] x: Video unavailable")));
        Assert.Single(_tried);
        Assert.DoesNotContain(_proxies.All(), p => p.Health.Failed);
    }

    [Fact]
    public async Task A_run_that_takes_too_long_through_a_proxy_has_the_proxy_checked()
    {
        Proxy("one");
        Proxy("two");
        _check.Broken["one"] = "the proxy did not answer in time";
        var (_, route) = await _failover.RunAsync(r => r.Proxy!.Name == "one" ? throw new ToolError("yt-dlp took too long") : Task.FromResult(Ok()), default);
        Assert.Equal("two", route.Proxy!.Name);
    }

    [Fact]
    public async Task Video_is_fetched_through_the_proxy_it_was_asked_for_through()
    {
        var one = Proxy("one");
        var ytdlp = new FakeYtDlp { Mp4 = true, ProxyId = () => _proxies.Pick()?.Id };
        var direct = new FakeHttp(_ => (HttpStatusCode.OK, "direct"));
        var through = new List<string>();
        var handlers = new Dictionary<string, FakeHttp>();
        var routing = new Routing(_proxies, _check, proxy =>
        {
            through.Add(proxy.Name);
            return handlers[proxy.Name] = new FakeHttp(_ => proxy.Name == "one" ? throw new HttpRequestException("refused") : (HttpStatusCode.OK, "#EXTM3U\n#EXTINF:5,\nhttps://r.googlevideo.com/1/0\n"));
        });
        ytdlp.Mp4 = false;
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), direct, NullLogger<StreamService>.Instance, routing);
        var ticket = new Ticket(Guid.NewGuid(), "aqz-KE-bpKQ", false);

        // the proxy fails: it is checked, marked, and the video asked for again through the next one
        _check.Broken["one"] = "dead";
        Proxy("two");
        await Assert.ThrowsAsync<StreamError>(() => streams.PlaylistAsync(ticket, "v", default));
        Assert.True(_proxies.Get(one.Id)!.Health.Failed);
        Assert.Contains("#EXTM3U", await streams.PlaylistAsync(ticket, "v", default));
        Assert.Equal(["one", "two"], through);
        Assert.Equal(2, ytdlp.Resolves);

        // no proxy left: the addresses are not used, and never directly
        _proxies.Fail(_proxies.All()[1].Id, "dead too");
        ytdlp.ProxyId = () => _proxies.All()[1].Id;
        await Assert.ThrowsAsync<StreamError>(() => streams.PlaylistAsync(ticket, "v", default));
        Assert.Empty(direct.Asked);
    }

    [Fact]
    public async Task Addresses_asked_for_directly_are_dropped_once_a_proxy_is_set_up()
    {
        var ytdlp = new FakeYtDlp();
        var routing = new Routing(_proxies, _check, _ => new FakeHttp(_ => (HttpStatusCode.OK, "x")));
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), new FakeHttp(_ => (HttpStatusCode.OK, "x")),
            NullLogger<StreamService>.Instance, routing);
        await streams.ResolveAsync("aqz-KE-bpKQ", default);
        await streams.ResolveAsync("aqz-KE-bpKQ", default);
        Assert.Equal(1, ytdlp.Resolves);
        Proxy("new");
        ytdlp.ProxyId = () => _proxies.Pick()?.Id;
        await streams.ResolveAsync("aqz-KE-bpKQ", default);
        Assert.Equal(2, ytdlp.Resolves);
    }
}
