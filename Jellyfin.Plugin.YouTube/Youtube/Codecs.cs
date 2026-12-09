namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// The picture formats YouTube has. Which of them the players here can show without transcoding is the administrator's
/// choice; H.264 plays on nearly everything and goes up to 1080, the others go higher.
/// </summary>
public static class Codecs
{
    public const string H264 = "h264", Vp9 = "vp9", Av1 = "av1";

    /// <summary>The ticked ones; H.264 when none is.</summary>
    public static IReadOnlyList<string> Chosen(bool h264, bool vp9, bool av1)
    {
        var chosen = new List<string>();
        if (h264) chosen.Add(H264);
        if (vp9) chosen.Add(Vp9);
        if (av1) chosen.Add(Av1);
        return chosen.Count > 0 ? chosen : [H264];
    }

    /// <summary>
    /// These, in the order of <paramref name="preferred"/> (like "av1,vp9,h264"); those it does not name follow in the
    /// usual order.
    /// </summary>
    public static IReadOnlyList<string> InOrder(IReadOnlyList<string> codecs, string? preferred)
    {
        var order = (preferred ?? string.Empty).ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return codecs.OrderBy(c => order.IndexOf(c) is >= 0 and var at ? at : order.Count).ToList();
    }

    /// <summary>Which of the three a codec name like "avc1.640028" or "av01.0.08M.08" is; null: another.</summary>
    public static string? Family(string? codec)
    {
        if (codec is null) return null;
        if (codec.StartsWith("avc1", StringComparison.Ordinal) || codec.StartsWith(H264, StringComparison.Ordinal)) return H264;
        if (codec.StartsWith("av01", StringComparison.Ordinal)) return Av1;
        return codec.StartsWith(Vp9, StringComparison.Ordinal) || codec.StartsWith("vp09", StringComparison.Ordinal) ? Vp9 : null;
    }

    /// <summary>Those YouTube offers as MP4 files that can be streamed as they are. Its VP9 files are WebM.</summary>
    public static IReadOnlyList<string> InMp4(IEnumerable<string> codecs) => codecs.Where(c => c is H264 or Av1).ToList();

    /// <summary>A yt-dlp format filter for any of these; empty when there are none.</summary>
    public static string Filter(IReadOnlyList<string> codecs)
    {
        var names = codecs.Select(c => c switch { H264 => "avc1|h264", Vp9 => "vp0?9", Av1 => "av01", _ => null }).Where(n => n is not null).ToList();
        return names.Count > 0 ? $"[vcodec~='^({string.Join('|', names)})']" : string.Empty;
    }
}
