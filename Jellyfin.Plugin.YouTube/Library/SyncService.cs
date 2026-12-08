using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Tasks;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// Every minute, and when someone changes what they follow: brings the access rules up to date, re-reads the creators
/// whose last look is old, renames and re-dates items whose title or release date changed (Jellyfin takes these from a
/// listing only when it creates an item), and looks after the history folders, the folders' default order, and the collection's name and pictures.
/// </summary>
public sealed class SyncService(
    UserStore users, CreatorFeeds feeds, SearchStore searches, DownloadStore downloads, CheckStore checks, UserScoping scoping, Tools tools,
    IUserManager accounts, ILibraryManager library, HistoryStore histories, History history, FolderViews views, SortDefaults sorting,
    IUserDataManager userData, ItemSalt salt, Branding branding, ISearchShelf shelf,
    CreatorChecks reading, ITaskManager tasks, UserAccess access, AutoDownloads automatic, ILogger<SyncService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private bool _caughtUp, _scheduled;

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
        // first: somebody who just saved a new name is waiting to see it
        await DressAsync(cancellationToken).ConfigureAwait(false);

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

        // while somebody's list cannot be read, what it holds is not known: nothing is forgotten
        var unread = users.All().Keys.Any(u => users.Damaged(u).HasFlag(UserParts.Creators)) || users.Global.Damaged
            || searches.Owners().Any(searches.Damaged) || histories.Owners().Any(histories.Damaged);
        if (!unread && checks.Keep(Listed(users, feeds, searches, histories)) is > 0 and var forgotten)
            DebugLog.Write("check", $"forgot the checks of {forgotten} video(s) the plugin no longer lists");

        // reading creators again is the scheduled tasks' work: here only after a start, and for one just followed
        if (!_caughtUp && tools.YtDlpPath is not null)
        {
            await reading.CatchUpAsync(cancellationToken).ConfigureAwait(false);
            _caughtUp = true;
        }
        else
        {
            await reading.FirstReadAsync(cancellationToken).ConfigureAwait(false);
        }

        // after the reading: what is new among the channels for everyone is fetched
        if (_scheduled && automatic.Pending().Count > 0) tasks.QueueIfNotRunning<AutoDownloadsTask>();

        await KeepCurrentAsync(Math.Clamp(settings.VideosPerCreator, 1, 200), cancellationToken).ConfigureAwait(false);
        foreach (var user in users.All().Keys.Union(searches.Owners()).Union(histories.Owners()).Union(access.GlobalAudience(existing))
                     .Where(existing.Contains).ToList())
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

        // folders that have just come to exist (a first creator, a first search) get their place and picture at once.
        // Without a change since the last listing, Jellyfin answers from what it kept.
        await shelf.ListRootAsync(cancellationToken).ConfigureAwait(false);
        await DressAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes Jellyfin's scheduled tasks say what the settings say.</summary>
    private void Schedule()
    {
        try
        {
            var settings = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var first = !_scheduled;
            _scheduled = Schedules.Apply(tasks, settings);
            // Jellyfin runs a task for the first time an hour after it appears: too long to wait for "Live now"
            if (first && _scheduled && settings.ShowLiveNow
                && tasks.ScheduledTasks.First(t => t.ScheduledTask.Key == Schedules.LiveStreams).LastExecutionResult is null)
            {
                tasks.QueueIfNotRunning<LiveStreamsTask>();
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "YouTube could not set its scheduled tasks");
        }
    }

    private async Task DressAsync(CancellationToken cancellationToken)
    {
        try
        {
            await branding.ApplyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // a name or a picture is not worth the rest of the round
            logger.LogError(exception, "YouTube could not set the collection's name and pictures");
        }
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

        await ListSearchesAsync(user, cancellationToken).ConfigureAwait(false);

        // all the user's folders, also those inside "Recent searches"; not the YouTube folder itself, with its own order
        var folders = Items(user, parent: null).Where(i => !i.Id.IsVideo).ToList();
        var data = searches.Get(user);
        var playlists = folders.Where(i => i.Id.Kind == ItemKind.SearchTerm && data.Of(i.Id.Key)?.IsPlaylist == true).Select(i => i.Item.Id).ToHashSet();
        var watched = folders.Where(i => i.Id.Kind == ItemKind.LibraryFolder && i.Id.Key == ItemId.WatchedKey).Select(i => i.Item.Id).ToHashSet();
        if (sorting.Offer(user, folders.Select(i => i.Item.Id).ToList(), playlists, watched) is > 0 and var offered)
            DebugLog.Write("sync", $"{DebugLog.User(user)}: {offered} folder(s) given Jellyfin Web's default view");
    }

    /// <summary>
    /// Makes the folders of searches that Jellyfin does not have: after an update that changed how they are kept, or
    /// after a backup was brought in.
    /// </summary>
    private async Task ListSearchesAsync(Guid user, CancellationToken cancellationToken)
    {
        if (searches.Damaged(user)) return;
        foreach (var search in searches.Get(user).Searches)
        {
            var folder = new ItemId(ItemKind.SearchTerm, user, search.Key);
            if (shelf.FolderId(folder) is null) await shelf.ListAsync(folder, cancellationToken).ConfigureAwait(false);
        }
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
        var followed = users.ChannelIds()
            .Select(feeds.Peek).SelectMany(f => (f?.Videos ?? []).Concat(f?.Streams ?? []));
        var found = searches.Owners().SelectMany(u => searches.Get(u).Videos);
        var remembered = histories?.Owners().SelectMany(u => histories.Get(u).All.Select(k => k.Video)) ?? [];
        return followed.Concat(found).Concat(remembered).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += (_, _) =>
            {
                Schedule();
                Wake();
            };
        }

        downloads.ClearTemporary();   // nothing is downloading yet: what is there was cut off by a restart
        try
        {
            // the library and the users are not ready the moment the host starts
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                // once after a start (when Jellyfin has the tasks), then only when settings are saved
                if (!_scheduled) Schedule();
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
            var creators = users.Followed(owned.Key).Select(c => feeds.Peek(c.ChannelId)).OfType<Feed>().ToList();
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

                // the creator's name above, and the description once there is a better one than the item has
                var creator = item.Studios.FirstOrDefault();
                var snippet = searches.Get(owned.Key).Find(id.Key)?.Description;
                var whole = checks.Get(id.Key)?.Description;
                var overview = Descriptions.Overview(string.IsNullOrEmpty(whole) ? snippet : whole);
                // earlier versions put the creator's name here: that goes also when there is no description
                if ((overview is not null || (creator is not null && item.Overview == creator)) && overview != item.Overview
                    && Descriptions.Replaceable(item.Overview, creator, snippet))
                {
                    item.Overview = overview;
                    changed = true;
                }

                if (string.IsNullOrEmpty(item.Tagline) && creator is not null)
                {
                    item.Tagline = creator;
                    changed = true;
                }

                if (changed) await SaveIfThereAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Saves an item that is still there. The list being gone through was taken a while ago, and meanwhile a search may
    /// have been deleted or a folder listed anew: saving what went would bring it back, or fail for want of its folder.
    /// </summary>
    private async Task SaveIfThereAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (library.GetItemById(item.Id) is null) return;
        try
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // gone in the moment between, most likely: the others are not to wait for it
            logger.LogWarning("YouTube could not update the item {Item}: {Reason}", item.Id, exception.Message);
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
