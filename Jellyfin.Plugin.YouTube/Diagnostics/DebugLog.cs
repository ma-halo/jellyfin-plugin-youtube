using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.YouTube.Diagnostics;

/// <summary>
/// The debug log: with "Debug logging" switched on, every search, question to yt-dlp and YouTube, and playback decision
/// is written to <c>YouTube_&lt;date&gt;.log</c> in Jellyfin's log folder (Dashboard → Logs). Reached from everywhere
/// through this one place, so that nothing has to be handed a logger for it; does nothing until <see cref="Use"/>.
/// </summary>
public static class DebugLog
{
    private static volatile DebugLogFile? _file;
    private static volatile Func<Guid, string?>? _names;

    /// <summary>Whether anything is written. Ask first where putting a message together costs something.</summary>
    public static bool On => _file?.Enabled == true;

    public static void Use(DebugLogFile? file, Func<Guid, string?>? userNames = null)
    {
        _file = file;
        _names = userNames;
    }

    /// <summary>The name of today's file, when something has been written to it.</summary>
    public static string? Today => _file?.Today;

    /// <summary>One line. <paramref name="area"/> says which part of the plugin: "search", "play", "yt-dlp"…</summary>
    public static void Write(string area, string message) => _file?.Write(area, message);

    /// <summary>A user as the log names them: by name where known, else the start of their id.</summary>
    public static string User(Guid user) => _names?.Invoke(user) ?? user.ToString("N")[..8];
}

/// <summary>
/// Writes the log file: a line at a time, with keys, sign-ins and signed addresses masked. Jellyfin's own "Clean Log
/// Directory" task removes old files.
/// </summary>
public sealed partial class DebugLogFile(
    string folder, Func<bool> enabled, Func<IEnumerable<string>>? header = null, Func<DateTimeOffset>? clock = null, long largest = 100_000_000)
{
    private const int LongestLine = 4000;
    private readonly Lock _writing = new();
    private string? _current;
    private bool _full;
    private string? _fullFile;

    public bool Enabled => enabled();

    public string? Today
    {
        get
        {
            var name = FileName(clock?.Invoke() ?? DateTimeOffset.Now);
            return File.Exists(Path.Combine(folder, name)) ? name : null;
        }
    }

    public static string FileName(DateTimeOffset day) => $"YouTube_{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log";

    // googlevideo addresses carry a signature and the server's public address, in the path or the query
    [GeneratedRegex(@"(https?://[A-Za-z0-9.-]*googlevideo\.com)[/?][^\s'""]*", RegexOptions.IgnoreCase)]
    private static partial Regex MediaAddress();

    // our own stream addresses carry the ticket that opens them
    [GeneratedRegex(@"(/YouTube/stream/)[^/\s'""]+")]
    private static partial Regex Ticket();

    [GeneratedRegex(@"\b(ApiKey|api_key|access_token|refresh_token|id_token|client_secret|device_code|key|token|sig|signature|lsig|ip)=(""[^""]*""|[^&\s'"",;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    [GeneratedRegex(@"(Bearer |Cookie: |Set-Cookie: )[^\r\n'""]+", RegexOptions.IgnoreCase)]
    private static partial Regex Header();

    // a proxy's address with its user name and password
    [GeneratedRegex(@"\b((?:https?|socks4a?|socks5h?)://)[^/\s'""]*@", RegexOptions.IgnoreCase)]
    private static partial Regex Credentials();

    // yt-dlp quotes a line of a cookies file it cannot read
    [GeneratedRegex(@"(skipping cookie file entry due to [^:]*): .*", RegexOptions.IgnoreCase)]
    private static partial Regex CookieLine();

    /// <summary>A message as it may be written: one line, nothing in it that opens anything.</summary>
    public static string Clean(string message)
    {
        var text = Credentials().Replace(message, "$1…@");
        text = CookieLine().Replace(text, "$1: …");
        text = MediaAddress().Replace(text, "$1/…");
        text = Ticket().Replace(text, "$1…");
        text = Secret().Replace(text, "$1=…");
        text = Header().Replace(text, "$1…");
        var line = new StringBuilder(Math.Min(text.Length, LongestLine));
        foreach (var c in text)
        {
            // a video title must not be able to start a line of its own
            line.Append(char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029 ? ' ' : c);
            if (line.Length >= LongestLine) return line.Append('…').ToString();
        }

        return line.ToString();
    }

    /// <summary>The next line is preceded by the settings again: they have changed.</summary>
    public void Restate()
    {
        lock (_writing) _current = null;
    }

    public void Write(string area, string message)
    {
        if (!Enabled)
        {
            Restate();   // switched on again, the file says anew what the settings are
            return;
        }

        var now = clock?.Invoke() ?? DateTimeOffset.Now;
        var path = Path.Combine(folder, FileName(now));
        try
        {
            lock (_writing)
            {
                var lines = new StringBuilder();
                if (_current != path)
                {
                    _full = _full && _fullFile == path;
                    _current = path;
                    foreach (var line in header?.Invoke() ?? []) Add(lines, now, "settings", line);
                }

                if (_full) return;
                Add(lines, now, area, message);
                Directory.CreateDirectory(folder);
                if (File.Exists(path) && new FileInfo(path).Length > largest)
                {
                    _full = true;
                    _fullFile = path;
                    lines.Clear();
                    Add(lines, now, "log", "this file is full: nothing more is written to it today");
                }

                File.AppendAllText(path, lines.ToString());
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // a log that cannot be written must not stop what it is about
        }
    }

    private static void Add(StringBuilder to, DateTimeOffset now, string area, string message)
        => to.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)).Append("] [")
            .Append(area).Append("] ").Append(Clean(message)).Append('\n');
}
