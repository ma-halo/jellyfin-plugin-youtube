using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>One segment of YouTube's playlist: where it really is, and when in the video it begins.</summary>
public sealed record Segment(string Url, double Start);

/// <summary>A playlist as players get it, and what each of its local names stands for.</summary>
public sealed record MediaPlaylist(string Text, IReadOnlyDictionary<long, Segment> Segments, Segment? Init);

/// <summary>
/// Turns YouTube's media playlists into ours: the same list with the same times, every address replaced by a local one,
/// so a segment is fetched from YouTube only when a player asks for it. Pure.
/// </summary>
public static class Hls
{
    public const string Video = "v", Audio = "a";

    /// <summary>Tags of low-latency HLS that carry addresses: players do fine without them.</summary>
    private static readonly string[] Dropped = ["#EXT-X-PART", "#EXT-X-PRELOAD-HINT", "#EXT-X-RENDITION-REPORT", "#EXT-X-SERVER-CONTROL"];

    /// <summary>
    /// Segment names are <c>{track}/{sequence number}.{extension}</c>, relative to the playlist. The numbers are the
    /// playlist's own, so they mean the same after the addresses are renewed, and as a live list moves on.
    /// </summary>
    public static MediaPlaylist Rewrite(string upstream, Uri source, string track)
    {
        var lines = upstream.Split('\n', StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new FormatException("not an HLS playlist");
        var fragmented = lines.Any(l => l.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal));
        // ffmpeg checks that a segment's name fits its content
        var extension = fragmented ? "m4s" : track == Audio ? "aac" : "ts";

        var text = new StringBuilder();
        var segments = new Dictionary<long, Segment>();
        Segment? init = null;
        long number = 0;
        double start = 0, duration = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0 || Dropped.Any(tag => line.StartsWith(tag, StringComparison.Ordinal))) continue;
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) throw new FormatException("this is a master playlist, not a media playlist");
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) && !line.Contains("METHOD=NONE", StringComparison.Ordinal))
                throw new FormatException("the stream is encrypted");
            if (line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal)) throw new FormatException("byte-range playlists are not supported");

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                number = long.Parse(line.AsSpan(line.IndexOf(':') + 1), CultureInfo.InvariantCulture);
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                duration = double.Parse(line[8..].Split(',')[0], CultureInfo.InvariantCulture);

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var from = line.IndexOf("URI=\"", StringComparison.Ordinal);
                var to = from < 0 ? -1 : line.IndexOf('"', from + 5);
                if (to < 0 || init is not null || line.Contains("BYTERANGE", StringComparison.Ordinal)) throw new FormatException("unsupported initialisation segment");
                init = new Segment(new Uri(source, line[(from + 5)..to]).AbsoluteUri, 0);
                text.Append("#EXT-X-MAP:URI=\"").Append(track).Append("/init.mp4\"\n");
            }
            else if (line.StartsWith('#'))
            {
                text.Append(line).Append('\n');
            }
            else
            {
                segments[number] = new Segment(new Uri(source, line).AbsoluteUri, start);
                text.Append(track).Append('/').Append(number.ToString(CultureInfo.InvariantCulture)).Append('.').Append(extension).Append('\n');
                start += duration;
                number++;
            }
        }

        return new MediaPlaylist(text.ToString(), segments, init);
    }

    /// <summary>The master playlist of one playback: the video, and its separate sound when there is one.</summary>
    public static string Master(string session, long bandwidth, int? width, int? height, double? fps, bool separateAudio)
    {
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:4\n");
        if (separateAudio)
            text.Append("#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"audio\",DEFAULT=YES,AUTOSELECT=YES,URI=\"")
                .Append(session).Append('/').Append(Audio).Append(".m3u8\"\n");
        text.Append("#EXT-X-STREAM-INF:BANDWIDTH=").Append(bandwidth.ToString(CultureInfo.InvariantCulture));
        if (width is > 0 && height is > 0) text.Append(CultureInfo.InvariantCulture, $",RESOLUTION={width}x{height}");
        if (fps is > 0) text.Append(",FRAME-RATE=").Append(fps.Value.ToString("0.###", CultureInfo.InvariantCulture));
        if (separateAudio) text.Append(",AUDIO=\"audio\"");
        return text.Append('\n').Append(session).Append('/').Append(Video).Append(".m3u8\n").ToString();
    }
}
