using System.Reflection;
using System.Text.Json;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// The server's settings, one file for each group in <c>youtube-plugin/settings</c>, in place of the single XML file
/// Jellyfin would keep. A damaged file costs its group only: cautious values apply to it, and it is not written until
/// an administrator restores or deletes it.
/// </summary>
public sealed class SettingsFiles(PluginFolder folder)
{
    public static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>
    {
        ["display"] = [nameof(PluginConfiguration.CollectionName)],
        ["playback"] =
        [
            nameof(PluginConfiguration.MaxHeight), nameof(PluginConfiguration.PreferredMinHeight), nameof(PluginConfiguration.CodecH264),
            nameof(PluginConfiguration.CodecVp9), nameof(PluginConfiguration.CodecAv1), nameof(PluginConfiguration.DirectPlay),
            nameof(PluginConfiguration.AllowPlayNext),
            nameof(PluginConfiguration.SubtitleLanguages), nameof(PluginConfiguration.ReadAheadSeconds), nameof(PluginConfiguration.ReadAheadSpeed),
        ],
        ["downloads"] =
        [
            nameof(PluginConfiguration.AllowDownloads), nameof(PluginConfiguration.PreferDownload), nameof(PluginConfiguration.DownloadKeepDays),
            nameof(PluginConfiguration.DownloadPath), nameof(PluginConfiguration.DownloadMaxHeight), nameof(PluginConfiguration.DownloadMinHeight), nameof(PluginConfiguration.DownloadPreferredFps),
            nameof(PluginConfiguration.DownloadMaxMegabytes), nameof(PluginConfiguration.DownloadH264), nameof(PluginConfiguration.DownloadVp9),
            nameof(PluginConfiguration.DownloadAv1), nameof(PluginConfiguration.DownloadCodecOrder), nameof(PluginConfiguration.AutoDownloadCount),
            nameof(PluginConfiguration.DownloadPreferredHeight), nameof(PluginConfiguration.AutoDownloadFollowed),
            nameof(PluginConfiguration.AutoDownloadFollowedCount),
        ],
        ["checks"] = [nameof(PluginConfiguration.CheckVideos), nameof(PluginConfiguration.CheckIntervalSeconds)],
        ["creators"] =
        [
            nameof(PluginConfiguration.VideosPerCreator), nameof(PluginConfiguration.MaxCreatorsPerUser),
            nameof(PluginConfiguration.ShowLiveNow), nameof(PluginConfiguration.LiveCheckMinutes), nameof(PluginConfiguration.VideoCheckMinutes),
        ],
        ["search"] = [nameof(PluginConfiguration.EnableSearch), nameof(PluginConfiguration.SearchResults), nameof(PluginConfiguration.WebSearchBox)],
        ["access"] = [nameof(PluginConfiguration.UserAccess), nameof(PluginConfiguration.ManageChannelAccess)],
        ["logging"] = [nameof(PluginConfiguration.DebugLogging)],
    };

    // the XML file all settings were in; there only while it has not been taken in
    private string? _before;

    private string FileOf(string group) => Path.Combine(folder.Settings, group + ".json");

    private static PropertyInfo Property(string name) => typeof(PluginConfiguration).GetProperty(name)!;

    private bool BeforeDamaged => _before is not null && folder.IsDamaged(_before);

    /// <summary>The group a damaged file holds; null for the file of before, which held them all.</summary>
    public static string? GroupOf(string path)
        => Path.GetExtension(path) == ".json" && Groups.ContainsKey(Path.GetFileNameWithoutExtension(path)) ? Path.GetFileNameWithoutExtension(path) : null;

    public IReadOnlyList<DamagedFile> Damaged
        => folder.Damaged.Where(d => d.Path == _before || Path.GetDirectoryName(d.Path) == folder.Settings).ToList();

    /// <summary>
    /// The settings as they are stored. <paramref name="before"/> is Jellyfin's XML file of earlier versions, read with
    /// <paramref name="read"/> (null: it cannot be) and split up.
    /// </summary>
    public PluginConfiguration Load(string before, Func<string, PluginConfiguration?> read)
    {
        _before = before;
        var settings = new PluginConfiguration();
        if (File.Exists(before))
        {
            if (read(before) is { } old)
            {
                foreach (var group in Groups.Keys.Where(g => !File.Exists(FileOf(g)))) Write(group, old);
                File.Delete(before);
            }
            else
            {
                folder.MarkDamaged(before, "the settings file of before could not be read");
                foreach (var group in Groups.Keys) Cautious(settings, group);
                return settings;
            }
        }

        foreach (var group in Groups.Keys)
        {
            if (!File.Exists(FileOf(group)))
            {
                Write(group, settings);
                continue;
            }

            // all of a group's values or none: converted into a copy first
            Read(group, settings);
        }

        return settings;
    }

    private void Read(string group, PluginConfiguration settings)
    {
        var found = folder.LoadKept<Dictionary<string, JsonElement>>(FileOf(group), values => Apply(new PluginConfiguration(), group, values));
        if (found is null) Cautious(settings, group);
        else Apply(settings, group, found);
    }

    /// <summary>A group's values, as they are stored.</summary>
    public static Dictionary<string, object?> Values(PluginConfiguration settings, string group)
        => Groups[group].ToDictionary(name => name, name => Property(name).GetValue(settings));

    /// <summary>Takes up a group's stored values; false, and nothing taken, when one of them cannot be used.</summary>
    public static bool TryTake(PluginConfiguration settings, string group, Dictionary<string, JsonElement> values)
        => Apply(new PluginConfiguration(), group, values) && Apply(settings, group, values);

    /// <summary>Whether a group cannot be written, because its file (or the file of before) is damaged.</summary>
    public bool IsDamaged(string group) => BeforeDamaged || folder.IsDamaged(FileOf(group));

    /// <summary>When the copy a damaged settings file can be restored from was saved; null when there is none that would do.</summary>
    public DateTimeOffset? CopyOf(string path) => folder.CopyOf(path);

    /// <summary>Puts the copy in a damaged file's place and takes up what it says.</summary>
    public bool Restore(string path, PluginConfiguration settings)
    {
        if (GroupOf(path) is not { } group || !folder.Restore(path)) return false;
        Read(group, settings);
        return true;
    }

    /// <summary>Writes every group whose file is sound; the others keep their cautious values, whatever was sent.</summary>
    public void Save(PluginConfiguration settings)
    {
        foreach (var group in Groups.Keys)
        {
            if (BeforeDamaged || folder.IsDamaged(FileOf(group))) Cautious(settings, group);
            else Write(group, settings);
        }
    }

    /// <summary>Deletes a damaged file and starts its group afresh, with the usual values.</summary>
    public void Reset(string path, PluginConfiguration settings)
    {
        folder.Delete(path);
        foreach (var group in GroupOf(path) is { } one && path != _before ? [one] : Groups.Keys.ToArray())
        {
            CopyUsual(settings, group);
            Write(group, settings);
        }
    }

    private void Write(string group, PluginConfiguration settings) => folder.Keep(FileOf(group), Values(settings, group));

    // what a setting was called before, for files and backups of earlier versions
    private static readonly Dictionary<string, string> Renamed = new()
    {
        [nameof(PluginConfiguration.DownloadPreferredHeight)] = "AutoDownloadMaxHeight",
    };

    private static bool Apply(PluginConfiguration settings, string group, Dictionary<string, JsonElement> values)
    {
        foreach (var name in Groups[group])
        {
            if (!values.TryGetValue(name, out var value) && !(Renamed.TryGetValue(name, out var before) && values.TryGetValue(before, out value))) continue;   // added since the file was written
            var property = Property(name);
            try
            {
                if (value.Deserialize(property.PropertyType) is not { } converted) return false;
                property.SetValue(settings, converted);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return true;
    }

    private static void CopyUsual(PluginConfiguration settings, string group)
    {
        var usual = new PluginConfiguration();
        foreach (var name in Groups[group]) Property(name).SetValue(settings, Property(name).GetValue(usual));
    }

    /// <summary>
    /// What a group is taken to say while its file cannot be read: the usual values, except where those could undo
    /// something an administrator chose.
    /// </summary>
    public static void Cautious(PluginConfiguration settings, string group)
    {
        CopyUsual(settings, group);
        switch (group)
        {
            case "downloads":
                settings.AllowDownloads = false;
                settings.DownloadKeepDays = 0;   // nothing is removed
                break;
            case "search":
                settings.EnableSearch = false;
                break;
            case "access":
                settings.UserAccess = Access.UserAccess.Selected;   // nobody is let in who was not chosen
                break;
            case "checks":
                settings.CheckVideos = false;
                break;
            case "creators":
                settings.VideosPerCreator = 200;   // the most: no video drops out of a folder
                break;
        }
    }
}
