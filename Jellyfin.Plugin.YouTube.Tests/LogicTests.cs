using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class AddressTests
{
    [Theory]
    [InlineData("@NASA", "https://www.youtube.com/@NASA")]
    [InlineData("youtube.com/@NASA/streams", "https://www.youtube.com/@NASA")]
    [InlineData("https://m.youtube.com/@NASA?x=1", "https://www.youtube.com/@NASA")]
    [InlineData("UCLA_DiR1FfKNvjuUpBHmylQ", "https://www.youtube.com/channel/UCLA_DiR1FfKNvjuUpBHmylQ")]
    [InlineData("https://www.youtube.com/channel/UCLA_DiR1FfKNvjuUpBHmylQ/videos", "https://www.youtube.com/channel/UCLA_DiR1FfKNvjuUpBHmylQ")]
    [InlineData("https://youtube.com/user/NASAtelevision", "https://www.youtube.com/user/NASAtelevision")]
    public void A_creator_is_one_address(string given, string expected) => Assert.Equal(expected, YoutubeAddress.Creator(given));

    [Theory]
    [InlineData("")]
    [InlineData("--exec=rm")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://example.com/@NASA")]
    [InlineData("https://youtube.com.example.com/@NASA")]
    [InlineData("https://www.youtube.com/watch?v=aqz-KE-bpKQ")]
    [InlineData("https://www.youtube.com/@a%2F..%2Fb")]
    [InlineData("ytsearch:cats")]
    public void Anything_else_is_refused(string given) => Assert.Null(YoutubeAddress.Creator(given));
}

public class ListingTests
{
    private static Listing Parse(string json) => ListingParser.Parse(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void A_tab_gives_the_channel_and_its_videos()
    {
        var listing = Parse("""
            {"channel":"NASA","channel_id":"UCLA_DiR1FfKNvjuUpBHmylQ",
             "thumbnails":[{"id":"banner_uncropped","url":"https://x/banner"},{"id":"avatar_uncropped","url":"https://x/avatar"}],
             "entries":[
               {"id":"aaaaaaaaaaa","title":"Live one","live_status":"is_live"},
               {"id":"bbbbbbbbbbb","title":"Done","live_status":"was_live","duration":120,"timestamp":1700000000,
                "thumbnails":[{"url":"https://i/small"},{"url":"https://i/large"}]},
               {"id":"ccccccccccc","title":"Soon","live_status":"is_upcoming"},
               {"id":"ddddddddddd","title":"Members","duration":9,"availability":"subscriber_only"},
               {"id":"not a video"}, {"id":"bbbbbbbbbbb","title":"Again","duration":1}
             ]}
            """);
        Assert.Equal("NASA", listing.Title);
        Assert.Equal("https://x/avatar", listing.Avatar);
        Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb", "ccccccccccc"], listing.Videos.Select(v => v.Id));
        Assert.True(listing.Videos[0].IsLive);
        Assert.False(listing.Videos[0].IsRecording);
        Assert.True(listing.Videos[1].IsRecording);
        Assert.Equal("https://i/large", listing.Videos[1].Thumbnail);
        Assert.Equal("https://i.ytimg.com/vi/aaaaaaaaaaa/hqdefault.jpg", listing.Videos[0].Thumbnail);
        Assert.False(listing.Videos[2].IsRecording);
    }

    private const string Hls = """
        {"live_status":"not_live","http_headers":{"User-Agent":"base"},"requested_formats":[
          {"url":"https://manifest.googlevideo.com/api/manifest/hls_playlist/expire/1900000000/x.m3u8","protocol":"m3u8_native",
           "vcodec":"avc1.64002A","width":1920,"height":1080,"fps":60,"tbr":4000.5,"http_headers":{"User-Agent":"video"}},
          {"url":"https://manifest.googlevideo.com/a.m3u8","protocol":"m3u8_native","vcodec":"none","tbr":128}]}
        """;

    [Fact]
    public void A_resolve_gives_both_renditions_and_when_they_expire()
    {
        var resolved = ResolveParser.Parse(JsonDocument.Parse(Hls).RootElement, DateTimeOffset.UnixEpoch);
        Assert.False(resolved.IsLive);
        Assert.Equal("video", resolved.Video.Headers["user-agent"]);
        Assert.Equal("base", resolved.Audio!.Headers["User-Agent"]);
        Assert.Equal(1080, resolved.Height);
        Assert.Equal(4128500, resolved.Bandwidth);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), resolved.Expires);
    }

    [Theory]
    [InlineData("""{"live_status":"not_live","url":"https://x.googlevideo.com/v","protocol":"https"}""")]
    [InlineData("""{"live_status":"is_upcoming"}""")]
    public void A_video_without_hls_is_an_error(string json)
        => Assert.Throws<FormatException>(() => ResolveParser.Parse(JsonDocument.Parse(json).RootElement, DateTimeOffset.UnixEpoch));
}

public class HlsTests
{
    private static readonly Uri Source = new("https://manifest.googlevideo.com/api/x.m3u8");

    [Fact]
    public void A_recording_keeps_its_times_and_loses_its_addresses()
    {
        var list = Hls.Rewrite("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:7\n#EXTINF:4.5,\nhttps://r1.googlevideo.com/a\n#EXTINF:5,\nrel/b\n#EXT-X-ENDLIST\n", Source, "v");
        Assert.Equal("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:7\n#EXTINF:4.5,\nv/0.ts\n#EXTINF:5,\nv/1.ts\n#EXT-X-ENDLIST\n", list.Text);
        Assert.Equal(4.5, list.Segments[1].Start);
        Assert.Equal("https://manifest.googlevideo.com/api/rel/b", list.Segments[1].Url);
        Assert.DoesNotContain("googlevideo", list.Text);
    }

    [Fact]
    public void A_live_list_keeps_its_sequence_numbers()
    {
        var list = Hls.Rewrite("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:151152\n#EXT-X-PART:URI=\"https://secret\"\n#EXTINF:5.005,\nhttps://r1.googlevideo.com/a\n", Source, "a");
        Assert.Contains("a/151152.aac", list.Text);
        Assert.DoesNotContain("secret", list.Text);
        Assert.Contains(151152, list.Segments.Keys);
    }

    [Fact]
    public void An_initialisation_segment_is_proxied_too()
    {
        var list = Hls.Rewrite("#EXTM3U\n#EXT-X-MAP:URI=\"https://r1.googlevideo.com/init\"\n#EXTINF:5,\nhttps://r1.googlevideo.com/a\n", Source, "v");
        Assert.Contains("#EXT-X-MAP:URI=\"v/init.mp4\"", list.Text);
        Assert.Contains("v/0.m4s", list.Text);
        Assert.Equal("https://r1.googlevideo.com/init", list.Init!.Url);
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nx.m3u8\n")]
    public void What_cannot_be_proxied_is_refused(string text) => Assert.Throws<FormatException>(() => Hls.Rewrite(text, Source, "v"));

    [Fact]
    public void The_master_names_the_separate_sound()
    {
        var master = Hls.Master("0123456789abcdef", 5_000_000, 1280, 720, 59.94, separateAudio: true);
        Assert.Contains("URI=\"0123456789abcdef/a.m3u8\"", master);
        Assert.Contains("RESOLUTION=1280x720,FRAME-RATE=59.94,AUDIO=\"audio\"\n0123456789abcdef/v.m3u8", master);
        Assert.DoesNotContain("AUDIO", Hls.Master("0123456789abcdef", 1, null, null, null, separateAudio: false));
    }

    [Theory]
    [InlineData("https://rr1---sn-x.googlevideo.com/videoplayback", true)]
    [InlineData("https://manifest.youtube.com/x", true)]
    [InlineData("http://rr1.googlevideo.com/x", false)]
    [InlineData("https://googlevideo.com.example.com/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    public void Only_youtube_is_fetched(string url, bool allowed) => Assert.Equal(allowed, StreamService.IsYoutubeMedia(new Uri(url)));
}

public class ReadAheadTests
{
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    private static bool Ask(ReadAhead pace, long number, double start, double at, bool paused = false)
    {
        pace.Request(number, start, At(at));
        return pace.MayServe(start, At(at), paused);
    }

    [Fact]
    public void A_burst_then_a_steady_speed()
    {
        var pace = new ReadAhead(burstSeconds: 60, speed: 1.5);
        for (var i = 0; i <= 12; i++) Assert.True(Ask(pace, i, i * 5, 0));   // 60 s at once
        Assert.False(Ask(pace, 13, 65, 0));
        Assert.False(pace.MayServe(65, At(3), paused: false));   // 4.5 s earned
        Assert.True(pace.MayServe(65, At(4), paused: false));
    }

    [Fact]
    public void Nothing_more_is_earned_while_paused()
    {
        var pace = new ReadAhead(60, 1.5);
        Assert.True(Ask(pace, 0, 0, 0));
        pace.Request(1, 62, At(0));
        Assert.False(pace.MayServe(62, At(100), paused: true));
        Assert.False(pace.MayServe(62, At(101), paused: false));
        Assert.True(pace.MayServe(62, At(102), paused: false));
    }

    [Theory]
    [InlineData(100, 500)]   // forwards
    [InlineData(0, 0)]       // back
    public void A_jump_starts_over(long number, double start)
    {
        var pace = new ReadAhead(60, 1.5);
        for (var i = 20; i <= 32; i++) Ask(pace, i, i * 5, 0);
        Assert.True(Ask(pace, number, start, 1));
        Assert.True(Ask(pace, number + 1, start + 5, 1));
        Assert.False(Ask(pace, number + 2, start + 90, 1));
    }
}

public class SecurityTests
{
    private static readonly byte[] Secret = new byte[32];
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void A_ticket_reads_back_and_cannot_be_changed()
    {
        var tickets = new Tickets(Secret);
        var text = tickets.Make(new Ticket(User, "aqz-KE-bp_Q", Live: false));
        Assert.Equal(new Ticket(User, "aqz-KE-bp_Q", false), tickets.Read(text));
        Assert.Null(tickets.Read(text.Replace("aqz", "bqz", StringComparison.Ordinal)));
        Assert.Null(tickets.Read(text.Replace(".v.", ".l.", StringComparison.Ordinal)));
        Assert.Null(tickets.Read(text.Replace("11111111", "99999999", StringComparison.Ordinal)));
        Assert.Null(new Tickets([.. Enumerable.Repeat((byte)1, 32)]).Read(text));
        Assert.Null(tickets.Read("x"));
        Assert.Null(tickets.Read(null));
    }

    [Theory]
    [InlineData("127.0.0.1", null, true)]
    [InlineData("::1", null, true)]
    [InlineData("::ffff:127.0.0.1", null, true)]
    [InlineData("192.168.1.5", null, false)]
    [InlineData("127.0.0.1", "X-Forwarded-For", false)]
    public void Streams_answer_this_machine_only(string address, string? header, bool allowed)
    {
        var headers = new HeaderDictionary();
        if (header is not null) headers[header] = "203.0.113.1";
        Assert.Equal(allowed, StreamController.IsLocal(IPAddress.Parse(address), headers));
    }

    [Fact]
    public void Item_ids_name_their_owner_and_differ_per_user()
    {
        var salt = new ItemSalt(Secret);
        var id = new ItemId(ItemKind.Recording, User, "aqz-KE-bp_Q");
        Assert.Equal(id, ItemId.Parse(id.External(salt.For(User))));
        Assert.NotEqual(salt.For(User), salt.For(Guid.NewGuid()));
        Assert.Null(ItemId.Parse("c:" + User.ToString("N") + ":salt:key"));   // ReStream's
        Assert.Null(ItemId.Parse(null));
    }

    [Fact]
    public void Every_other_user_is_blocked_and_other_tags_are_kept()
    {
        var other = Guid.NewGuid();
        var blocked = OwnerTags.Blocked(["kids", "rsownerabc", OwnerTags.For(Guid.NewGuid())], User, [User, other]);
        Assert.Equal(["kids", "rsownerabc", OwnerTags.For(other)], blocked);
    }
}

public class ToolAssetTests
{
    [Fact]
    public void The_right_release_file_for_the_system()
    {
        Assert.Equal("yt-dlp_linux", ToolAssets.YtDlp(OSPlatform.Linux, Architecture.X64, musl: false));
        Assert.Equal("yt-dlp_musllinux_aarch64", ToolAssets.YtDlp(OSPlatform.Linux, Architecture.Arm64, musl: true));
        Assert.Null(ToolAssets.YtDlp(OSPlatform.Linux, Architecture.Arm, musl: false));
        Assert.Equal("deno-x86_64-unknown-linux-gnu.zip", ToolAssets.Deno(OSPlatform.Linux, Architecture.X64, musl: false));
        Assert.Null(ToolAssets.Deno(OSPlatform.Linux, Architecture.X64, musl: true));
    }

    [Fact]
    public void The_checksum_of_the_named_file_only()
    {
        var hash = new string('a', 64);
        var listing = $"{new string('b', 64)}  yt-dlp\n{hash}  yt-dlp_linux\n";
        Assert.Equal(hash, ToolAssets.Checksum(listing, "yt-dlp_linux"));
        Assert.Null(ToolAssets.Checksum(listing, "yt-dlp_macos"));
        Assert.Null(ToolAssets.Checksum("<html>not found</html>", "yt-dlp_linux"));
    }
}
