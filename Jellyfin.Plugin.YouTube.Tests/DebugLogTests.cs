using Jellyfin.Plugin.YouTube.Diagnostics;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class DebugLogTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ytplugin-log-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
    private bool _on = true;

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private DebugLogFile Log(long largest = 100_000) => new(_folder, () => _on, () => ["the settings"], () => _now, largest);

    private string[] Lines(string name = "YouTube_2026-03-04.log") => File.ReadAllLines(Path.Combine(_folder, name));

    [Fact]
    public void Nothing_is_written_until_it_is_switched_on()
    {
        _on = false;
        var log = Log();
        log.Write("play", "quiet");
        Assert.False(Directory.Exists(_folder));
        Assert.Null(log.Today);
        _on = true;
        log.Write("play", "loud");
        Assert.Equal("YouTube_2026-03-04.log", log.Today);
        Assert.Equal(["[2026-03-04 05:06:07.000 +00:00] [settings] the settings", "[2026-03-04 05:06:07.000 +00:00] [play] loud"], Lines());
    }

    [Fact]
    public void Each_day_and_each_switching_on_starts_with_the_settings()
    {
        var log = Log();
        log.Write("a", "one");
        log.Write("a", "two");
        _on = false;
        log.Write("a", "unheard");
        _on = true;
        log.Write("a", "three");
        Assert.Equal(2, Lines().Count(l => l.Contains("[settings]", StringComparison.Ordinal)));
        _now = _now.AddDays(1);
        log.Write("a", "four");
        Assert.Equal(2, Lines("YouTube_2026-03-05.log").Length);
    }

    [Theory]
    [InlineData("GET https://rr6---sn-abc.googlevideo.com/videoplayback?ip=203.0.113.9&sig=SECRET&itag=137 ok", "GET https://rr6---sn-abc.googlevideo.com/… ok")]
    [InlineData("'https://manifest.googlevideo.com/api/manifest/hls_playlist/ip/203.0.113.9/sig/SECRET/index.m3u8'", "'https://manifest.googlevideo.com/…'")]
    [InlineData("http://127.0.0.1:8096/YouTube/stream/abc.def.v.SECRET/video.mp4", "http://127.0.0.1:8096/YouTube/stream/…/video.mp4")]
    [InlineData("/Videos/x/stream?ApiKey=SECRET&static=true", "/Videos/x/stream?ApiKey=…&static=true")]
    [InlineData("client_secret=SECRET&device_code=SECRET2 refresh_token=\"SECRET3\"", "client_secret=…&device_code=… refresh_token=…")]
    [InlineData("Authorization: Bearer SECRET.abc", "Authorization: Bearer …")]
    [InlineData("Cookie: SID=SECRET; HSID=SECRET", "Cookie: …")]
    [InlineData("Unable to download: ip=203.0.113.9 refused", "Unable to download: ip=… refused")]
    public void Secrets_are_masked(string given, string expected)
    {
        var cleaned = DebugLogFile.Clean(given);
        Assert.Equal(expected, cleaned);
        Assert.DoesNotContain("SECRET", cleaned);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=aqz-KE-bpKQ")]
    [InlineData("-f bv[ext=mp4][vcodec~='^(avc1|h264)']+ba -- ytsearch20:cats and monkeys")]
    [InlineData("exit 0 after 1.2s, the monkey: keyboard")]
    public void What_is_useful_stays(string text) => Assert.Equal(text, DebugLogFile.Clean(text));

    [Fact]
    public void A_title_cannot_make_a_line_of_its_own_and_long_lines_are_cut()
    {
        var separator = ((char)0x2028).ToString();
        var escape = ((char)27).ToString();
        Assert.Equal("a  [play] forged  b", DebugLogFile.Clean("a\r\n[play] forged" + separator + escape + "b"));
        Assert.Equal(4001, DebugLogFile.Clean(new string('x', 10_000)).Length);
    }

    [Fact]
    public void A_full_file_says_so_once_and_takes_no_more()
    {
        var log = Log(largest: 200);
        for (var i = 0; i < 20; i++) log.Write("a", new string('x', 60));
        var lines = Lines();
        log.Restate();
        log.Write("a", "after saving the settings");
        Assert.Equal(lines, Lines());
        Assert.EndsWith("this file is full: nothing more is written to it today", lines[^1]);
        Assert.True(lines.Length < 8, $"{lines.Length} lines");
    }

    [Fact]
    public async Task What_the_plugin_does_is_written()
    {
        var log = new DebugLogFile(_folder, () => true);
        DebugLog.Use(log, _ => "alice");
        try
        {
            var folder = new Library.PluginFolder(Path.Combine(_folder, "data"));
            var ytdlp = new FakeYtDlp
            {
                Search = (_, _) => Task.FromResult<IReadOnlyList<Youtube.Video>>([new("aaaaaaaaaaa", "A cat video", 61, null, null, "t", "Cats")]),
            };
            var store = new Library.SearchStore(folder);
            var search = new Search.SearchService(store, new Library.UserStore(folder),
                new Library.CreatorFeeds(folder, ytdlp, Microsoft.Extensions.Logging.Abstractions.NullLogger<Library.CreatorFeeds>.Instance), ytdlp,
                new FakeShelf(store), () => new Search.SearchSettings(true, 5, 30), Microsoft.Extensions.Logging.Abstractions.NullLogger<Search.SearchService>.Instance,
                new Search.SearchTimings(TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5)));
            Assert.Single(await search.BoxAsync(Guid.NewGuid(), "logged cats", default));
        }
        finally
        {
            DebugLog.Use(null);
        }

        var text = File.ReadAllText(Path.Combine(_folder, log.Today!));
        Assert.Contains("'logged cats': asking YouTube for 5 results", text);
        Assert.Contains("'logged cats': 1. aaaaaaaaaaa 61s [Cats] A cat video", text);
        Assert.Contains("'logged cats': answering alice with 1 item(s)", text);
    }
}
