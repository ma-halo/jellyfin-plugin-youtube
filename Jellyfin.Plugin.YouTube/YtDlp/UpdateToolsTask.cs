using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.YouTube.YtDlp;

/// <summary>YouTube changes often and old copies of yt-dlp stop working: the installed copy is renewed daily.</summary>
public sealed class UpdateToolsTask(Tools tools) : IScheduledTask
{
    public string Name => "Update yt-dlp";

    public string Key => "YouTubePluginUpdateTools";

    public string Description => "Brings the yt-dlp and Deno that the YouTube plugin installed up to date.";

    public string Category => "YouTube";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // never installs by itself: that is the administrator's button
        var state = await tools.StateAsync(tools.YtDlpPath, cancellationToken).ConfigureAwait(false);
        if (state.Installed) await tools.InstallAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks }];
}
