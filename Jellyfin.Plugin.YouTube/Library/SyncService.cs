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
/// whose last look is old, renames and re-dates items whose title or release date changed (Jellyfin takes these from a
/// listing only when it creates an item), and looks after the history folders and the folders' default order.
/// </summary>
public sealed class SyncService(
    UserStore users, CreatorFeeds feeds, SearchStore searches, DownloadStore downloads, CheckStore checks, UserScoping scoping, Tools tools,
    IUserManager accounts, ILibraryManager library, HistoryStore histories, History history, FolderViews views, SortDefaults sorting,
    IUserDataManager userData, ItemSalt salt, ILogger<SyncService> logger) : BackgroundService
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

        foreach (var gone in histories.Owners().Where(u => !existing.Contains(u)))
        {
            await histories.RemoveAsync(gone, cancellationToken).ConfigureAwait(false);
        }

        var settings = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (settings.DownloadKeepDays > 0 && downloads.Prune(TimeSpan.FromDays(settings.DownloadKeepDays)) is > 0 and var removed)
            logger.LogInformation("removed {Count} downloaded video(s) not watched for {Days} days", removed, settings.DownloadKeepDays);

        // while somebody's list cannot be read, what it holds is not known: nothing is forgotten
        var unread = users.All().Keys.Any(u => users.Damaged(u).HasFlag(UserParts.Creators)) || searches.Owners().Any(searches.Damaged)
            || histories.Owners().Any(histories.Damaged);
        if (!unread && checks.Keep(Listed(users, feeds, searches, histories)) is > 0 and var forgotten)
            DebugLog.Write("check", $"forgot the checks of {forgotten} video(s) the plugin no longer lists");

        if (tools.YtDlpPath is not null) await RefreshAsync(settings, everyone, existing, cancellationToken).ConfigureAwait(false);
        await KeepCurrentAsync(Math.Clamp(settings.VideosPerCreator, 1, 200), cancellationToken).ConfigureAwait(false);
        foreach (var user in users.All().Keys.Union(searches.Owners()).Union(histories.Owners()).Where(existing.Contains).ToList())
        {
            try
            {
                await LookAfterAsync(user, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // one user's trouble must not leave the others unattended
                logger.LogError(exception, "YouTube could not look after the folders of user {User}", user);
                DebugLog.Write("sync", $"{DebugLog.User(user)}'s folders: {exception}");
            }
        }
    }

    private async Task RefreshAsync(
        PluginConfiguration settings, IReadOnlyDictionary<Guid, UserData> everyone, HashSet<Guid> existing, CancellationToken cancellationToken)
    {
        var live = TimeSpan.FromMinutes(Math.Max(2, settings.LiveCheckMinutes));
        var videos = TimeSpan.FromMinutes(Math.Max(10, settings.VideoCheckMinutes));
        var followed = everyone.Where(u => existing.Contains(u.Key)).SelectMany(u => u.Value.Creators).Select(c => c.ChannelId).Distinct().ToList();
        await Parallel.ForEachAsync(followed, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
            async (channel, token) => await feeds.RefreshAsync(channel, videos, live, Math.Clamp(settings.VideosPerCreator, 1, 200), token).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    /// <summary>One user's history folders, and the default order of all their folders.</summary>
    private async Task LookAfterAsync(Guid user, CancellationToken cancellationToken)
    {
        // without the secret no item can be told from another
        if (!salt.Known || accounts.GetUserById(user) is not { } account) return;
        if (!histories.Exists(user))
        {
            var played = Items(user, parent: null).Where(i => i.Id.IsVideo)
                .Select(i => (i.Id, Data: userData.GetUserData(account, i.Item)))
                .Where(i => i.Data is { LastPlayedDate: not null } d && (d.Played || d.PlaybackPositionTicks > 0))
                .Select(i => (i.Id, Utc(i.Data!.LastPlayedDate!.Value)))
                .ToList();
            await history.SeedAsync(user, played, cancellationToken).ConfigureAwait(false);
        }

        await history.PruneAsync(user, cancellationToken).ConfigureAwait(false);
        // listed without waiting to be opened, so that a video that left its creator's list keeps an item
        foreach (var key in new[] { ItemId.DownloadedKey, ItemId.WatchedKey })
        {
            if (!histories.Damaged(user) && history.Videos(user, key).Count > 0)
                await views.RefreshAsync(new ItemId(ItemKind.LibraryFolder, user, key), cancellationToken).ConfigureAwait(false);
        }

        // the user's folders are what lies directly in the channel
        var folders = Items(user, ChannelId).Where(i => !i.Id.IsVideo).Select(i => i.Item.Id).ToList();
        if (sorting.Offer(user, folders) is > 0 and var offered)
            DebugLog.Write("sync", $"{DebugLog.User(user)}: {offered} folder(s) now sort by release date in Jellyfin Web");
    }

    private Guid ChannelId => library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(MediaBrowser.Controller.Channels.Channel));

    private static DateTimeOffset Utc(DateTime stored) => new(DateTime.SpecifyKind(stored, DateTimeKind.Utc));

    /// <summary>The items Jellyfin has for one user, in one folder or anywhere in the channel.</summary>
    private List<(BaseItem Item, ItemId Id)> Items(Guid user, Guid? parent)
    {
        var mine = salt.For(user);
        return library.GetItemList(new InternalItemsQuery { ChannelIds = [ChannelId], ParentId = parent ?? Guid.Empty })
            .Select(i => (Item: i, Id: ItemId.Parse(i.ExternalId)))
            .Where(i => i.Id is { } id && id.Owner == user && i.Item.ExternalId == id.External(mine))
            .Select(i => (i.Item, i.Id!))
            .ToList();
    }

    /// <summary>Every video the plugin still has: in a followed creator's feed, among search results, or in a history.</summary>
    public static IReadOnlySet<string> Listed(UserStore users, CreatorFeeds feeds, SearchStore searches, HistoryStore? histories = null)
    {
        var followed = users.All().Values.SelectMany(u => u.Creators).Select(c => c.ChannelId).Distinct()
            .Select(feeds.Peek).SelectMany(f => (f?.Videos ?? []).Concat(f?.Streams ?? []));
        var found = searches.Owners().Select(searches.Get).SelectMany(s => s.Saved.Concat(s.Found.Select(f => f.Video)));
        var remembered = histories?.Owners().SelectMany(u => histories.Get(u).All.Select(k => k.Video)) ?? [];
        return followed.Concat(found).Concat(remembered).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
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

    private async Task KeepCurrentAsync(int perCreator, CancellationToken cancellationToken)
    {
        var videos = library.GetItemList(new InternalItemsQuery { ChannelIds = [ChannelId] })
            .Select(i => (Item: i, Id: ItemId.Parse(i.ExternalId)))
            .Where(i => i.Id is { IsVideo: true })
            .Select(i => (i.Item, Id: i.Id!))
            .ToList();
        foreach (var owned in videos.GroupBy(i => i.Id.Owner))
        {
            var creators = users.Get(owned.Key).Creators.Select(c => feeds.Peek(c.ChannelId)).OfType<Feed>().ToList();
            // a live stream's date is left as it is
            var current = owned.Where(i => i.Id.Kind != ItemKind.Live && i.Item.PremiereDate is not null).GroupBy(i => i.Id.Key)
                .ToDictionary(g => g.Key, g => Utc(g.First().Item.PremiereDate!.Value));
            var dates = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var feed in creators)
            {
                var ordered = ReleaseDates.For(feed, perCreator, id => checks.Get(id)?.Published,
                    id => current.TryGetValue(id, out var date) ? date : null);
                foreach (var (id, date) in ordered) dates.TryAdd(id, date);
            }

            foreach (var (item, id) in owned)
            {
                var changed = false;
                if (id.Kind is ItemKind.Recording or ItemKind.Live
                    && creators.Select(f => f.Find(id.Key)?.Title).FirstOrDefault(t => t is not null) is { } title && title != item.Name)
                {
                    item.Name = title;
                    changed = true;
                }

                var released = id.Kind == ItemKind.Live ? null
                    : dates.TryGetValue(id.Key, out var ordered) ? ordered : checks.Get(id.Key)?.Published;
                if (released is { UtcDateTime: var day } && (item.PremiereDate is not { } had || (Utc(had) - released.Value).Duration() >= TimeSpan.FromSeconds(1)))
                {
                    item.PremiereDate = day;
                    item.ProductionYear = day.Year;
                    changed = true;
                }

                if (changed) await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
