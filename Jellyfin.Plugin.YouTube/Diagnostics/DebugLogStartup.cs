using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.YouTube.Diagnostics;

/// <summary>Points the debug log at Jellyfin's log folder when the server starts.</summary>
public sealed class DebugLogStartup(IApplicationPaths paths, IUserManager users, IServerApplicationHost host) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var file = new DebugLogFile(paths.LogDirectoryPath, () => Plugin.Instance?.Configuration.DebugLogging == true, Describe);
        DebugLog.Use(file, user => users.GetUserById(user)?.Username);
        DebugLog.Write("log", "the server started with debug logging on");
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += (_, _) =>
            {
                file.Restate();
                DebugLog.Write("log", "the settings were saved: they are as above");
            };
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DebugLog.Write("log", "the server is stopping");
        DebugLog.Use(null);
        return Task.CompletedTask;
    }

    private IEnumerable<string> Describe()
    {
        var c = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        yield return $"YouTube plugin {typeof(Plugin).Assembly.GetName().Version} on Jellyfin {host.ApplicationVersionString}";
        yield return $"play next: {(c.AllowPlayNext ? "allowed" : "off")}";
        yield return $"playback: minimum {c.PreferredMinHeight}p, largest {c.MaxHeight}p, no transcoding for h264={c.CodecH264} vp9={c.CodecVp9} av1={c.CodecAv1}, "
            + $"without repackaging={c.DirectPlay}, subtitles '{c.SubtitleLanguages}'";
        yield return $"downloads: allowed={c.AllowDownloads}, preferred={c.PreferDownload}, kept {c.DownloadKeepDays} day(s), max allowed {c.DownloadMaxHeight}p, preferred {c.DownloadPreferredHeight}p "
            + $"{c.DownloadPreferredFps}fps preferred, nothing under {c.DownloadMinHeight}p on a video's page, {c.DownloadMaxMegabytes} MB, h264={c.DownloadH264} vp9={c.DownloadVp9} av1={c.DownloadAv1} in the order {c.DownloadCodecOrder}";
        yield return $"automatic downloads: channels for everyone {c.AutoDownloadCount} newest each; followed channels on={c.AutoDownloadFollowed}, {c.AutoDownloadFollowedCount} newest each";
        yield return $"checking videos in advance: on={c.CheckVideos}, {c.CheckIntervalSeconds}s apart";
        yield return $"search: on={c.EnableSearch}, {c.SearchResults} results, box in Jellyfin Web={c.WebSearchBox}; creators: {c.VideosPerCreator} videos each, at most {c.MaxCreatorsPerUser} per user, "
            + $"checked every {c.LiveCheckMinutes} (live) and {c.VideoCheckMinutes} (videos) minutes, Live now={c.ShowLiveNow}";
    }
}
