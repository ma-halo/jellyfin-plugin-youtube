using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.YouTube.Tasks;

/// <summary>Reads the followed creators' videos again.</summary>
public sealed class NewVideosTask(CreatorChecks checks, ITaskManager tasks) : IScheduledTask
{
    public string Name => "Check for New Videos";

    public string Key => Schedules.NewVideos;

    public string Description => "Reads the videos of every followed creator again. How often is a setting of the YouTube plugin.";

    public string Category => "YouTube";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await checks.NewVideosAsync(progress, cancellationToken).ConfigureAwait(false);
        // what is new is then checked in advance, if that is on
        if (Plugin.Instance?.Configuration.CheckVideos != false) tasks.QueueIfNotRunning<CheckVideosTask>();
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Schedules.Default(Key);
}

/// <summary>Looks whether followed creators are streaming.</summary>
public sealed class LiveStreamsTask(CreatorChecks checks) : IScheduledTask
{
    public string Name => "Check for Live Streams";

    public string Key => Schedules.LiveStreams;

    public string Description => "Looks whether followed creators are streaming, for \"Live now\". How often is a setting of the YouTube plugin.";

    public string Category => "YouTube";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => checks.LiveStreamsAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Schedules.Default(Key);
}

/// <summary>Works through the videos not yet checked, one at a time with the pause the settings ask for.</summary>
public sealed class CheckVideosTask(VideoChecker checker) : IScheduledTask
{
    public string Name => "Check Videos in Advance";

    public string Key => Schedules.VideoChecks;

    public string Description => "Finds out, for followed creators' new videos, whether each can be streamed, with the pause between videos set in the YouTube plugin.";

    public string Category => "YouTube";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => checker.RunAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Schedules.Default(Key);
}

/// <summary>Downloads the newest videos of the channels for everyone, and of those users follow where that is set.</summary>
public sealed class AutoDownloadsTask(AutoDownloads automatic) : IScheduledTask
{
    public string Name => "Download New Videos";

    public string Key => Schedules.AutoDownloads;

    public string Description => "Downloads the newest videos of the channels for everyone, and of the channels users follow when the YouTube plugin's settings say so, as many as they say. The plugin starts it when something is missing.";

    public string Category => "YouTube";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => automatic.RunAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
}

/// <summary>Removes downloads nobody has watched for as long as the settings say.</summary>
public sealed class OldDownloadsTask(AutoDownloads downloads, SyncService sync) : IScheduledTask
{
    public string Name => "Remove Unwatched Downloads";

    public string Key => Schedules.OldDownloads;

    public string Description => "Removes downloaded videos not watched for the days set in the YouTube plugin.";

    public string Category => "YouTube";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var days = Plugin.Instance?.Configuration.DownloadKeepDays ?? 0;
        if (days > 0 && downloads.RemoveUnwatched(TimeSpan.FromDays(days)) > 0) sync.Wake();
        progress.Report(100);
        return Task.CompletedTask;
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Schedules.Default(Key);
}
