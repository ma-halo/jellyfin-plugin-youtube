using System.Diagnostics;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Search;

public sealed record SearchSettings(bool Enabled, int Results, int VideosPerCreator);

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

    /// <summary>Has Jellyfin make the items of one of the user's search folders match what is stored.</summary>
    Task ListAsync(Guid user, string folderKey, CancellationToken cancellationToken);

    /// <summary>The same for the channel's root: folders that have become empty go, with their items.</summary>
    Task ListRootAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Searching YouTube. Jellyfin can only show items that exist, so every result is first stored, then listed as an item
/// of one of the user's two search folders.
/// </summary>
public sealed class SearchService(
    SearchStore store, UserStore users, CreatorFeeds feeds, IYtDlp ytdlp, ISearchShelf shelf, Func<SearchSettings> settings,
    ILogger<SearchService> logger, SearchTimings? timings = null)
{
    private const int KeptLookups = 50;
    private readonly SearchTimings _timings = timings ?? SearchTimings.Normal;

    // Making items: one search at a time, for everybody, as each listing deletes what its folder no longer holds
    private readonly SemaphoreSlim _placing = new(1, 1);
    private readonly Dictionary<(int Count, string Query), (Task<IReadOnlyList<Video>> Videos, DateTimeOffset At)> _lookups = [];
    private readonly List<(Guid User, string Query, TaskCompletionSource Overtaken)> _settling = [];

    public bool Enabled => settings().Enabled;

    /// <summary>Search is switched on, and not blocked for this user.</summary>
    public bool Allowed(Guid user) => Enabled && users.Get(user).Preferences?.SearchBlocked != true;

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

            var wait = Known(query, now.Results) ? TimeSpan.Zero : _timings.Settle;
            if (!await SettleAsync(user, query, wait, limit.Token).ConfigureAwait(false))
            {
                DebugLog.Write("search", $"'{query}': dropped, as a longer or shorter term followed while typing");
                return [];
            }

            var videos = await LookUpAsync(query, now.Results).WaitAsync(limit.Token).ConfigureAwait(false);
            if (videos.Count == 0) return [];

            DebugLog.Write("search", $"'{query}': making items (after {clock.Elapsed.TotalSeconds:0.0}s)");
            await _placing.WaitAsync(limit.Token).ConfigureAwait(false);
            // once started it finishes even if the caller leaves, so that no folder is left half made
            var placed = Task.Run(
                async () =>
                {
                    try
                    {
                        return await FoundAsync(user, videos, now.VideosPerCreator).ConfigureAwait(false);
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

    /// <summary>A search on the My YouTube page: its results replace those of the one before.</summary>
    public async Task SaveAsync(Guid user, string? query, CancellationToken cancellationToken)
    {
        var now = settings();
        if (!now.Enabled) throw new Refusal(409, "search is switched off on this server");
        if (!Allowed(user)) throw new Refusal(403, "search is switched off for you");
        var wanted = SearchTerms.Clean(query)
            ?? throw new Refusal(422, $"search for {SearchTerms.MinLength} to {SearchTerms.MaxLength} characters");
        if (!await shelf.OpenToAsync(user).ConfigureAwait(false)) throw new Refusal(403, "the YouTube channel is not available to you");
        DebugLog.Write("search", $"'{wanted}': searched on the YouTube page by {DebugLog.User(user)}");

        IReadOnlyList<Video> videos;
        try
        {
            videos = await LookUpAsync(wanted, now.Results).WaitAsync(_timings.Page, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolError error)
        {
            throw new Refusal(502, error.Message);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new Refusal(504, "YouTube took too long to answer");
        }

        if (videos.Count == 0) throw new Refusal(404, "YouTube found no videos for that");

        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await store.UpdateAsync(user, d => d with { Query = wanted, Saved = videos }, CancellationToken.None).ConfigureAwait(false);
            // listed even when every item is there: this is what removes the earlier results
            await shelf.ListAsync(user, ItemId.SavedKey, CancellationToken.None).ConfigureAwait(false);
            if (Missing(user, videos, ItemKind.SearchResult))
            {
                store.Touch();
                await shelf.ListAsync(user, ItemId.SavedKey, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>Forgets all of a user's results, from both searches.</summary>
    public async Task ClearAsync(Guid user, CancellationToken cancellationToken)
    {
        await _placing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DebugLog.Write("search", $"clearing {DebugLog.User(user)}'s search results");
            await store.UpdateAsync(user, _ => SearchData.Empty, CancellationToken.None).ConfigureAwait(false);
            await shelf.ListRootAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _placing.Release();
        }
    }

    /// <summary>What the My YouTube page shows.</summary>
    public SearchView View(Guid user)
    {
        var data = store.Get(user);
        var items = data.Saved.Count == 0
            ? []
            : shelf.Items(user, [.. data.Saved.Select(v => v.Id)]).Where(i => i.Kind == ItemKind.SearchResult)
                .DistinctBy(i => i.VideoId).ToDictionary(i => i.VideoId, i => i.ItemId);
        return new SearchView(
            Allowed(user), data.Query,
            [.. data.Saved.Select(v => new SearchHit(
                v.Id, v.Title, v.Channel, v.Duration, v.IsLive, v.Thumbnail, items.TryGetValue(v.Id, out var item) ? item.ToString("N") : null))],
            data.Found.Count);
    }

    /// <summary>Gives each found video an item, using one the user already has where there is one.</summary>
    private async Task<IReadOnlyList<Guid>> FoundAsync(Guid user, IReadOnlyList<Video> videos, int perCreator)
    {
        IReadOnlyCollection<string> ids = [.. videos.Select(v => v.Id)];
        var picked = Pick(user, ids, perCreator);
        var elsewhere = picked.Where(p => p.Value.Kind != ItemKind.FoundResult).Select(p => p.Key).ToHashSet();
        var ours = videos.Where(v => !elsewhere.Contains(v.Id)).ToList();
        DebugLog.Write("search", $"items: {elsewhere.Count} used from creators' folders or saved results, {picked.Count - elsewhere.Count} found before, "
            + $"{ids.Count(id => !picked.ContainsKey(id))} to make");
        if (ours.Count > 0)
        {
            await store.UpdateAsync(
                user, d => d with { Found = SearchData.Keep(d.Found, ours, () => shelf.Started(user), DateTimeOffset.UtcNow) },
                CancellationToken.None).ConfigureAwait(false);
        }

        // a second try with a fresh cache key: something else may have listed the folder with older results meanwhile
        for (var attempt = 0; attempt < 2 && ids.Any(id => !picked.ContainsKey(id)); attempt++)
        {
            if (attempt > 0)
            {
                DebugLog.Write("search", "some items are still missing: listing the folder once more");
                store.Touch();
            }

            await shelf.ListAsync(user, ItemId.FoundKey, CancellationToken.None).ConfigureAwait(false);
            picked = Pick(user, ids, perCreator);
        }

        return [.. ids.Where(picked.ContainsKey).Select(id => picked[id].ItemId)];
    }

    /// <summary>The best of the user's items for each video: a creator's folder before the search folders.</summary>
    private Dictionary<string, ShelfItem> Pick(Guid user, IReadOnlyCollection<string> videoIds, int perCreator)
    {
        var data = store.Get(user);
        var creators = users.Get(user).Creators.Select(c => feeds.Peek(c.ChannelId)).OfType<Feed>().ToList();

        // an item whose folder no longer holds its video goes at the folder's next listing
        bool Listed(ShelfItem item) => item.Kind switch
        {
            ItemKind.Recording => creators.Any(f => f.Recordings.Take(perCreator).Any(v => v.Id == item.VideoId)),
            ItemKind.Live => creators.Any(f => f.Live.Any(v => v.Id == item.VideoId)),
            ItemKind.SearchResult => data.Saved.Any(v => v.Id == item.VideoId),
            ItemKind.FoundResult => data.Found.Any(s => s.Video.Id == item.VideoId),
            _ => false,
        };

        return shelf.Items(user, videoIds).Where(Listed)
            .GroupBy(i => i.VideoId)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.Kind switch { ItemKind.SearchResult => 1, ItemKind.FoundResult => 2, _ => 0 }).First());
    }

    private bool Missing(Guid user, IReadOnlyList<Video> videos, ItemKind kind)
    {
        var there = shelf.Items(user, [.. videos.Select(v => v.Id)]).Where(i => i.Kind == kind).Select(i => i.VideoId).ToHashSet();
        return videos.Any(v => !there.Contains(v.Id));
    }

    private bool Known(string query, int count)
    {
        lock (_lookups)
        {
            return _lookups.TryGetValue((count, query.ToLowerInvariant()), out var kept) && kept.Videos.IsCompletedSuccessfully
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
    private Task<IReadOnlyList<Video>> LookUpAsync(string query, int count)
    {
        var key = (count, query.ToLowerInvariant());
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

    private async Task<IReadOnlyList<Video>> AskAsync(string query, int count)
    {
        await Task.Yield();   // not while the lock is held
        using var limit = new CancellationTokenSource(_timings.Lookup);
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

        return videos;
    }
}

public sealed record SearchHit(string VideoId, string Title, string? Channel, double? Duration, bool Live, string Thumbnail, string? ItemId);

/// <summary><c>Found</c>: how many videos the folder of searches made in Jellyfin holds.</summary>
public sealed record SearchView(bool Enabled, string? Query, IReadOnlyList<SearchHit> Results, int Found);
