using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>Hears what players report about our videos.</summary>
public interface IPlayLog
{
    void Played(ItemId item, TimeSpan position);
}

/// <summary>
/// What goes into "Recently watched" and "Downloaded", and what those folders hold.
/// <para>
/// Jellyfin keeps an item in one folder. Most videos here are also in a creator's folder or a search folder, and stay
/// there: the two folders show those items as well (see <see cref="FolderViews"/>). Only a video no other folder lists
/// any more is listed by one of them as its own, under the same id, so that its watch position stays with it.
/// </para>
/// </summary>
public sealed class History(
    HistoryStore store, VideoCatalog catalog, UserStore users, CreatorFeeds feeds, SearchStore searches, DownloadStore downloads,
    Func<int> perCreator, Func<DateTimeOffset>? clock = null, Func<bool>? live = null) : IPlayLog
{
    public const int MostWatched = 50, MostDownloaded = 500;

    /// <summary>Playing this much of a video (or half of a shorter one) counts as having watched it.</summary>
    public static readonly TimeSpan Counts = TimeSpan.FromSeconds(30);

    // players report every few seconds: this often is written down
    private static readonly TimeSpan Noted = TimeSpan.FromMinutes(1);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    // none while there is no "Live now" folder
    private IEnumerable<Video> Live(Feed feed) => live?.Invoke() == false ? [] : feed.Live;

    public void Played(ItemId item, TimeSpan position) => _ = Safely(() => WatchedAsync(item, position));

    /// <summary>Notes a download a user asked for, once it is there.</summary>
    public void Follow(DownloadJob job, ItemId item, Video video)
        => _ = job.Result.ContinueWith(
            done =>
            {
                if (done.IsCompletedSuccessfully) Downloaded(item, video);
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public void Downloaded(ItemId item, Video video) => _ = Safely(() => DownloadedAsync(item, video));

    public async Task WatchedAsync(ItemId item, TimeSpan position)
    {
        if (!item.IsVideo || catalog.Find(item) is not { } video) return;
        var enough = video.Duration is { } seconds && TimeSpan.FromSeconds(seconds / 2) < Counts ? TimeSpan.FromSeconds(seconds / 2) : Counts;
        if (position < enough) return;
        var now = Now;
        await store.UpdateAsync(item.Owner, data =>
        {
            if (data.Watched.Count > 0 && data.Watched[0] is { } last && last.Video.Id == video.Id && last.Kind == item.Kind && now - last.At < Noted)
                return data;
            return data with { Watched = First(new Kept(Named(item.Owner, video), item.Kind, now), data.Watched, MostWatched) };
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task DownloadedAsync(ItemId item, Video video)
    {
        DebugLog.Write("download", $"{video.Id}: listed under Downloaded for {DebugLog.User(item.Owner)}");
        var kept = new Kept(Named(item.Owner, video), item.Kind, Now);
        await store.UpdateAsync(item.Owner, data => data with { Downloaded = First(kept, data.Downloaded, MostDownloaded) }, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a user's history from what Jellyfin knows they played before it was kept. Done once: an empty history is
    /// stored too.
    /// </summary>
    public async Task SeedAsync(Guid user, IEnumerable<(ItemId Item, DateTimeOffset At)> played, CancellationToken cancellationToken)
    {
        if (store.Exists(user)) return;
        var watched = played.OrderByDescending(p => p.At)
            .Select(p => catalog.Find(p.Item) is { } video ? new Kept(Named(user, video), p.Item.Kind, p.At) : null)
            .OfType<Kept>().DistinctBy(k => k.Video.Id).Take(MostWatched).ToList();
        DebugLog.Write("sync", $"{DebugLog.User(user)}'s history starts with {watched.Count} video(s) played before");
        await store.UpdateAsync(user, data => data with { Watched = watched }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A download that has been removed is no longer under Downloaded.</summary>
    public async Task PruneAsync(Guid user, CancellationToken cancellationToken)
    {
        if (store.Damaged(user) || store.Get(user).Downloaded.All(k => downloads.Find(k.Video.Id, 0) is not null)) return;
        await store.UpdateAsync(user,
            data => data with { Downloaded = data.Downloaded.Where(k => downloads.Find(k.Video.Id, 0) is not null).ToList() }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Everything one of these folders shows: a history the latest first, "All videos" creator by creator.</summary>
    public IReadOnlyList<Kept> Videos(Guid user, string folderKey) => folderKey switch
    {
        ItemId.WatchedKey => store.Get(user).Watched,
        ItemId.DownloadedKey => store.Get(user).Downloaded.Where(k => downloads.Find(k.Video.Id, 0) is not null).ToList(),
        ItemId.AllKey => Followed(user),
        // a search's folder, by the key of its term: a video a followed creator also has shows the creator's item
        _ => searches.Get(user).Of(folderKey)?.Videos.Select(v => new Kept(v, ItemKind.Recording, v.Published ?? default)).ToList() ?? [],
    };

    /// <summary>Everything the folders of the user's creators and "Live now" list.</summary>
    private List<Kept> Followed(Guid user)
    {
        var limit = perCreator();
        return users.Get(user).Creators.Select(c => feeds.Peek(c.ChannelId)).OfType<Feed>()
            .SelectMany(f => Live(f).Concat(f.Recordings.Take(limit)))
            .DistinctBy(v => v.Id)
            .Select(v => new Kept(v, v.IsLive ? ItemKind.Live : ItemKind.Recording, v.Published ?? default))
            .ToList();
    }

    /// <summary>
    /// Of those, the ones no other folder lists, which this one therefore has to. A video in both lists belongs to
    /// Downloaded.
    /// </summary>
    public IReadOnlyList<Kept> Own(Guid user, string folderKey)
    {
        var elsewhere = Homes(user);
        bool Homeless(Kept k) => k.Video.IsRecording && !elsewhere.ContainsKey(k.Video.Id);
        var mine = Videos(user, folderKey).Where(Homeless);
        if (folderKey != ItemId.DownloadedKey)
        {
            var downloaded = Videos(user, ItemId.DownloadedKey).Where(Homeless).Select(k => k.Video.Id).ToHashSet(StringComparer.Ordinal);
            mine = mine.Where(k => !downloaded.Contains(k.Video.Id));
        }

        return mine.ToList();
    }

    /// <summary>The creator or search folder that lists each of the user's videos.</summary>
    public IReadOnlyDictionary<string, ItemId> Homes(Guid user)
    {
        var homes = new Dictionary<string, ItemId>(StringComparer.Ordinal);
        var limit = perCreator();
        foreach (var creator in users.Get(user).Creators)
        {
            if (feeds.Peek(creator.ChannelId) is not { } feed) continue;
            foreach (var video in feed.Recordings.Take(limit)) homes.TryAdd(video.Id, new ItemId(ItemKind.CreatorFolder, user, creator.ChannelId));
            foreach (var video in Live(feed)) homes.TryAdd(video.Id, new ItemId(ItemKind.LiveFolder, user, "all"));
        }

        // the search made first keeps a video that several have
        foreach (var search in searches.Get(user).Searches.OrderBy(s => s.Made).ThenBy(s => s.Key, StringComparer.Ordinal))
        {
            foreach (var video in search.Videos) homes.TryAdd(video.Id, new ItemId(ItemKind.SearchTerm, user, search.Key));
        }
        return homes;
    }

    private static List<Kept> First(Kept latest, IReadOnlyList<Kept> before, int most)
        => before.Where(k => k.Video.Id != latest.Video.Id).Prepend(latest).Take(most).ToList();

    // a creator's list names its videos' creator once, for all of them: kept with each, for when it is gone
    private Video Named(Guid user, Video video) => video.Channel is not null
        ? video
        : video with { Channel = users.Get(user).Creators.FirstOrDefault(c => feeds.Peek(c.ChannelId)?.Find(video.Id) is not null)?.Title };

    private static async Task Safely(Func<Task> note)
    {
        try
        {
            await note().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Account.Refusal or IOException or UnauthorizedAccessException)
        {
            // a damaged or unwritable file: it is listed on the settings page, and playing goes on
            DebugLog.Write("files", $"the history could not be written: {exception.Message}");
        }
    }
}
