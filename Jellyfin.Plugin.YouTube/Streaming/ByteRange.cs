using System.Globalization;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>One <c>Range: bytes=…</c> request: from <c>From</c> up to, not including, <c>To</c>. Pure.</summary>
public readonly record struct ByteRange(long From, long To, bool Satisfiable)
{
    /// <summary>Null for no range, or one this cannot read (several ranges included): the whole is then sent, as HTTP allows.</summary>
    public static ByteRange? Parse(string? header, long length)
    {
        if (header is null || !header.StartsWith("bytes=", StringComparison.Ordinal) || header.Contains(',', StringComparison.Ordinal)) return null;
        if (header[6..].Trim().Split('-') is not [var first, var last]) return null;
        static long? Number(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        if (first.Length == 0)   // the last N bytes
            return Number(last) is { } suffix ? new ByteRange(Math.Max(0, length - suffix), length, suffix > 0) : null;
        if (Number(first) is not { } from) return null;
        var end = last.Length == 0 ? length - 1 : Number(last);
        if (end is not { } to || (last.Length > 0 && to < from)) return null;
        return new ByteRange(from, Math.Min(to, length - 1) + 1, from < length);
    }
}
