using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// Every minute, and when someone changes what they follow: brings the access rules up to date, re-reads the creators
/// whose last look is old, and renames items whose title changed (Jellyfin names a channel item only when it creates it).
/// </summary>
public sealed class SyncService(
    UserStore users, CreatorFeeds feeds, SearchStore searches, DownloadStore downloads, CheckStore checks, UserScoping scoping, Tools tools,
    IUserManager accounts, ILibraryManager library, ILogger<SyncService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // already awake
        }
    }

    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await scoping.SyncAsync(cancellationToken).ConfigureAwait(false);

        var everyone = users.All();
        var existing = accounts.GetUsers().Select(u => u.Id).ToHashSet();
        foreach (var gone in everyone.Keys.Where(u => !existing.Contains(u)))
        {
            await users.RemoveAsync(gone, cancellationToken).ConfigureAwait(false);   // a deleted user leaves no sign-in behind
        }

        foreach (var gone in searches.Owners().Where(u => !existing.Contains(u)))
        {
            await searches.RemoveAsync(gone, cancellationToken).ConfigureAwait(false);
        }

        var settings = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (settings.DownloadKeepDays > 0 && downloads.Prune(TimeSpan.FromDays(settings.DownloadKeepDays)) is > 0 and var removed)
            logger.LogInformation("removed {Count} downloaded video(s) not watched for {Days} days", removed, settings.DownloadKeepDays);

        // while somebody's list cannot be read, what it holds is not known: nothing is forgotten
        var unread = users.All().Keys.Any(u => users.Damaged(u).HasFlag(UserParts.Creators)) || searches.Owners().Any(searches.Damaged);
        if (!unread && checks.Keep(Listed(users, feeds, searches)) is > 0 and var forgotten)
            DebugLog.Write("check", $"forgot the checks of {forgotten} video(s) the plugin no longer lists");

        if (tools.YtDlpPath is null) return;
        var live = TimeSpan.FromMinutes(Math.Max(2, settings.LiveCheckMinutes));
        var videos = TimeSpan.FromMinutes(Math.Max(10, settings.VideoCheckMinutes));
        var followed = everyone.Where(u => existing.Contains(u.Key)).SelectMany(u => u.Value.Creators).Select(c => c.ChannelId).Distinct().ToList();
        await Parallel.ForEachAsync(followed, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
            async (channel, token) => await feeds.RefreshAsync(channel, videos, live, Math.Clamp(settings.VideosPerCreator, 1, 200), token).ConfigureAwait(false))
            .ConfigureAwait(false);
        await RenameAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every video the plugin still has: in a followed creator's feed, or among somebody's search results.</summary>
    public static IReadOnlySet<string> Listed(UserStore users, CreatorFeeds feeds, SearchStore searches)
    {
        var followed = users.All().Values.SelectMany(u => u.Creators).Select(c => c.ChannelId).Distinct()
            .Select(feeds.Peek).SelectMany(f => (f?.Videos ?? []).Concat(f?.Streams ?? []));
        var found = searches.Owners().Select(searches.Get).SelectMany(s => s.Saved.Concat(s.Found.Select(f => f.Video)));
        return followed.Concat(found).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Plugin.Instance is { } plugin) plugin.ConfigurationChanged += (_, _) => Wake();
        downloads.ClearTemporary();   // nothing is downloading yet: what is there was cut off by a restart
        try
        {
            // the library and the users are not ready the moment the host starts
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SyncAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "YouTube sync failed");
                    DebugLog.Write("sync", $"the background check failed: {exception}");
                }

                await _wake.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    private async Task RenameAsync(CancellationToken cancellationToken)
    {
        var channelId = library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(MediaBrowser.Controller.Channels.Channel));
        foreach (var item in library.GetItemList(new InternalItemsQuery { ChannelIds = [channelId] }))
        {
            if (ItemId.Parse(item.ExternalId) is not { Kind: ItemKind.Recording or ItemKind.Live } id) continue;
            var title = users.Get(id.Owner).Creators.Select(c => feeds.Peek(c.ChannelId)?.Find(id.Key)?.Title).FirstOrDefault(t => t is not null);
            if (title is null || title == item.Name) continue;
            item.Name = title;
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
