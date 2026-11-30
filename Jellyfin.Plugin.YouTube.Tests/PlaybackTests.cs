using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

/// <summary>A picture file and a sound file of the kind YouTube has, made by ffmpeg (once per test run).</summary>
public sealed class SeparateFiles : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "ytplugin-mp4-" + Guid.NewGuid().ToString("N"));

    public byte[] Video { get; }

    public byte[] Audio { get; }

    public SeparateFiles()
    {
        Directory.CreateDirectory(Folder);
        const string flags = "+empty_moov+default_base_moof+global_sidx+skip_trailer";
        Ffmpeg.Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc=size=320x180:rate=30", "-t", "40", "-c:v", "libx264", "-g", "90", "-pix_fmt", "yuv420p",
            "-movflags", "+frag_keyframe" + flags, "-f", "mp4", At("v.mp4"));
        Ffmpeg.Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "40", "-c:a", "aac",
            "-frag_duration", "7000000", "-movflags", flags, "-f", "mp4", At("a.mp4"));
        Video = File.ReadAllBytes(At("v.mp4"));
        Audio = File.ReadAllBytes(At("a.mp4"));
    }

    public string At(string name) => Path.Combine(Folder, name);

    public void Dispose() => Directory.Delete(Folder, recursive: true);
}

internal static class Ffmpeg
{
    public static string Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors.Result);
        return output + errors.Result;
    }

    /// <summary>Time (as the file has it) and content of every decoded frame.</summary>
    public static List<string> Frames(string file, string stream) => Run("ffmpeg", "-v", "error", "-copyts", "-i", file, "-map", stream, "-f", "framemd5", "-")
        .Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.Split(',')).Select(f => f[2].Trim() + " " + f[^1].Trim()).ToList();
}

public sealed class Mp4Tests(SeparateFiles files) : IClassFixture<SeparateFiles>
{
    private static Mp4Source Read(byte[] file) => VirtualMp4.Read(file, file.Length, out _)!;

    private static byte[] Whole(VirtualMp4 made, byte[] video, byte[] audio)
    {
        var output = new MemoryStream();
        output.Write(made.Header);
        foreach (var f in made.Fragments)
        {
            Assert.Equal(output.Length, f.Offset);
            var bytes = (f.Track == 1 ? video : audio).AsSpan((int)f.SourceOffset, f.Size).ToArray();
            VirtualMp4.Patch(bytes, f.Sequence, f.Track);
            output.Write(bytes);
        }

        Assert.Equal(made.FragmentsEnd, output.Length);
        output.Write(made.Tail);
        Assert.Equal(made.Length, output.Length);
        return output.ToArray();
    }

    [Fact]
    public void One_file_holds_exactly_what_the_two_did()
    {
        var made = VirtualMp4.Build(Read(files.Video), Read(files.Audio));
        File.WriteAllBytes(files.At("one.mp4"), Whole(made, files.Video, files.Audio));

        Assert.Equal(Ffmpeg.Frames(files.At("v.mp4"), "0:v:0"), Ffmpeg.Frames(files.At("one.mp4"), "0:v:0"));
        Assert.Equal(Ffmpeg.Frames(files.At("a.mp4"), "0:a:0"), Ffmpeg.Frames(files.At("one.mp4"), "0:a:0"));
        // the picture's first fragment leads, even when the sound starts a moment earlier; the rest play in order
        Assert.Equal(1u, made.Fragments[0].Track);
        var rest = made.Fragments.Skip(1).Select(f => f.Start).ToList();
        Assert.Equal(rest.Order(), rest);
    }

    [Fact]
    public void Ffmpeg_trusts_the_index_instead_of_reading_every_fragment()
    {
        var made = VirtualMp4.Build(Read(files.Video), Read(files.Audio));
        File.WriteAllBytes(files.At("probe.mp4"), Whole(made, files.Video, files.Audio));
        Assert.True(made.Fragments.Count > 10);

        var trace = Ffmpeg.Run("ffprobe", "-v", "trace", "-show_entries", "format=duration", files.At("probe.mp4"));
        var opening = trace[..trace.IndexOf("Before avformat_find_stream_info", StringComparison.Ordinal)];
        Assert.Equal(1, opening.Split("type:'moof'").Length - 1);
        Assert.Contains("duration=40.", trace);
    }

    [Fact]
    public void The_end_index_points_at_each_fragment()
    {
        var made = VirtualMp4.Build(Read(files.Video), Read(files.Audio));
        var whole = Whole(made, files.Video, files.Audio);
        static uint U32(byte[] d, long at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)at));
        static ulong U64(byte[] d, long at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan((int)at));
        var start = whole.Length - U32(whole, whole.Length - 4);   // how players find it
        Assert.Equal("mfra", System.Text.Encoding.ASCII.GetString(whole, (int)start + 4, 4));
        long at = start + 8;
        foreach (var track in new uint[] { 1, 2 })
        {
            Assert.Equal("tfra", System.Text.Encoding.ASCII.GetString(whole, (int)at + 4, 4));
            Assert.Equal(track, U32(whole, at + 12));
            var mine = made.Fragments.Where(f => f.Track == track).ToList();
            Assert.Equal((uint)mine.Count, U32(whole, at + 20));
            for (var i = 0; i < mine.Count; i++)
            {
                Assert.Equal((ulong)mine[i].Offset, U64(whole, at + 24 + (i * 19) + 8));
                Assert.Equal("moof", System.Text.Encoding.ASCII.GetString(whole, (int)mine[i].Offset + 4, 4));
            }

            Assert.True(U64(whole, at + 24 + 19) > U64(whole, at + 24));
            at += U32(whole, at);
        }
    }

    [Fact]
    public void A_position_finds_its_fragment()
    {
        var made = VirtualMp4.Build(Read(files.Video), Read(files.Audio));
        Assert.Equal(0, made.FragmentAt(0));
        Assert.Equal(2, made.FragmentAt(made.Fragments[2].Offset));
        Assert.Equal(1, made.FragmentAt(made.Fragments[2].Offset - 1));
        Assert.Equal(made.Fragments.Count - 1, made.FragmentAt(made.Length - 1));
    }

    [Fact]
    public void A_head_that_stops_short_says_how_much_is_needed_and_other_files_are_refused()
    {
        Assert.Null(VirtualMp4.Read(files.Video.AsSpan(0, 100), files.Video.Length, out var needed));
        Assert.True(needed > 100);
        Assert.Throws<FormatException>(() => VirtualMp4.Read(files.Video, files.Video.Length + 1, out _));   // the index misses the end
        var plain = files.At("plain.mp4");
        Ffmpeg.Run("ffmpeg", "-v", "error", "-i", files.At("v.mp4"), "-c", "copy", "-movflags", "+faststart", plain);
        var bytes = File.ReadAllBytes(plain);
        Assert.Throws<FormatException>(() => VirtualMp4.Read(bytes, bytes.Length, out _));
    }

    private sealed class Files(SeparateFiles files) : HttpMessageHandler
    {
        public List<string> Ranges { get; } = [];

        public int RefuseNext;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = request.RequestUri!.AbsolutePath.EndsWith("v.mp4", StringComparison.Ordinal) ? files.Video : files.Audio;
            var range = request.Headers.Range!.Ranges.Single();
            var (from, to) = (range.From!.Value, Math.Min(range.To!.Value, file.Length - 1));
            lock (Ranges) Ranges.Add($"{request.RequestUri.AbsolutePath} {from}-{to}");
            if (from > 0 && Interlocked.Exchange(ref RefuseNext, 0) == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, (int)from, (int)(to - from + 1)), RequestMessage = request };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_file_is_checked_to_answer_before_it_is_offered()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        var upstream = new Files(files);
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), upstream, NullLogger<StreamService>.Instance);
        Assert.NotNull(await streams.TryFileAsync("aqz-KE-bpKQ", default));
        var asked = upstream.Ranges.Count;
        // asked again before the next play: only a couple of bytes of each file
        Assert.NotNull(await streams.TryFileAsync("aqz-KE-bpKQ", default));
        Assert.Equal(["0-1", "0-1"], upstream.Ranges.Skip(asked).Select(r => r.Split(' ')[1]));
        Assert.Equal(1, ytdlp.Resolves);
    }

    [Fact]
    public async Task Checking_in_advance_tests_the_files_and_a_play_reuses_the_answer()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), new Files(files), NullLogger<StreamService>.Instance);
        var found = await streams.InspectAsync("aqz-KE-bpKQ", default);
        Assert.True(found.Test!.Works);
        Assert.Equal((Jellyfin.Plugin.YouTube.Youtube.Codecs.H264, 360), (found.Test.Codec, found.Test.Quality));
        Assert.Null(found.Problem);
        Assert.NotNull(await streams.TryFileAsync("aqz-KE-bpKQ", default));
        Assert.Equal(1, ytdlp.Resolves);
    }

    [Fact]
    public async Task Addresses_asked_for_with_other_settings_are_not_reused()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        var largest = 720;
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(largest, 60, 1.5), new Files(files), NullLogger<StreamService>.Instance);
        await streams.InspectAsync("aqz-KE-bpKQ", default);
        largest = 1080;
        await streams.ResolveAsync("aqz-KE-bpKQ", default);
        await streams.ResolveAsync("aqz-KE-bpKQ", default);
        Assert.Equal(2, ytdlp.Resolves);
    }

    [Fact]
    public async Task Files_YouTube_will_not_hand_out_leave_the_check_unsettled()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5),
            new FakeHttp(_ => (HttpStatusCode.Forbidden, "no")), NullLogger<StreamService>.Instance);
        var found = await streams.InspectAsync("aqz-KE-bpKQ", default);
        Assert.False(found.Test!.Works);
        Assert.Contains("403", found.Problem);
    }

    [Fact]
    public async Task Any_range_is_served_from_just_the_fragments_it_needs()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        var upstream = new Files(files);
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), upstream, NullLogger<StreamService>.Instance);
        var ticket = new Ticket(Guid.NewGuid(), "aqz-KE-bpKQ", false);
        var made = await streams.FileAsync(ticket.VideoId, default);
        var whole = Whole(made, files.Video, files.Audio);

        async Task<byte[]> Get(long from, long to)
        {
            var output = new MemoryStream();
            await streams.WriteAsync(ticket, made, from, to, output, paced: false, default);
            return output.ToArray();
        }

        // across the header, a boundary, the middle, the end
        foreach (var (from, to) in new[] { (0L, 100L), (made.Header.Length - 5, made.Header.Length + 30), (made.Fragments[4].Offset + 7, made.Fragments[6].Offset + 9), (made.FragmentsEnd - 11, made.FragmentsEnd + 20) })
            Assert.Equal(whole[(int)from..(int)to], await Get(from, to));
        // the end of the file (players read it to find the index) costs nothing from YouTube
        var before = upstream.Ranges.Count;
        Assert.Equal(whole[^4..], await Get(made.Length - 4, made.Length));
        Assert.Equal(before, upstream.Ranges.Count);
        var asked = upstream.Ranges.Count;
        Assert.True(asked < made.Fragments.Count, $"{asked} requests");

        // asked again: nothing is downloaded twice
        await Get(made.Fragments[4].Offset, made.Fragments[5].Offset);
        Assert.Equal(asked, upstream.Ranges.Count);

        // an address YouTube stops honouring is renewed
        upstream.RefuseNext = 1;
        var last = made.Fragments[^3];
        Assert.Equal(whole[(int)last.Offset..(int)(last.Offset + 50)], await Get(last.Offset, last.Offset + 50));
        Assert.Equal(2, ytdlp.Resolves);
    }

    [Fact]
    public async Task A_file_that_cannot_be_used_is_served_as_hls_instead()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        var upstream = new FakeHttp(_ => (HttpStatusCode.PartialContent, "not an mp4 at all, only some text"));
        var broken = new ContentRangeHandler(upstream);
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), broken, NullLogger<StreamService>.Instance);
        var (resolved, file) = await streams.PrepareAsync("aqz-KE-bpKQ", default);
        Assert.Null(file);
        Assert.False(resolved.Mp4);
        Assert.Equal([true, false], ytdlp.AskedForMp4);
        Assert.Equal(404, (await Assert.ThrowsAsync<StreamError>(() => streams.FileAsync("aqz-KE-bpKQ", default))).Status);
    }

    [Fact]
    public async Task A_file_YouTube_refuses_is_served_as_hls_instead()
    {
        var ytdlp = new FakeYtDlp { Mp4 = true };
        var upstream = new FakeHttp(_ => (HttpStatusCode.Forbidden, string.Empty));
        using var streams = new StreamService(ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), upstream, NullLogger<StreamService>.Instance);
        var (resolved, file) = await streams.PrepareAsync("aqz-KE-bpKQ", default);
        Assert.Null(file);
        Assert.False(resolved.Mp4);
        Assert.Equal([true, false], ytdlp.AskedForMp4);
    }

    private sealed class ContentRangeHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 32, 33);
            return response;
        }
    }
}

public class RangeAndPaceTests
{
    [Theory]
    [InlineData("bytes=0-", 0, 1000)]
    [InlineData("bytes=10-19", 10, 20)]
    [InlineData("bytes=990-5000", 990, 1000)]
    [InlineData("bytes=-100", 900, 1000)]
    public void A_range_header(string header, long from, long to)
    {
        var range = ByteRange.Parse(header, 1000)!.Value;
        Assert.True(range.Satisfiable);
        Assert.Equal((from, to), (range.From, range.To));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=0-1,5-6")]
    [InlineData("bytes=9-3")]
    [InlineData("items=1-2")]
    public void Anything_odd_gets_the_whole_file(string? header) => Assert.Null(ByteRange.Parse(header, 1000));

    [Fact]
    public void Past_the_end_cannot_be_satisfied() => Assert.False(ByteRange.Parse("bytes=1000-", 1000)!.Value.Satisfiable);

    [Fact]
    public void Reading_back_and_forth_between_picture_and_sound_is_not_a_jump()
    {
        var pace = new ReadAhead(60, 1.5);
        TimeSpan zero = TimeSpan.Zero;
        foreach (var start in new double[] { 500, 495, 505, 498, 530, 520, 559 })
        {
            pace.RequestAt(start, zero);
            Assert.True(pace.MayServe(start, zero, false), $"{start}");
        }

        pace.RequestAt(565, zero);
        Assert.False(pace.MayServe(565, zero, false));   // past 500 + 60
        pace.RequestAt(2000, zero);
        Assert.True(pace.MayServe(2000, zero, false));   // a jump
        pace.RequestAt(100, zero);
        Assert.True(pace.MayServe(100, zero, false));    // and back
    }
}

public class SubtitleTests
{
    private static string Track(string lang, string? tlang = null, string name = "English")
    {
        var address = "https://www.youtube.com/api/timedtext?lang=" + lang + (tlang is null ? "" : "&tlang=" + tlang);
        return JsonSerializer.Serialize(new object[]
        {
            new { ext = "vtt", url = "https://www.youtube.com/v" }, new { ext = "json3", name, url = address },
            new { ext = "json3", protocol = "m3u8_native", url = "https://www.youtube.com/list" },
        });
    }

    private static IReadOnlyList<SubtitleTrack> Choose(string json, string[] wanted, string? spoken)
        => Subtitles.Choose(JsonDocument.Parse(json).RootElement, wanted, spoken);

    [Fact]
    public void Uploaded_tracks_then_the_spoken_language_then_what_was_asked_for()
    {
        var info = $$$"""
            {"subtitles":{"fr":{{{Track("fr", name: "French")}}},"live_chat":{{{Track("x")}}}},
             "automatic_captions":{
               "en-orig":{{{Track("en", name: "English (Original)")}}},
               "en":[{"ext":"json3","name":"English","url":"https://www.youtube.com/api/timedtext?lang=es&tlang=en"}],
               "es-orig":{{{Track("es", name: "Spanish (Original)")}}},
               "de":[{"ext":"json3","name":"German","url":"https://www.youtube.com/api/timedtext?lang=es&tlang=de"},
                     {"ext":"json3","name":"German","url":"https://www.youtube.com/api/timedtext?lang=en&tlang=de"}],
               "fr":{{{Track("en", "fr", "French")}}}}}
            """;
        var tracks = Choose(info, ["de", "fr", "es", "xx"], "en-US");
        Assert.Equal(["u-fr", "a-en", "t-de", "a-es"], tracks.Select(t => t.Key));
        Assert.Equal(["fra", "eng", "deu", "spa"], tracks.Select(t => t.Language));
        Assert.Equal(["French", "English (auto)", "German (auto-translated)", "Spanish (auto)"], tracks.Select(t => t.Label));
        Assert.Contains("lang=en&tlang=de", tracks[2].Url);   // translated from what is spoken
        Assert.DoesNotContain(tracks, t => t.Url.Contains("list", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_any_there_are_none() => Assert.Empty(Choose("""{"subtitles":{}}""", ["en"], null));

    [Fact]
    public void Codes_jellyfin_knows()
    {
        Assert.Equal("heb", Subtitles.ThreeLetter("iw"));
        Assert.Equal("por", Subtitles.ThreeLetter("pt-BR"));
        Assert.Equal("qqq", Subtitles.ThreeLetter("qqq"));
        Assert.Equal(["en", "de"], Subtitles.Languages(" EN, de; en-GB ,../x"));
    }

    private const string Json3 = """
        {"events":[
          {"tStartMs":0,"dDurationMs":5000,"id":1},
          {"tStartMs":1000,"dDurationMs":4000,"segs":[{"utf8":"hello "},{"utf8":"there","tOffsetMs":200}]},
          {"tStartMs":2500,"dDurationMs":10,"aAppend":1,"segs":[{"utf8":"\n"}]},
          {"tStartMs":3000,"dDurationMs":3600000,"segs":[{"utf8":"second\nline"}]}]}
        """;

    [Fact]
    public void Scrolling_captions_show_one_at_a_time()
        => Assert.Equal("1\n00:00:01,000 --> 00:00:03,000\nhello there\n\n2\n00:00:03,000 --> 01:00:03,000\nsecond\nline\n\n", Subtitles.ToSrt(Json3, automatic: true));

    [Fact]
    public void Written_subtitles_keep_their_timing()
        => Assert.Contains("00:00:01,000 --> 00:00:05,000", Subtitles.ToSrt(Json3, automatic: false));

    [Theory]
    [InlineData("<html>")]
    [InlineData("{}")]
    public void Anything_else_is_refused(string text) => Assert.Throws<FormatException>(() => Subtitles.ToSrt(text, false));
}

public class PlayerAnswerTests
{
    [Fact]
    public void Players_are_sent_to_jellyfin_for_the_file_and_the_subtitles()
    {
        var item = Guid.NewGuid();
        var answer = new PlaybackInfoResponse
        {
            MediaSources =
            [
                new MediaSourceInfo
                {
                    Id = "s", Path = "http://127.0.0.1:8096/YouTube/stream/t/video.mp4", Protocol = MediaProtocol.Http,
                    MediaStreams =
                    [
                        new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Path = "http://127.0.0.1:8096/YouTube/stream/t/subtitles/a-en.srt", IsExternalUrl = true, DeliveryUrl = "http://127.0.0.1:8096/YouTube/stream/t/subtitles/a-en.srt" },
                    ],
                },
                new MediaSourceInfo { Id = "other", Path = "/media/film.mkv", Protocol = MediaProtocol.File },
            ],
        };
        PlaybackFilter.ForPlayers(answer, item, "token", "/config/data/youtube-plugin/downloads");
        var ours = answer.MediaSources[0];
        Assert.Equal((MediaProtocol.File, "youtube.mp4"), (ours.Protocol, ours.Path));
        Assert.Equal($"/Videos/{item:N}/s/Subtitles/2/0/Stream.srt?ApiKey=token", ours.MediaStreams[0].DeliveryUrl);
        Assert.Null(ours.MediaStreams[0].Path);
        Assert.Equal("/media/film.mkv", answer.MediaSources[1].Path);
        Assert.DoesNotContain("127.0.0.1", JsonSerializer.Serialize(answer));
    }

    [Fact]
    public void Where_a_download_lies_is_not_told()
    {
        var item = Guid.NewGuid();
        var answer = new PlaybackInfoResponse
        {
            MediaSources =
            [
                new MediaSourceInfo
                {
                    Id = "s", Path = "/config/data/youtube-plugin/downloads/aqz-KE-bpKQ.1080.mp4", Protocol = MediaProtocol.File,
                    MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Path = "http://127.0.0.1:8096/YouTube/stream/t/subtitles/a-en.srt" }],
                },
                new MediaSourceInfo { Id = "near", Path = "/config/data/youtube-plugin/downloads-of-someone/film.mp4", Protocol = MediaProtocol.File },
            ],
        };
        PlaybackFilter.ForPlayers(answer, item, "token", "/config/data/youtube-plugin/downloads");
        Assert.Equal("youtube.mp4", answer.MediaSources[0].Path);
        Assert.Null(answer.MediaSources[0].MediaStreams[0].Path);
        Assert.Equal("/config/data/youtube-plugin/downloads-of-someone/film.mp4", answer.MediaSources[1].Path);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:160.0) Gecko/20100101 Firefox/160.0", true)]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/146.0 Safari/537.36 Edg/146.0", false)]
    public void Only_firefox_is_repackaged(string agent, bool expected) => Assert.Equal(expected, PlaybackFilter.NeedsRepackaging(agent));
}
