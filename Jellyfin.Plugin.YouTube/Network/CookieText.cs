using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.YouTube.Network;

/// <summary>One cookie as a Netscape cookies file has it.</summary>
public sealed record Cookie(string Domain, bool Subdomains, string Path, bool Secure, long Expires, string Name, string Value, bool HttpOnly);

/// <summary>What can be said about a cookie set without showing it. <c>Expires</c>: when the sign-in runs out.</summary>
public sealed record CookieInfo(int Cookies, bool SignedIn, DateTimeOffset? Expires);

/// <summary>
/// Reads cookies as people export them (a Netscape <c>cookies.txt</c>, or the JSON of a browser extension such as
/// Cookie-Editor), keeps those of YouTube and Google, and writes the file yt-dlp reads.
/// </summary>
public static class CookieText
{
    public const int Largest = 1_000_000;
    private const string HttpOnlyMark = "#HttpOnly_";
    private static readonly string[] Sessions = ["SAPISID", "__Secure-1PAPISID", "__Secure-3PAPISID"];

    /// <summary>The YouTube and Google cookies in a text; throws <see cref="FormatException"/> saying what is wrong.</summary>
    public static IReadOnlyList<Cookie> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("there is nothing in it");
        if (text.Length > Largest) throw new FormatException("it is too large to be a cookies file");
        var trimmed = text.TrimStart((char)0xFEFF, ' ', '\r', '\n', '\t');
        var all = trimmed.StartsWith('[') || trimmed.StartsWith('{') ? Json(trimmed) : Netscape(trimmed);
        var ours = all.Where(c => IsOurs(c.Domain)).DistinctBy(c => (c.Domain, c.Path, c.Name)).ToList();
        if (ours.Count == 0)
            throw new FormatException(all.Count > 0 ? "none of its cookies are YouTube's or Google's" : "no cookies could be read: give a Netscape cookies.txt, or a JSON export");
        return ours;
    }

    private static bool IsOurs(string domain)
    {
        var name = domain.TrimStart('.').ToLowerInvariant();
        return new[] { "youtube.com", "google.com", "youtube-nocookie.com" }.Any(d => name == d || name.EndsWith("." + d, StringComparison.Ordinal));
    }

    private static bool Clean(params string[] fields) => fields.All(f => f.IndexOfAny(['\t', '\r', '\n', '\0']) < 0);

    private static List<Cookie> Netscape(string text)
    {
        var cookies = new List<Cookie>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var httpOnly = line.StartsWith(HttpOnlyMark, StringComparison.Ordinal);
            if (httpOnly) line = line[HttpOnlyMark.Length..];
            else if (line.StartsWith('#') || line.Length == 0) continue;
            var f = line.Split('\t');
            if (f.Length < 7) f = line.Split((char[]?)null, 7, StringSplitOptions.RemoveEmptyEntries);   // tabs lost on the way
            if (f.Length != 7 || !double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var expires) || !Clean(f[5], f[6])) continue;
            cookies.Add(new Cookie(f[0], f[1].Equals("TRUE", StringComparison.OrdinalIgnoreCase), f[2],
                f[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase), Seconds(expires), f[5], f[6], httpOnly));
        }

        return cookies;
    }

    private static List<Cookie> Json(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new FormatException("it looks like JSON but cannot be read");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cookies", out var inner)) root = inner;
            if (root.ValueKind != JsonValueKind.Array) throw new FormatException("a JSON export is a list of cookies");
            var cookies = new List<Cookie>();
            foreach (var c in root.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object))
            {
                string? Text(string key) => c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                bool Flag(string key) => c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
                double Number(params string[] keys) => keys.Select(k => c.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null)
                    .FirstOrDefault(n => n is not null) ?? 0;
                if (Text("domain") is not { Length: > 0 } domain || Text("name") is not { Length: > 0 } name || Text("value") is not { } value) continue;
                var path = Text("path") ?? "/";
                if (!Clean(domain, path, name, value)) continue;
                var subdomains = c.TryGetProperty("hostOnly", out var host) ? host.ValueKind != JsonValueKind.True : domain.StartsWith('.');
                if (subdomains && !domain.StartsWith('.')) domain = "." + domain;
                cookies.Add(new Cookie(domain, subdomains, path, Flag("secure"), Seconds(Number("expirationDate", "expires")), name, value, Flag("httpOnly")));
            }

            return cookies;
        }
    }

    // 0 or less: a cookie that ends with the browser; browsers store some expiries in milliseconds
    private static long Seconds(double value) => value is > 0 and < 1e15 ? (long)(value > 1e11 ? value / 1000 : value) : 0;

    public static string Write(IEnumerable<Cookie> cookies)
    {
        var text = new StringBuilder("# Netscape HTTP Cookie File\n");
        foreach (var c in cookies)
        {
            text.Append(c.HttpOnly ? HttpOnlyMark : string.Empty).Append(c.Domain).Append('\t').Append(c.Subdomains ? "TRUE" : "FALSE").Append('\t')
                .Append(c.Path).Append('\t').Append(c.Secure ? "TRUE" : "FALSE").Append('\t').Append(c.Expires.ToString(CultureInfo.InvariantCulture))
                .Append('\t').Append(c.Name).Append('\t').Append(c.Value).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Signed in as yt-dlp judges it: YouTube's <c>LOGIN_INFO</c> and one of the session cookies, not run out.</summary>
    public static CookieInfo Describe(IReadOnlyList<Cookie> cookies, DateTimeOffset now)
    {
        var youtube = cookies.Where(c => c.Domain.TrimStart('.').EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase)).ToList();
        bool Alive(Cookie c) => c.Expires == 0 || c.Expires > now.ToUnixTimeSeconds();
        var login = youtube.Where(c => c.Name == "LOGIN_INFO").ToList();
        var session = youtube.Where(c => Sessions.Contains(c.Name)).ToList();
        if (login.Count == 0 || session.Count == 0) return new CookieInfo(cookies.Count, false, null);

        // the sign-in ends when either kind has run out
        long End(List<Cookie> kind) => kind.Any(c => c.Expires == 0) ? long.MaxValue : kind.Max(c => c.Expires);
        var end = Math.Min(End(login), End(session));
        return new CookieInfo(cookies.Count, login.Any(Alive) && session.Any(Alive),
            end is long.MaxValue or > 253402300799 ? null : DateTimeOffset.FromUnixTimeSeconds(end));
    }
}
