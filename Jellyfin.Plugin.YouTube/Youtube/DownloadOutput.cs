using System.Globalization;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>How far a download is: bytes fetched, and of how many when that is known.</summary>
public sealed record DownloadStep(long Bytes, long? Total);

/// <summary>The finished file, and what is in it.</summary>
public sealed record Downloaded(string File, int? Width, int? Height, string? Codec, int? Fps = null);

/// <summary>
/// The lines yt-dlp prints while downloading, as asked for by <see cref="Arguments"/>. The picture and the sound are
/// fetched one after the other, each counting from zero.
/// </summary>
public sealed class DownloadOutput
{
    public static readonly IReadOnlyList<string> Arguments =
    [
        "--no-simulate", "--progress", "--newline", "--progress-delta", "1",
        "--progress-template", "download:YTP|%(info.format_id)s|%(progress.downloaded_bytes)s|%(progress.total_bytes,progress.total_bytes_estimate)s",
        "--print", "before_dl:YTSIZE|%(filesize,filesize_approx)s",
        "--print", "after_move:YTFILE|%(width)s|%(height)s|%(vcodec)s|%(fps)s|%(filepath)s",
    ];

    private readonly Dictionary<string, (long Done, long? Of)> _parts = [];
    private long? _expected;

    public Downloaded? File { get; private set; }

    /// <summary>Reads one line; a step when it says something about how far the download is.</summary>
    public DownloadStep? Read(string line)
    {
        if (line.StartsWith("YTSIZE|", StringComparison.Ordinal))
        {
            _expected = Number(line[7..]);
            return new DownloadStep(0, _expected);
        }

        if (line.StartsWith("YTFILE|", StringComparison.Ordinal))
        {
            var parts = line.Split('|', 6);
            if (parts.Length == 6)
                File = new Downloaded(parts[5], (int?)Number(parts[1]), (int?)Number(parts[2]), parts[3] is "NA" or "none" ? null : parts[3], (int?)Number(parts[4]));
            return null;
        }

        var fields = line.Split('|');
        if (fields is not ["YTP", var part, var done, var of] || Number(done) is not { } bytes) return null;
        _parts[part] = (bytes, Number(of));
        var fetched = _parts.Values.Sum(p => p.Done);
        var total = _expected ?? (_parts.Values.All(p => p.Of is not null) ? _parts.Values.Sum(p => p.Of) : null);
        return new DownloadStep(fetched, total);
    }

    private static long? Number(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and < 1e15 ? (long)value : null;
}
