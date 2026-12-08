using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Network;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// A damaged file as the settings page shows it. <c>File</c> names it (and is what restoring or deleting it asks for);
/// <c>Kind</c> is "settings", "channels", "user", "proxy", "cookie", "download", "secret" or "other". <c>CopyFrom</c> is when the copy
/// it can be restored from was saved; null: there is none.
/// </summary>
public sealed record Damage(string File, string Kind, string Name, Guid? User, string Problem, string Effect, DateTimeOffset? CopyFrom = null);

/// <summary>The settings files, which the plugin itself looks after.</summary>
public interface IDamagedSettings
{
    IReadOnlyList<DamagedFile> Damaged { get; }

    DateTimeOffset? CopyOf(string path);

    bool Restore(string path);

    /// <summary>Deletes the file and starts again with the usual values.</summary>
    void Reset(string path);
}

/// <summary>
/// The damaged files among everything the plugin stores: restoring one from its copy, or deleting it so that it can be
/// made anew.
/// </summary>
public sealed class DamagedFiles(
    PluginFolder folder, UserStore users, SearchStore searches, ProxyStore proxies, CookieStore cookies, DownloadStore downloads,
    Func<IDamagedSettings?> settings, Action changed, HistoryStore? history = null)
{
    private static readonly Dictionary<string, string> CautiousWords = new()
    {
        ["playback"] = "The usual playback settings apply.",
        ["downloads"] = "Downloading is off, and no download is removed.",
        ["checks"] = "Checking videos in advance is off.",
        ["creators"] = "Folders list up to 200 videos, so that none disappears.",
        ["search"] = "Search is off.",
        ["logging"] = "Debug logging is off.",
    };

    private IReadOnlyList<DamagedFile> Settings => settings()?.Damaged ?? [];

    private List<DamagedFile> Found() => folder.Damaged.Concat(Settings).DistinctBy(d => d.Path).ToList();

    /// <summary>Everything is read first: that is what finds a damaged file.</summary>
    public IReadOnlyList<Damage> All(Func<Guid, string?> userName)
    {
        folder.Secret();
        users.All();
        users.Global.All();
        searches.Owners();
        history?.Owners();
        proxies.All();
        cookies.All();
        downloads.All();
        return Found().Select(d => Describe(d, userName))
            .OrderBy(d => d.Kind, StringComparer.Ordinal).ThenBy(d => d.File, StringComparer.Ordinal).ToList();
    }

    private string Name(string path) => Path.GetRelativePath(folder.Root, path).Replace('\\', '/');

    private Damage Describe(DamagedFile damaged, Func<Guid, string?> userName)
    {
        var path = damaged.Path;
        var parent = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ofSettings = Settings.Any(s => s.Path == path);
        Damage Of(string kind, string name, string effect, Guid? user = null)
            => new(Name(path), kind, name, user, damaged.Problem, effect, ofSettings ? settings()?.CopyOf(path) : folder.CopyOf(path));

        if (path == folder.SecretFile || path == folder.SecretCopy)
        {
            return Of("secret", "The plugin's secret", "No new videos appear and search is off; what is there still plays. "
                + "Deleting it gives every video a new id, so Jellyfin forgets what was watched. If you have a backup, put its \"secret\" file back instead.");
        }

        if (ofSettings)
        {
            return SettingsFiles.GroupOf(path) is { } group
                ? Of("settings", char.ToUpperInvariant(group[0]) + group[1..] + " settings", CautiousWords[group] + " Changes to these settings are not saved.")
                : Of("settings", "The settings file of an earlier version", "Cautious values apply to every setting, and changes are not saved.");
        }

        if (path == users.Global.File)
        {
            return Of("channels", "The channels for everyone", "Their folders stay, but the videos in them cannot be played "
                + "by users who do not follow the creator themselves, and the list cannot be changed.");
        }

        if (path == folder.OldProxies || parent == folder.Proxies)
            return Of("proxy", path == folder.OldProxies ? "The proxy list of an earlier version" : "A proxy",
                "It is not used. While any proxy is set up, nothing goes to YouTube without one.");
        if (path == folder.OldCookies || parent == folder.Cookies)
            return Of("cookie", path == folder.OldCookies ? "The cookie list of an earlier version" : "A cookie set", "It is not used.");
        if (parent == downloads.Folder) return Of("download", "The note of a download (" + stem.Split('.')[0] + ")", "The video is not played from this download.");

        if (parent == folder.Users && Guid.TryParseExact(stem, "N", out var whole))
        {
            return Of("user", Whose(whole) + " data from an earlier version",
                "Nothing of it applies: they cannot search, and their folders stay but their videos cannot be played.", whole);
        }

        if (Path.GetDirectoryName(parent) == folder.Users && Guid.TryParseExact(Path.GetFileName(parent), "N", out var user))
        {
            var (what, effect) = stem switch
            {
                "preferences" => ("preferences", "The server's settings apply to them, and they cannot search."),
                "creators" => ("followed creators", "Their creator folders stay, but the videos in them cannot be played, and the list cannot be changed."),
                "search" => ("search results", "Their search folders stay, but those results cannot be played, and they cannot search."),
                "history" => ("watched and downloaded videos", "Their \"Recently watched\" and \"Downloaded\" folders stay as they are, and nothing is added to them."),
                _ => (stem, "It is not used."),
            };
            return Of("user", $"{Whose(user)} {what}", effect, user);
        }

        return Of("other", stem, "It is not used.");

        string Whose(Guid id) => (userName(id) ?? "A removed user") + "'s";
    }

    /// <summary>
    /// Puts the copy in the place of one of the damaged files; false when it is not one, or has no copy that would do.
    /// </summary>
    public bool Restore(string file)
    {
        if (Found().FirstOrDefault(d => Name(d.Path) == file) is not { } found) return false;
        var restored = Settings.Any(s => s.Path == found.Path) ? settings()?.Restore(found.Path) == true : folder.Restore(found.Path);
        if (!restored) return false;
        DebugLog.Write("admin", $"restored the damaged file {file} from its copy");
        Changed();
        return true;
    }

    /// <summary>Deletes one of the damaged files; false when it is not one. Nothing else can be deleted this way.</summary>
    public bool Delete(string file)
    {
        if (Found().FirstOrDefault(d => Name(d.Path) == file) is not { } found) return false;
        DebugLog.Write("admin", $"deleting the damaged file {file}");
        if (Settings.Any(s => s.Path == found.Path))
        {
            settings()?.Reset(found.Path);
        }
        else if (found.Path == folder.SecretFile || found.Path == folder.SecretCopy)
        {
            folder.NewSecret();
        }
        else
        {
            // a download's note is the only record of its video file, which would otherwise stay for ever
            if (Path.GetDirectoryName(found.Path) == downloads.Folder) folder.Delete(Path.ChangeExtension(found.Path, ".mp4"));
            folder.Delete(found.Path);
        }

        Changed();
        return true;
    }

    // whatever was read from the file, or in its absence, is read and listed again
    private void Changed()
    {
        users.Reload();
        searches.Touch();
        history?.Reload();
        proxies.Reload();
        cookies.Reload();
        changed();
    }
}
