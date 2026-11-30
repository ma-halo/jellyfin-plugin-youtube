using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>
/// A subtitle track of a video. <c>Key</c> names it in our address, <c>Language</c> is the three-letter code Jellyfin
/// matches a user's preference with, <c>Automatic</c> means YouTube's speech recognition (or its translation).
/// </summary>
public sealed record SubtitleTrack(string Key, string Language, string Label, string Url, bool Automatic);

/// <summary>Which of YouTube's subtitle tracks to offer, and turning one into SubRip. Pure.</summary>
public static partial class Subtitles
{
    private const int MaxUploaded = 40;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex SafeCode();

    private static readonly Dictionary<string, string> Renamed = new() { ["iw"] = "he", ["in"] = "id", ["ji"] = "yi", ["jw"] = "jv" };

    private static string Primary(string code)
    {
        var primary = code.Split('-', '_')[0].ToLowerInvariant();
        return Renamed.GetValueOrDefault(primary, primary);
    }

    public static string ThreeLetter(string code)
    {
        var primary = Primary(code);
        try
        {
            return CultureInfo.GetCultureInfo(primary, predefinedOnly: true).ThreeLetterISOLanguageName is { Length: 3 } three ? three : primary;
        }
        catch (CultureNotFoundException)
        {
            return primary;
        }
    }

    /// <summary>"en, de" → the two-letter codes.</summary>
    public static IReadOnlyList<string> Languages(string? setting) => (setting ?? string.Empty)
        .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Where(c => SafeCode().IsMatch(c)).Select(Primary).Distinct().Take(10).ToList();

    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static IEnumerable<JsonProperty> Tracks(JsonElement info, string key) =>
        info.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v.EnumerateObject() : Enumerable.Empty<JsonProperty>();

    private sealed record Offer(string Url, string? Name, string? Spoken, string? TranslatedTo);

    private static List<Offer> Offers(JsonElement formats)
    {
        var found = new List<Offer>();
        if (formats.ValueKind != JsonValueKind.Array) return found;
        foreach (var format in formats.EnumerateArray())
        {
            if (Text(format, "ext") != "json3" || Text(format, "url") is not { } url || Text(format, "protocol") is { } protocol && protocol != "https") continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address)) continue;
            var query = address.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]));
            found.Add(new Offer(url, Text(format, "name"), query.GetValueOrDefault("lang"), query.GetValueOrDefault("tlang")));
        }

        return found;
    }

    /// <summary>
    /// Every uploaded track; YouTube's automatic one for the language spoken, when nobody uploaded that language; and
    /// for each of <paramref name="wanted"/> not covered, the automatic track in it or its translation.
    /// </summary>
    public static IReadOnlyList<SubtitleTrack> Choose(JsonElement info, IReadOnlyList<string> wanted, string? audioLanguage)
    {
        var chosen = new List<SubtitleTrack>();
        var covered = new HashSet<string>();
        foreach (var track in Tracks(info, "subtitles").Where(t => t.Name != "live_chat" && SafeCode().IsMatch(t.Name)))
        {
            if (chosen.Count >= MaxUploaded) break;
            if (Offers(track.Value).FirstOrDefault() is not { } offer) continue;
            chosen.Add(new SubtitleTrack("u-" + track.Name, ThreeLetter(track.Name), offer.Name ?? track.Name, offer.Url, false));
            covered.Add(Primary(track.Name));
        }

        var automatic = Tracks(info, "automatic_captions").Where(t => SafeCode().IsMatch(t.Name)).ToDictionary(t => t.Name, t => t.Value);
        // what is spoken: the audio track says, or there is only one "original"
        var originals = automatic.Keys.Where(k => k.EndsWith("-orig", StringComparison.Ordinal)).Select(k => Primary(k[..^5])).Distinct().ToList();
        var spoken = audioLanguage is { Length: > 0 } ? Primary(audioLanguage) : originals.Count == 1 ? originals[0] : null;

        void Add(string key, string language, Offer offer, string kind)
        {
            // YouTube's names say "(Original)" themselves; ours says what the track is
            var name = (offer.Name ?? language).Replace(" (Original)", string.Empty, StringComparison.Ordinal);
            chosen.Add(new SubtitleTrack(key, ThreeLetter(language), $"{name} ({kind})", offer.Url, true));
            covered.Add(language);
        }

        IEnumerable<(string Key, Offer Offer)> In(string language) => automatic
            .Where(t => Primary(t.Key.EndsWith("-orig", StringComparison.Ordinal) ? t.Key[..^5] : t.Key) == language)
            .OrderByDescending(t => t.Key.EndsWith("-orig", StringComparison.Ordinal))
            .SelectMany(t => Offers(t.Value).Select(o => (t.Key, o)));

        if (spoken is not null && !covered.Contains(spoken)
            && In(spoken).Select(x => x.Offer).FirstOrDefault(o => o.TranslatedTo is null) is { } original)
        {
            Add("a-" + spoken, spoken, original, "auto");
        }

        foreach (var language in wanted.Where(w => !covered.Contains(w)))
        {
            var offers = In(language).Select(x => x.Offer).ToList();
            if (offers.FirstOrDefault(o => o.TranslatedTo is null && o.Spoken is { } s && Primary(s) == language) is { } direct)
                Add("a-" + language, language, direct, "auto");
            else if ((offers.FirstOrDefault(o => o.TranslatedTo is not null && o.Spoken is { } s && Primary(s) == spoken)
                ?? offers.FirstOrDefault(o => o.TranslatedTo is not null)) is { } translated)
                Add("t-" + language, language, translated, "auto-translated");
        }

        return chosen.DistinctBy(t => t.Key).ToList();
    }

    /// <summary>
    /// SubRip from YouTube's <c>json3</c> form. Automatic captions scroll, each line staying while the next appears:
    /// there a cue ends where the next begins, so only one shows at a time. Throws <see cref="FormatException"/>.
    /// </summary>
    public static string ToSrt(string json3, bool automatic)
    {
        var cues = new List<(long Start, long Length, string Text)>();
        try
        {
            using var document = JsonDocument.Parse(json3);
            if (!document.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                throw new FormatException("these are not subtitles");
            foreach (var entry in events.EnumerateArray())
            {
                if (!entry.TryGetProperty("segs", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
                var text = string.Concat(segments.EnumerateArray().Select(s => Text(s, "utf8")));
                var lines = text.Split('\n').Select(l => l.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("​", string.Empty, StringComparison.Ordinal).Trim())
                    .Where(l => l.Length > 0);
                var joined = string.Join('\n', lines);
                if (joined.Length == 0 || !entry.TryGetProperty("tStartMs", out var start) || !start.TryGetInt64(out var from) || from < 0) continue;
                var length = entry.TryGetProperty("dDurationMs", out var d) && d.TryGetInt64(out var ms) ? ms : 0;
                cues.Add((from, length, joined));
            }
        }
        catch (JsonException)
        {
            throw new FormatException("these are not subtitles");
        }

        cues = cues.OrderBy(c => c.Start).ToList();
        var srt = new StringBuilder();
        for (var i = 0; i < cues.Count; i++)
        {
            var (start, length, text) = cues[i];
            long? next = i + 1 < cues.Count ? cues[i + 1].Start : null;
            var end = length > 0 ? start + length : next ?? start + 3000;
            if (automatic && next is { } n && n > start && n < end) end = n;
            if (end <= start) end = start + 500;
            srt.Append(i + 1).Append('\n').Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n').Append(text).Append("\n\n");
        }

        return srt.ToString();
    }

    private static string Stamp(long milliseconds)
    {
        var t = TimeSpan.FromMilliseconds(milliseconds);
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}");
    }
}
