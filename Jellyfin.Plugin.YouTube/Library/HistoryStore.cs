using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A video a user watched or downloaded. <c>Kind</c> is that of the item they did it with.</summary>
public sealed record Kept(Video Video, [property: JsonConverter(typeof(JsonStringEnumConverter<ItemKind>))] ItemKind Kind, DateTimeOffset At);

/// <summary>What one user watched and downloaded, the latest first.</summary>
public sealed record HistoryData(IReadOnlyList<Kept> Watched, IReadOnlyList<Kept> Downloaded)
{
    public static readonly HistoryData Empty = new([], []);

    [JsonIgnore]
    public bool IsEmpty => Watched.Count == 0 && Downloaded.Count == 0;

    [JsonIgnore]
    public IEnumerable<Kept> All => Watched.Concat(Downloaded);

    public Video? Find(string videoId) => All.FirstOrDefault(k => k.Video.Id == videoId)?.Video;
}

/// <summary>
/// Each user's history, in <c>users/&lt;user&gt;/history.json</c>: what the folders "Recently watched" and "Downloaded"
/// list. Each video is stored whole, so that it can still be played when no creator's list holds it any more.
/// </summary>
public sealed class HistoryStore(PluginFolder folder)
{
    private readonly ConcurrentDictionary<Guid, HistoryData> _users = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private long _revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // starting at the clock: no cache key repeats after a restart

    /// <summary>Changes when which videos anybody's history holds does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    private string File(Guid user) => Path.Combine(folder.UserFolder(user), "history.json");

    private static bool Sound(IReadOnlyList<Kept>? list) => list?.All(k => k?.Video is { Id: not null, Title: not null }) == true;

    private HistoryData? Read(Guid user) => folder.LoadKept<HistoryData>(File(user), d => Sound(d.Watched) && Sound(d.Downloaded));

    /// <summary>The user's history; nothing while their file is damaged.</summary>
    public HistoryData Get(Guid user)
    {
        if (_users.TryGetValue(user, out var kept)) return kept;
        var read = Read(user);
        return read is null && folder.IsDamaged(File(user)) ? HistoryData.Empty : _users.GetOrAdd(user, read ?? HistoryData.Empty);
    }

    public bool Damaged(Guid user)
    {
        Get(user);
        return folder.IsDamaged(File(user));
    }

    /// <summary>Whether anything was ever stored for the user, also an empty history.</summary>
    public bool Exists(Guid user) => System.IO.File.Exists(File(user));

    /// <summary>The users who have a history, or a damaged file of it.</summary>
    public IReadOnlyList<Guid> Owners()
    {
        var damaged = new List<Guid>();
        if (Directory.Exists(folder.Users))
        {
            foreach (var own in Directory.EnumerateDirectories(folder.Users))
            {
                if (Guid.TryParseExact(Path.GetFileName(own), "N", out var user) && Exists(user) && Damaged(user)) damaged.Add(user);
            }
        }

        return _users.Where(u => !u.Value.IsEmpty).Select(u => u.Key).Union(damaged).ToList();
    }

    /// <summary>Changes one user's history; one change at a time, saved before it is seen.</summary>
    public async Task<HistoryData> UpdateAsync(Guid user, Func<HistoryData, HistoryData> change, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = Get(user);
            var after = change(before);
            if (ReferenceEquals(before, after) && Exists(user)) return before;
            folder.Keep(File(user), after);
            _users[user] = after;
            if (!Shown(before).SequenceEqual(Shown(after))) Interlocked.Increment(ref _revision);
            return after;
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>After a file was deleted or restored: everything is read and listed again.</summary>
    public void Reload()
    {
        _users.Clear();
        Interlocked.Increment(ref _revision);
    }

    public async Task RemoveAsync(Guid user, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            folder.Delete(File(user));
            PluginFolder.Tidy(folder.UserFolder(user));
            _users.TryRemove(user, out _);
            Interlocked.Increment(ref _revision);
        }
        finally
        {
            _writing.Release();
        }
    }

    // which videos each list holds; not their order or times, which Jellyfin does not take from a listing
    private static IEnumerable<(bool, string, ItemKind)> Shown(HistoryData data)
        => data.Watched.Select(k => (true, k.Video.Id, k.Kind)).Concat(data.Downloaded.Select(k => (false, k.Video.Id, k.Kind)))
            .OrderBy(k => k.Item1).ThenBy(k => k.Item2, StringComparer.Ordinal);
}
