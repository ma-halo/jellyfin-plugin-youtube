using System.Text;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;

namespace Jellyfin.Plugin.YouTube.Network;

/// <summary>
/// One account's cookies. <c>Text</c> is the cookies themselves, as a Netscape cookies file; <c>Version</c> changes when
/// an administrator replaces them.
/// </summary>
public sealed record CookieEntry(
    string Id, string Name, bool Enabled, Health Health, CookieInfo Info, int Version, DateTimeOffset ChangedAt, string Text = "", int Order = 0)
    : IRouteEntry
{
    // never the cookies, wherever an entry may end up written out
    public override string ToString() => $"cookies '{Name}'";
}

/// <summary>A copy of a cookie set for one run of yt-dlp, which writes what YouTube changed back into it.</summary>
public sealed class CookieLease(string path, string id, int version) : IDisposable
{
    public string Path { get; } = path;

    public string Id { get; } = id;

    public int Version { get; } = version;

    public void Dispose() => File.Delete(Path);
}

/// <summary>
/// The cookie sets everyone's requests to YouTube are signed in with, one file each in <c>youtube-plugin/cookies</c>:
/// readable by Jellyfin's account only, and never handed out again. A <c>cookies.txt</c> put into the plugin's folder
/// is taken in.
/// </summary>
public sealed class CookieStore(PluginFolder folder, Func<DateTimeOffset>? clock = null)
    : RouteList<CookieEntry>(folder, folder.Cookies, folder.OldCookies, "cookie", clock)
{
    public const int Most = 50;
    private const string NoSignIn = "no YouTube sign-in in these cookies: export them while signed in to YouTube";
    private const string RunOut = "the sign-in in these cookies has run out: export them again";

    private readonly PluginFolder _files = folder;

    private string Legacy => Path.Combine(_files.Root, "cookies.txt");

    protected override CookieEntry With(CookieEntry entry, Health health) => entry with { Health = health };

    protected override CookieEntry Placed(CookieEntry entry, int order) => entry with { Order = order };

    protected override bool Sound(CookieEntry entry)
    {
        if (entry.Info is null || string.IsNullOrEmpty(entry.Text)) return false;
        try
        {
            return CookieText.Parse(entry.Text).Count > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    protected override List<CookieEntry> Load()
    {
        var entries = base.Load();
        if (!File.Exists(Legacy)) return entries;
        try
        {
            var cookies = CookieText.Parse(File.ReadAllText(Legacy));
            var entry = Placed(New("cookies.txt", cookies), entries.Count == 0 ? 0 : entries.Max(e => e.Order) + 1);
            _files.Keep(Path.Combine(_files.Cookies, entry.Id + ".json"), entry);
            entries.Add(entry);
            File.Move(Legacy, Legacy + ".imported", overwrite: true);
            DebugLog.Write("network", "took in the cookies.txt found in the plugin's folder");
        }
        catch (Exception exception) when (exception is FormatException or IOException)
        {
            DebugLog.Write("network", $"the cookies.txt in the plugin's folder could not be taken in: {exception.Message}");
        }

        return entries;
    }

    private CookieEntry New(string name, IReadOnlyList<Cookie> cookies)
    {
        var info = CookieText.Describe(cookies, Now);
        return new CookieEntry(Guid.NewGuid().ToString("N"), name, true, Judge(info), info, 1, Now, CookieText.Write(cookies));
    }

    private Health Judge(CookieInfo info) => info.SignedIn ? Health.Unknown
        : new Health(true, info.Expires <= Now ? RunOut : NoSignIn, Now);

    private static IReadOnlyList<Cookie> Read(string? text)
    {
        try
        {
            return CookieText.Parse(text);
        }
        catch (FormatException exception)
        {
            throw new Refusal(422, "these cookies cannot be used: " + exception.Message);
        }
    }

    private static string Named(string? name, string otherwise)
    {
        var text = (name ?? string.Empty).Trim();
        return text.Length == 0 ? otherwise : text.Length > 100 ? text[..100] : text;
    }

    public CookieEntry Add(string? name, string? text)
    {
        var cookies = Read(text);
        lock (Changing)
        {
            if (Entries().Count >= Most) throw new Refusal(409, $"at most {Most} cookie sets");
            return Append(New(Named(name, $"Account {Entries().Count + 1}"), cookies));
        }
    }

    /// <summary>
    /// A cookie set from a backup, read and judged as an added one is. It keeps its id when that is one of ours, else it
    /// gets a new one. Nothing is saved.
    /// </summary>
    public CookieEntry Checked(CookieEntry backedUp)
    {
        var entry = New(Named(backedUp.Name, "Imported account"), Read(backedUp.Text));
        return entry with { Id = Guid.TryParseExact(backedUp.Id, "N", out _) ? backedUp.Id : entry.Id, Enabled = backedUp.Enabled };
    }

    /// <summary>Saves a checked set: in the place of the one with its id, else at the end of the list.</summary>
    public void Put(CookieEntry entry)
    {
        lock (Changing)
        {
            if (Get(entry.Id) is null) Append(entry);
            // a new version: a run still holding the old cookies must not write them back over these
            else Update(entry.Id, old => entry with { Order = old.Order, Version = old.Version + 1 });
        }
    }

    /// <summary>Renames, switches on or off, or replaces the cookies; new ones are judged afresh.</summary>
    public CookieEntry Change(string id, string? name, string? text, bool? enabled)
    {
        var cookies = string.IsNullOrWhiteSpace(text) ? null : Read(text);
        lock (Changing)
        {
            if (Get(id) is not { } old) throw new Refusal(404, "no such cookie set");
            var next = old with { Name = Named(name, old.Name), Enabled = enabled ?? old.Enabled };
            if (cookies is not null)
            {
                var info = CookieText.Describe(cookies, Now);
                next = next with { Info = info, Health = Judge(info), Version = old.Version + 1, ChangedAt = Now, Text = CookieText.Write(cookies) };
            }

            return Update(id, _ => next)!;
        }
    }

    public override CookieEntry? Pick(IReadOnlySet<string>? excluded = null)
    {
        // a sign-in that has run out since it was added is found here
        foreach (var entry in All().Where(e => Usable(e) && e.Info.Expires <= Now)) Fail(entry.Id, RunOut);
        return base.Pick(excluded);
    }

    /// <summary>A private copy for one run; null when the cookies are gone.</summary>
    public CookieLease? Lease(string id)
    {
        lock (Changing)
        {
            if (Get(id) is not { } entry) return null;
            var path = Path.Combine(Path.GetTempPath(), "ytplugin-" + Guid.NewGuid().ToString("N"));
            PluginFolder.Write(path, Encoding.UTF8.GetBytes(entry.Text));
            return new CookieLease(path, id, entry.Version);
        }
    }

    /// <summary>
    /// Keeps what YouTube changed in the cookies during a run, so that they stay good for longer: only while they are
    /// still signed in, and only if nobody replaced them meanwhile.
    /// </summary>
    public void KeepChanges(CookieLease lease)
    {
        try
        {
            var cookies = CookieText.Parse(File.ReadAllText(lease.Path));
            var info = CookieText.Describe(cookies, Now);
            if (!info.SignedIn) return;
            lock (Changing)
            {
                if (Get(lease.Id) is not { } entry || entry.Version != lease.Version || !entry.Info.SignedIn) return;
                var text = CookieText.Write(cookies);
                if (entry.Text == text) return;
                Update(lease.Id, e => e with { Info = info, Text = text });
                DebugLog.Write("network", $"cookie '{entry.Name}': kept the changes YouTube made");
            }
        }
        catch (Exception exception) when (exception is FormatException or IOException)
        {
            // what was stored stays
        }
    }
}
