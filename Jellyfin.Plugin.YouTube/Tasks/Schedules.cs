using Jellyfin.Plugin.YouTube.Diagnostics;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.YouTube.Tasks;

/// <summary>
/// How often one of our scheduled tasks is to run by the plugin's settings. <c>Every</c> null: not at all.
/// <c>Exact</c>: the settings name the interval, so the task has exactly that; otherwise they only switch it on and off,
/// and an interval an administrator gave the task stays.
/// </summary>
public sealed record Schedule(string Key, TimeSpan? Every, bool Exact);

/// <summary>
/// Makes Jellyfin's scheduled tasks say what the plugin's settings say: when the server starts and when settings are
/// saved. A change made to a task in the Dashboard lasts until then.
/// </summary>
public static class Schedules
{
    public const string NewVideos = "YouTubePluginNewVideos", LiveStreams = "YouTubePluginLiveStreams",
        VideoChecks = "YouTubePluginVideoChecks", OldDownloads = "YouTubePluginOldDownloads";

    /// <summary>Not scheduled: started by the plugin when something is to be downloaded.</summary>
    public const string AutoDownloads = "YouTubePluginAutoDownloads";

    /// <summary>How often the tasks run whose interval no setting names.</summary>
    public static readonly TimeSpan ChecksEvery = TimeSpan.FromMinutes(10), CleanEvery = TimeSpan.FromHours(1);

    public static IReadOnlyList<Schedule> Wanted(PluginConfiguration settings) =>
    [
        new(NewVideos, TimeSpan.FromMinutes(Math.Max(10, settings.VideoCheckMinutes)), Exact: true),
        new(LiveStreams, settings.ShowLiveNow ? TimeSpan.FromMinutes(Math.Max(2, settings.LiveCheckMinutes)) : null, Exact: true),
        new(VideoChecks, settings.CheckVideos ? ChecksEvery : null, Exact: false),
        new(OldDownloads, settings.DownloadKeepDays > 0 ? CleanEvery : null, Exact: false),
    ];

    public static IReadOnlyList<TaskTriggerInfo> Triggers(TimeSpan? every)
        => every is { } interval ? [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = interval.Ticks }] : [];

    /// <summary>The triggers a task of ours has when it is first made.</summary>
    public static IEnumerable<TaskTriggerInfo> Default(string key)
        => Triggers(Wanted(Plugin.Instance?.Configuration ?? new PluginConfiguration()).First(s => s.Key == key).Every);

    /// <summary>What a task's triggers are to become; null when they are as the settings want them.</summary>
    public static IReadOnlyList<TaskTriggerInfo>? Change(Schedule wanted, IReadOnlyList<TaskTriggerInfo> now)
    {
        if (wanted.Every is null) return now.Count == 0 ? null : [];
        if (!wanted.Exact && now.Count > 0) return null;
        return now is [{ Type: TaskTriggerInfoType.IntervalTrigger } only] && only.IntervalTicks == wanted.Every.Value.Ticks
            ? null
            : Triggers(wanted.Every);
    }

    /// <summary>False while Jellyfin does not have all of the tasks yet.</summary>
    public static bool Apply(ITaskManager manager, PluginConfiguration settings)
    {
        var all = true;
        foreach (var wanted in Wanted(settings))
        {
            var task = manager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == wanted.Key);
            if (task is null)
            {
                all = false;
                continue;
            }

            if (Change(wanted, task.Triggers) is not { } triggers) continue;
            // only when different: setting them starts the wait for the next run again
            task.Triggers = triggers;
            DebugLog.Write("sync", $"the scheduled task '{task.Name}' now runs {(wanted.Every is { } every ? $"every {every.TotalMinutes:0} minutes" : "only when started by hand")}");
        }

        return all;
    }
}
