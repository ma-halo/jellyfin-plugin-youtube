using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A video that searching in Jellyfin turned up, and when it last did.</summary>
public sealed record Seen(Video Video, DateTimeOffset At);

/// <summary>
/// One user's search results. <c>Saved</c>: those of the last search on the My YouTube page (<c>Query</c>).
/// <c>Found</c>: what searches in Jellyfin's search box turned up, newest first.
/// </summary>
public sealed record SearchData(string? Query, IReadOnlyList<Video> Saved, IReadOnlyList<Seen> Found)
{
    /// <summary>Found videos kept whatever happens to them, and older ones kept because the user started or marked them.</summary>
    public const int Newest = 200, Started = 100;

    public static readonly SearchData Empty = new(null, [], []);

    [JsonIgnore]
    public bool IsEmpty => Saved.Count == 0 && Found.Count == 0;

    public Video? Find(string videoId) => Saved.Concat(Found.Select(s => s.Video)).FirstOrDefault(v => v.Id == videoId);

    /// <summary>The found videos after a search turned up <paramref name="seen"/>: those first, then the older ones.</summary>
    public static IReadOnlyList<Seen> Keep(IReadOnlyList<Seen> old, IReadOnlyList<Video> seen, Func<IReadOnlySet<string>> started, DateTimeOffset now)
    {
        var all = seen.Select(v => new Seen(v, now)).Concat(old.OrderByDescending(s => s.At)).DistinctBy(s => s.Video.Id).ToList();
        if (all.Count <= Newest) return all;
        var wanted = started();
        return [.. all.Take(Newest), .. all.Skip(Newest).Where(s => wanted.Contains(s.Video.Id)).Take(Started)];
    }
}

/// <summary>
/// Each user's search results, in <c>users/&lt;user&gt;/search.json</c>. Items in the search folders exist for as long as they are listed
/// here, also across restarts.
/// </summary>
public sealed class SearchStore(PluginFolder folder)
{
    private readonly ConcurrentDictionary<Guid, SearchData> _users = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private long _revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // starting at the clock: no cache key repeats after a restart

    /// <summary>Changes when what anybody's search folders list does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    private string File(Guid user) => Path.Combine(folder.UserFolder(user), "search.json");

    private SearchData? Read(Guid user) => folder.LoadKept<SearchData>(File(user),
        d => d.Saved?.All(v => v is { Id: not null, Title: not null }) == true && d.Found?.All(f => f?.Video is { Id: not null, Title: not null }) == true);

    /// <summary>The user's results; none while their file is damaged.</summary>
    public SearchData Get(Guid user)
    {
        if (_users.TryGetValue(user, out var kept)) return kept;
        var read = Read(user);
        return read is null && folder.IsDamaged(File(user)) ? SearchData.Empty : _users.GetOrAdd(user, read ?? SearchData.Empty);
    }

    public bool Damaged(Guid user)
    {
        Get(user);
        return folder.IsDamaged(File(user));
    }

    /// <summary>The users who have results, or a damaged file of them.</summary>
    public IReadOnlyList<Guid> Owners()
    {
        var damaged = new List<Guid>();
        if (Directory.Exists(folder.Users))
        {
            foreach (var own in Directory.EnumerateDirectories(folder.Users))
            {
                if (Guid.TryParseExact(Path.GetFileName(own), "N", out var user) && System.IO.File.Exists(File(user)) && Damaged(user)) damaged.Add(user);
            }
        }

        return _users.Where(u => !u.Value.IsEmpty).Select(u => u.Key).Union(damaged).ToList();
    }

    /// <summary>Changes one user's results; one change at a time, saved before it is seen.</summary>
    public async Task<SearchData> UpdateAsync(Guid user, Func<SearchData, SearchData> change, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = Get(user);
            var after = change(before);
            folder.Keep(File(user), after);
            _users[user] = after;
            if (!Shown(before).SequenceEqual(Shown(after))) Touch();
            return after;
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Makes Jellyfin ask for the folders again instead of using what it cached.</summary>
    public void Touch() => Interlocked.Increment(ref _revision);

    public async Task RemoveAsync(Guid user, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            folder.Delete(File(user));
            PluginFolder.Tidy(folder.UserFolder(user));
            _users.TryRemove(user, out _);
            Touch();
        }
        finally
        {
            _writing.Release();
        }
    }

    // which videos each folder holds; not their order or when they were seen
    private static IEnumerable<(bool, string, string, bool)> Shown(SearchData data)
        => data.Saved.Select(v => (true, v.Id, v.Title, v.IsLive))
            .Concat(data.Found.Select(s => (false, s.Video.Id, s.Video.Title, s.Video.IsLive)))
            .OrderBy(v => v.Item1).ThenBy(v => v.Item2, StringComparer.Ordinal);
}
