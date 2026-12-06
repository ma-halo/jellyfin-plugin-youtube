using System.Diagnostics;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Search;

public sealed record SearchSettings(bool Enabled, int Results, int VideosPerCreator, bool LiveNow = true);

/// <summary>Where a search on a page leads: to its folder, or, for the address of one video, to that video.</summary>
public sealed record Opened(Guid? FolderId, Guid? ItemId);

/// <summary>How long things may take; the tests use shorter times.</summary>
public sealed record SearchTimings(TimeSpan Settle, TimeSpan Box, TimeSpan Page, TimeSpan Lookup, TimeSpan Kept)
{
    public static readonly SearchTimings Normal = new(
        TimeSpan.FromMilliseconds(700), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
}

/// <summary>An item of ours that a user has for a video.</summary>
public sealed record ShelfItem(Guid ItemId, ItemKind Kind, string VideoId);

/// <summary>Search results as Jellyfin items.</summary>
public interface ISearchShelf
{
    /// <summary>Whether the user may open the channel.</summary>
    Task<bool> OpenToAsync(Guid user);

    /// <summary>The items the user already has for any of these videos.</summary>
    IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds);

    /// <summary>The videos among the user's found ones that they started watching or marked as a favourite.</summary>
    IReadOnlySet<string> Started(Guid user);

    /// <summary>The videos the user marked as a favourite, and the keys of the search folders they did.</summary>
    (IReadOnlySet<string> Videos, IReadOnlySet<string> Folders) Favourites(Guid user);

    /// <summary>Has Jellyfin make the items of one folder match what the channel lists for it.</summary>
    Task ListAsync(ItemId folder, CancellationToken cancellationToken);

    /// <summary>The same for the channel's root: folders that have become empty go, with their items.</summary>
    Task ListRootAsync(CancellationToken cancellationToken);

    /// <summary>Jellyfin's item for a folder; null while it has none.</summary>
    Guid? FolderId(ItemId folder);
}

/// <summary>
/// Searching YouTube. Jellyfin can only show items that exist, so every result is first stored, then listed in the
/// folder of its term under "Recent searches".
/// </summary>
public sealed class SearchService(
    SearchStore store, UserStore users, CreatorFeeds feeds, IYtDlp ytdlp, ISearchShelf shelf, Func<SearchSettings> settings,
    ILogger<SearchService> logger, SearchTimings? timings = null, UserAccess? access = null)
{
    /// <summary>The most videos taken of a playlist, from its start.</summary>
    public const int PlaylistVideos = 200;

    private const int KeptLookups = 50;

    /// <summary>What a lookup brought: for a pasted address also the name and source of the folder it goes in.</summary>
    private sealed record Looked(string Name, string? Source, IReadOnlyList<Video> Videos);
    private readonly SearchTimings _timings = timings ?? SearchTimings.Normal;

    // Making items: one search at a time, for everybody, as each listing deletes what its folder no longer holds
    private readonly SemaphoreSlim _placing = new(1, 1);
    private readonly Dictionary<(int Count, string Query), (Task<Looked> Videos, DateTimeOffset At)> _lookups = [];
    private readonly List<(Guid User, string Query, TaskCompletionSource Overtaken)> _settling = [];

    public bool Enabled => settings().Enabled;

    /// <summary>Search is switched on, the user may use the plugin (without <c>access</c>, everybody may), and search is not blocked for them.</summary>
    public bool Allowed(Guid user) => Enabled && access?.Allowed(user) != false && users.Get(user).Preferences?.SearchBlocked != true;

    /// <summary>
    /// A search from Jellyfin's search box: the items to show, in YouTube's order. Nothing when the search failed, took
    /// too long, or the user typed on.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> BoxAsync(Guid user, string query, CancellationToken cancellationToken)
    {
        var now = settings();
        if (!Allowed(user))
        {
            DebugLog.Write("search", $"'{query}': {DebugLog.User(user)} may not search: nothing is sent to YouTube");
            return [];
        }

        // an address of something else is not searched for as words
        if (YoutubeAddress.IsLinkLike(query) && YoutubeAddress.Link(query) is null) return [];

        var clock = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timings.Box);
        try
        {
            if (!await shelf.OpenToAsync(user).ConfigureAwait(false))
            {
                DebugLog.Write("search", $"'{query}': the YouTube channel is not open to {DebugLog.User(user)}: nothing is sent to YouTube");
                return [];   // nothing goes to YouTube for them
            }

            // an address is pasted, not typed
            var wait = YoutubeAddress.IsLinkLike(query) || Known(query, now.Results) ? TimeSpan.Zero : _timings.Settle;
            if (!await SettleAsync(user, query, wait, limit.Token).ConfigureAwait(false))
            {
                DebugLog.Write("search", $"'{query}': dropped, as a longer or shorter term followed while typing");
                return [];
            }

            var looked = await LookUpAsync(query, now.Results).WaitAsync(limit.Token).ConfigureAwait(false);
            if (looked.Videos.Count == 0) return [];

            DebugLog.Write("search", $"'{query}': making items (after {clock.Elapsed.TotalSeconds:0.0}s)");
            await _placing.WaitAsync(limit.Token).ConfigureAwait(false);
            // once started it finishes even if the caller leaves, so that no folder is left half made
            var placed = Task.Run(
                async () =>
                {
                    try
                    {
                        return await FoundAsync(user, looked, now.VideosPerCreator).ConfigureAwait(false);
                    }
                    finally
                    {
                        _placing.Release();
                    }
                },
                CancellationToken.None);
            var shown = await placed.WaitAsync(limit.Token).ConfigureAwait(false);
            DebugLog.Write("search", $"'{query}': answering {DebugLog.User(user)} with {shown.Count} item(s) after {clock.Elapsed.TotalSeconds:0.0}s");
            return shown;
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("a YouTube search was given up: the player left, or it took too long");
            DebugLog.Write("search", $"'{query}': given up after {clock.Elapsed.TotalSeconds:0.0}s: the player left, or it took too long");
            return [];
        }
        catch (Refusal refusal)
        {
            // their results are stored in a damaged file
            DebugLog.Write("search", $"'{query}': {refusal.Message}");
            return [];
        }
        catch (ToolError error)
        {
            logger.LogWarning("YouTube could not be searched: {Reason}", error.Message);
            DebugLog.Write("search", $"'{query}': failed: {error.Message}");
            return [];
        }
    }

    /// <summary>
    /// A search on the YouTube page or in the search box of Jellyfin Web's YouTube folder: the term gets its folder, or
    /// has it brought up to date. A pasted address of a playlist gets one of the playlist's name; of one video, it leads
    /// to the video.
    /// </summary>
    public async Task<Opened> SaveAsync(Guid user, string? query, CancellationToken cancellationToken)
    {
        var now = settings();
        if (!now.Enabled) throw new Refusal(409, "search is switched off on this server");
        if (!Allowed(user)) throw new Refusal(403, "search is switched off for you");
        var wanted = SearchTerms.Wanted(query) ?? throw new Refusal(422, YoutubeAddress.IsLinkLike(query)
            ? "that is not the address of a video or a playlist (creators are followed on your YouTube page)"
            : $"search for {SearchTerms.MinLength} to {SearchTerms.MaxLength} characters");
        if (!await shelf.OpenToAsync(user).ConfigureAwait(false)) throw new Refusal(403, "the YouTube channel is not available to you");
        DebugLog.Write("search", $"'{wanted}': searched on a YouTube page by {DebugLog.User(user)}");

        // a video the user has already is simply gone to
        var video = YoutubeAddress.Link(wanted)?.VideoId;
        if (video is not null && await HadAsync(user, video, now.VideosPerCreator, cancellationToken).ConfigureAwait(false) is { } had)
            return new Opened(null, had);

        Looked looked;
        try
        {
            // a long playlist takes longer than a search
            looked = await LookUpAsync(wanted, now.Results)
                .WaitAsync(YoutubeAddress.IsLinkLike(wanted) ? _timings.Page * 2 : _timings.Page, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolError error)
        {
            throw new Refusal(502, error.Message);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new Refusal(504, "YouTube took too long to answer");
        }

        if (looked.Videos.Count == 0)
        {
            throw new Refusal(404, video is not null ? "that video cannot be played (it may be a stream that has not started)"
                : looked.Source is null ? "YouTube found no videos for that" : "that playlist has no videos that can be played");
        }

        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var key = await RecordAsync(user, looked, page: true).ConfigureAwait(false);
            var picked = await PlaceAsync(user, key, now.VideosPerCreator).ConfigureAwait(false);
            if (video is null) return new Opened(shelf.FolderId(Term(user, key)), null);
            return picked.TryGetValue(video, out var item)
                ? new Opened(null, item.ItemId)
                : new Opened(shelf.FolderId(Term(user, key)), null);
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>The user's item for a video a creator or a search of theirs already has; null when none does.</summary>
    private async Task<Guid?> HadAsync(Guid user, string videoId, int perCreator, CancellationToken cancellationToken)
    {
        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HomeOf(user, videoId, perCreator) is not { } home) return null;
            if (!Pick(user, [videoId], perCreator).ContainsKey(videoId)) await shelf.ListAsync(home, CancellationToken.None).ConfigureAwait(false);
            return Pick(user, [videoId], perCreator).TryGetValue(videoId, out var item) ? item.ItemId : null;
        }
        catch (ToolError error)
        {
            DebugLog.Write("search", $"{videoId}: {error.Message}");
            return null;
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>
    /// Deletes one search and its folder. With <paramref name="listed"/> false Jellyfin is deleting the folder's item
    /// itself, and only what has to happen first is done. False when the user has no such search.
    /// </summary>
    public async Task<bool> ForgetAsync(Guid user, string key, bool listed, CancellationToken cancellationToken)
    {
        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = store.Get(user);
            if (before.Of(key) is not { } search) return false;
            DebugLog.Write("search", $"deleting {DebugLog.User(user)}'s search '{search.Term}'");
            var after = await store.UpdateAsync(user, d => d.Without(key), CancellationToken.None).ConfigureAwait(false);
            await HandOverAsync(user, before, after).ConfigureAwait(false);
            if (!listed) return true;
            // the last search takes "Recent searches" with it
            if (after.IsEmpty) await shelf.ListRootAsync(CancellationToken.None).ConfigureAwait(false);
            else await shelf.ListAsync(Recent(user), CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>Deletes a user's searches: all of them, or all but what they marked as a favourite.</summary>
    public async Task ClearAsync(Guid user, CancellationToken cancellationToken, bool keepFavourites = false)
    {
        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DebugLog.Write("search", $"clearing {DebugLog.User(user)}'s searches{(keepFavourites ? ", keeping favourites" : string.Empty)}");
            var before = store.Get(user);
            var favourites = keepFavourites ? shelf.Favourites(user) : default;
            var after = await store.UpdateAsync(
                user, d => keepFavourites ? d.Keeping(favourites.Videos, favourites.Folders) : SearchData.Empty, CancellationToken.None)
                .ConfigureAwait(false);
            await HandOverAsync(user, before, after).ConfigureAwait(false);
            if (after.IsEmpty)
            {
                await shelf.ListRootAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // the folders that are gone, then what the others no longer have
            await shelf.ListAsync(Recent(user), CancellationToken.None).ConfigureAwait(false);
            foreach (var search in after.Searches.Where(s => before.Of(s.Key)?.Videos.Count != s.Videos.Count))
                await shelf.ListAsync(Term(user, search.Key), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>Jellyfin's item for "Recent searches"; null when the user has none.</summary>
    public Guid? RecentFolder(Guid user) => store.Get(user).IsEmpty ? null : shelf.FolderId(Recent(user));

    /// <summary>Jellyfin's item for the folder of one search; null while there is none.</summary>
    public Guid? FolderOf(Guid user, string key) => shelf.FolderId(Term(user, key));

    /// <summary>What the YouTube page shows.</summary>
    public SearchView View(Guid user)
    {
        var data = store.Get(user);
        var search = data.Searches.FirstOrDefault(s => string.Equals(s.Term, data.Query, StringComparison.OrdinalIgnoreCase));
        var videos = search?.Videos ?? [];
        var items = videos.Count == 0 ? [] : Pick(user, [.. videos.Select(v => v.Id)], settings().VideosPerCreator);
        return new SearchView(
            Allowed(user), search?.Term,
            [.. videos.Select(v => new SearchHit(
                v.Id, v.Title, v.Channel, v.Duration, v.IsLive, v.Thumbnail, items.TryGetValue(v.Id, out var item) ? item.ItemId.ToString("N") : null))],
            data.Searches.Count,
            search is null ? null : shelf.FolderId(Term(user, search.Key))?.ToString("N"));
    }

    private static ItemId Recent(Guid user) => new(ItemKind.SearchFolder, user, ItemId.RecentKey);

    private static ItemId Term(Guid user, string key) => new(ItemKind.SearchTerm, user, key);

    private async Task<string> RecordAsync(Guid user, Looked looked, bool page)
    {
        var before = store.Get(user);
        var after = await store.UpdateAsync(
            user,
            d =>
            {
                var next = d.Record(looked.Name, looked.Videos, () => shelf.Started(user), DateTimeOffset.UtcNow, typed: !page, source: looked.Source);
                return page ? next with { Query = looked.Name } : next;
            },
            CancellationToken.None).ConfigureAwait(false);
        await HandOverAsync(user, before, after).ConfigureAwait(false);
        return SearchData.KeyOf(looked.Name, looked.Source);
    }

    /// <summary>
    /// Jellyfin deletes from a folder what it no longer lists. Before that happens to videos that another folder is to
    /// keep from now on, those are listed there, which moves their items.
    /// </summary>
    private async Task HandOverAsync(Guid user, SearchData before, SearchData after)
    {
        var gaining = after.Videos.Select(v => v.Id).Distinct()
            .Where(id => before.Home(id) is { } had && had.Key != after.Home(id)!.Key)
            .Select(id => Term(user, after.Home(id)!.Key));
        // and what no search or creator has any more goes to "Recently watched" or "Downloaded", if it is there
        var history = new[] { ItemId.WatchedKey, ItemId.DownloadedKey }.Select(key => new ItemId(ItemKind.LibraryFolder, user, key));
        var dropped = before.Videos.Any(v => after.Find(v.Id) is null);
        foreach (var folder in gaining.Concat(dropped ? history : []).Distinct().ToList())
        {
            if (shelf.FolderId(folder) is not null) await shelf.ListAsync(folder, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Has Jellyfin make the folder of a search, and an item for each of its videos.</summary>
    private async Task<Dictionary<string, ShelfItem>> PlaceAsync(Guid user, string key, int perCreator)
    {
        var search = store.Get(user).Of(key);
        IReadOnlyCollection<string> ids = [.. search?.Videos.Select(v => v.Id) ?? []];
        var picked = new Dictionary<string, ShelfItem>();
        // a second try with a fresh cache key: something else may have listed a folder with older results meanwhile
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                DebugLog.Write("search", "some items are still missing: listing the folders once more");
                store.Touch();
            }

            await shelf.ListAsync(Recent(user), CancellationToken.None).ConfigureAwait(false);
            await shelf.ListAsync(Term(user, key), CancellationToken.None).ConfigureAwait(false);
            picked = Pick(user, ids, perCreator);
            // the others are kept by a creator's folder, or by an earlier search's
            var elsewhere = ids.Where(id => !picked.ContainsKey(id)).Select(id => HomeOf(user, id, perCreator)).OfType<ItemId>()
                .Where(home => home != Term(user, key)).Distinct().ToList();
            foreach (var home in elsewhere)
            {
                try
                {
                    await shelf.ListAsync(home, CancellationToken.None).ConfigureAwait(false);
                }
                catch (ToolError error)
                {
                    DebugLog.Write("search", $"{home.Kind} {home.Key} could not be listed: {error.Message}");
                }
            }

            if (elsewhere.Count > 0) picked = Pick(user, ids, perCreator);
            if (ids.All(picked.ContainsKey)) break;
        }

        return picked;
    }

    private ItemId? HomeOf(Guid user, string videoId, int perCreator)
    {
        foreach (var creator in users.Get(user).Creators)
        {
            if (feeds.Peek(creator.ChannelId) is not { } feed) continue;
            if (feed.Recordings.Take(perCreator).Any(v => v.Id == videoId)) return new ItemId(ItemKind.CreatorFolder, user, creator.ChannelId);
            if (settings().LiveNow && feed.Live.Any(v => v.Id == videoId)) return new ItemId(ItemKind.LiveFolder, user, "all");
        }

        return store.Get(user).Home(videoId) is { } search ? Term(user, search.Key) : null;
    }

    /// <summary>Records a search from Jellyfin's search box and gives each of its videos an item.</summary>
    private async Task<IReadOnlyList<Guid>> FoundAsync(Guid user, Looked looked, int perCreator)
    {
        var key = await RecordAsync(user, looked, page: false).ConfigureAwait(false);
        var picked = await PlaceAsync(user, key, perCreator).ConfigureAwait(false);
        return [.. looked.Videos.Select(v => v.Id).Where(picked.ContainsKey).Select(id => picked[id].ItemId)];
    }

    /// <summary>The best of the user's items for each video: a creator's folder before a search's.</summary>
    private Dictionary<string, ShelfItem> Pick(Guid user, IReadOnlyCollection<string> videoIds, int perCreator)
    {
        var data = store.Get(user);
        var creators = users.Get(user).Creators.Select(c => feeds.Peek(c.ChannelId)).OfType<Feed>().ToList();

        // an item whose folder no longer holds its video goes at the folder's next listing
        bool Listed(ShelfItem item) => item.Kind switch
        {
            ItemKind.Recording => creators.Any(f => f.Recordings.Take(perCreator).Any(v => v.Id == item.VideoId)),
            ItemKind.Live => settings().LiveNow && creators.Any(f => f.Live.Any(v => v.Id == item.VideoId)),
            ItemKind.FoundResult => data.Find(item.VideoId) is not null,
            _ => false,
        };

        return shelf.Items(user, videoIds).Where(Listed)
            .GroupBy(i => i.VideoId)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.Kind == ItemKind.FoundResult ? 1 : 0).First());
    }

    private bool Known(string query, int count)
    {
        lock (_lookups)
        {
            return _lookups.TryGetValue(LookupKey(query, count), out var kept) && kept.Videos.IsCompletedSuccessfully
                && DateTimeOffset.UtcNow - kept.At < _timings.Kept;
        }
    }

    /// <summary>
    /// Waits a moment, as Jellyfin searches while a person types. False when the same user has meanwhile searched for
    /// more of this term, or less of it.
    /// </summary>
    private async Task<bool> SettleAsync(Guid user, string query, TimeSpan wait, CancellationToken cancellationToken)
    {
        var mine = (User: user, Query: query.ToLowerInvariant(), Overtaken: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_settling)
        {
            foreach (var other in _settling)
            {
                if (other.User == user && other.Query != mine.Query
                    && (other.Query.StartsWith(mine.Query, StringComparison.Ordinal) || mine.Query.StartsWith(other.Query, StringComparison.Ordinal)))
                {
                    other.Overtaken.TrySetResult();
                }
            }

            _settling.Add(mine);
        }

        try
        {
            await Task.WhenAny(Task.Delay(wait, cancellationToken), mine.Overtaken.Task).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return !mine.Overtaken.Task.IsCompleted;
        }
        finally
        {
            lock (_settling) _settling.Remove(mine);
        }
    }

    /// <summary>
    /// One run of yt-dlp for everybody asking the same, and its answer kept for a while: Jellyfin asks several times
    /// over. It has its own time limit, so one caller leaving does not take it from the others.
    /// </summary>
    private Task<Looked> LookUpAsync(string query, int count)
    {
        var key = LookupKey(query, count);
        lock (_lookups)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (old, value) in _lookups.ToList())
            {
                if (value.Videos.IsCompleted && (!value.Videos.IsCompletedSuccessfully || now - value.At >= _timings.Kept)) _lookups.Remove(old);
            }

            if (_lookups.TryGetValue(key, out var kept))
            {
                DebugLog.Write("search", $"'{query}': {(kept.Videos.IsCompleted ? $"using the answer from {(now - kept.At).TotalSeconds:0}s ago" : "joining the search under way")}");
                return kept.Videos;
            }

            while (_lookups.Count >= KeptLookups) _lookups.Remove(_lookups.MinBy(l => l.Value.At).Key);
            var videos = AskAsync(query, count);
            _lookups[key] = (videos, now);
            return videos;
        }
    }

    // an address keeps its capitals: ids differ by them
    private static (int, string) LookupKey(string query, int count)
        => YoutubeAddress.Link(query) is { } link ? (0, link.PlaylistId is { } list ? SearchData.PlaylistSource + list : link.VideoId!)
            : (count, query.ToLowerInvariant());

    private async Task<Looked> AskAsync(string query, int count)
    {
        await Task.Yield();   // not while the lock is held
        using var limit = new CancellationTokenSource(YoutubeAddress.IsLinkLike(query) ? _timings.Lookup * 2 : _timings.Lookup);
        if (YoutubeAddress.Link(query) is { } link)
        {
            if (link.PlaylistId is { } list)
            {
                var playlist = await ytdlp.PlaylistAsync(list, PlaylistVideos, limit.Token).ConfigureAwait(false);
                DebugLog.Write("search", $"playlist {list}: '{playlist.Title}', {playlist.Videos.Count} video(s) that can be played");
                return new Looked(playlist.Title, SearchData.PlaylistSource + list, playlist.Videos);
            }

            var one = await ytdlp.VideoAsync(link.VideoId!, limit.Token).ConfigureAwait(false);
            return new Looked(SearchData.LinksName, SearchData.LinksSource, one is null ? [] : [one]);
        }

        DebugLog.Write("search", $"'{query}': asking YouTube for {count} results");
        var clock = Stopwatch.StartNew();
        var videos = await ytdlp.SearchAsync(query, count, limit.Token).ConfigureAwait(false);
        if (DebugLog.On)
        {
            DebugLog.Write("search", $"'{query}': YouTube found {videos.Count} video(s) in {clock.Elapsed.TotalSeconds:0.0}s");
            for (var i = 0; i < videos.Count; i++)
            {
                var v = videos[i];
                DebugLog.Write("search", $"'{query}': {i + 1}. {v.Id} {(v.IsLive ? "live" : $"{v.Duration:0}s")} [{v.Channel}] {v.Title}");
            }
        }

        return new Looked(query, null, videos);
    }
}

public sealed record SearchHit(string VideoId, string Title, string? Channel, double? Duration, bool Live, string Thumbnail, string? ItemId);

/// <summary>The last search made on a YouTube page, and its folder. <c>Searches</c>: how many search folders there are.</summary>
public sealed record SearchView(bool Enabled, string? Query, IReadOnlyList<SearchHit> Results, int Searches, string? FolderId);
