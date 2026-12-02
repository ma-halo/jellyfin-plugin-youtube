using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.YouTube.Diagnostics;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// Splits what earlier versions kept together (one file for all proxies, one for all cookie sets, one for each user)
/// into a file for each thing. An old file is removed once its parts are written; one that cannot be read is left
/// where it is, and the stores report it as damaged.
/// </summary>
public static class OldLayout
{
    public static void Move(PluginFolder folder)
    {
        List(folder.OldProxies, folder.Proxies, (_, _) => { }, _ => { });
        // each set's cookies lay beside it as text
        List(folder.OldCookies, folder.Cookies,
            (entry, id) =>
            {
                var text = Path.Combine(folder.Cookies, id + ".txt");
                entry["Text"] = File.Exists(text) ? File.ReadAllText(text) : string.Empty;
            },
            id => File.Delete(Path.Combine(folder.Cookies, id + ".txt")));
        Users(folder);
        Searches(folder);
        DropGoogle(folder);
    }

    /// <summary>
    /// Google sign-in was taken out: the sign-ins (refresh tokens) and the client's secret it left in files are deleted. A
    /// person can still withdraw access at myaccount.google.com/permissions.
    /// </summary>
    private static void DropGoogle(PluginFolder folder)
    {
        var left = new List<string> { Path.Combine(folder.Settings, "google.json") };
        if (Directory.Exists(folder.Users)) left.AddRange(Directory.GetDirectories(folder.Users).Select(own => Path.Combine(own, "google.json")));
        foreach (var file in left.Where(File.Exists))
        {
            folder.Delete(file);
            DebugLog.Write("files", $"deleted {Path.GetRelativePath(folder.Root, file)}: Google sign-in is no longer part of the plugin");
        }
    }

    private static void List(string old, string directory, Action<JsonObject, string> complete, Action<string> tidy)
    {
        if (!File.Exists(old) || Read(old) is not JsonArray list) return;
        var moved = new List<string>();
        for (var place = 0; place < list.Count; place++)
        {
            // an entry that makes no sense becomes a damaged file of its own
            var entry = list[place] as JsonObject;
            var id = entry?["Id"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParseExact(text, "N", out _)
                ? text : Guid.NewGuid().ToString("N");
            var target = Path.Combine(directory, id + ".json");
            if (!File.Exists(target))
            {
                if (entry is not null)
                {
                    entry["Order"] = place;
                    complete(entry, id);
                }

                PluginFolder.Save(target, list[place]);
            }

            moved.Add(id);
        }

        File.Delete(old);
        foreach (var id in moved) tidy(id);
        DebugLog.Write("files", $"split {Path.GetFileName(old)} into {moved.Count} file(s)");
    }

    private static void Users(PluginFolder folder)
    {
        if (!Directory.Exists(folder.Users)) return;
        foreach (var old in Directory.GetFiles(folder.Users, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(old), "N", out var user) || Read(old) is not JsonObject data) continue;
            foreach (var (part, name) in new[] { ("Creators", "creators"), ("Preferences", "preferences") })
            {
                var target = Path.Combine(folder.UserFolder(user), name + ".json");
                if (data[part] is { } value && !File.Exists(target)) PluginFolder.Save(target, value);
            }

            File.Delete(old);
            DebugLog.Write("files", $"split the file of user {user:N} into its parts");
        }
    }

    private static void Searches(PluginFolder folder)
    {
        if (!Directory.Exists(folder.OldSearches)) return;
        foreach (var old in Directory.GetFiles(folder.OldSearches, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(old), "N", out var user)) continue;
            var target = Path.Combine(folder.UserFolder(user), "search.json");
            if (File.Exists(target))
            {
                File.Delete(old);
                continue;
            }

            Directory.CreateDirectory(folder.UserFolder(user));
            File.Move(old, target);
        }

        PluginFolder.Tidy(folder.OldSearches);
    }

    private static JsonNode? Read(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
