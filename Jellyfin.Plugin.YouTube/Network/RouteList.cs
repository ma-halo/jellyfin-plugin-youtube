using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;

namespace Jellyfin.Plugin.YouTube.Network;

/// <summary>
/// How a proxy or a cookie set stands. A failed one is not used again until an administrator fixes it (changes it, or
/// tests it successfully). A resting one was refused by YouTube's bot check: it is tried only after the others for a
/// while.
/// </summary>
public sealed record Health(
    bool Failed = false, string? Problem = null, DateTimeOffset? ProblemAt = null, DateTimeOffset? WorkedAt = null,
    DateTimeOffset? RestingUntil = null)
{
    public static readonly Health Unknown = new();
}

public interface IRouteEntry
{
    string Id { get; }

    string Name { get; }

    bool Enabled { get; }

    Health Health { get; }

    /// <summary>The entry's place in the administrator's order of preference.</summary>
    int Order { get; }
}

/// <summary>
/// Proxies or cookie sets in the administrator's order of preference, each in a file of its own,
/// <c>&lt;directory&gt;/&lt;id&gt;.json</c>. A damaged file is left alone and its entry left out;
/// <paramref name="before"/> is the single file they were all in once, there only when it could not be split.
/// </summary>
public abstract class RouteList<T>(PluginFolder folder, string directory, string before, string kind, Func<DateTimeOffset>? clock = null)
    where T : class, IRouteEntry
{
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Noted = TimeSpan.FromMinutes(5);   // how often "it worked" is written down
    private List<T>? _entries;

    protected Lock Changing { get; } = new();

    protected DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    protected abstract T With(T entry, Health health);

    protected abstract T Placed(T entry, int order);

    /// <summary>Whether what a file holds can be used as an entry.</summary>
    protected abstract bool Sound(T entry);

    private string FileOf(string id) => Path.Combine(directory, id + ".json");

    private bool Mine(string path) => path == before || Path.GetDirectoryName(path) == directory;

    // call with the lock held
    protected List<T> Entries()
    {
        // while a file is damaged the folder is read again: it may have been deleted or mended
        if (_entries is null || folder.Damaged.Any(d => Mine(d.Path))) _entries = Load();
        return _entries;
    }

    protected virtual List<T> Load()
    {
        var entries = new List<T>();
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (folder.LoadKept<T>(file, e => e.Id == id && e.Name is not null && e.Health is not null && Sound(e)) is { } entry) entries.Add(entry);
            }
        }

        if (File.Exists(before)) folder.MarkDamaged(before, "the list of before could not be read");
        return [.. entries.OrderBy(e => e.Order).ThenBy(e => e.Id, StringComparer.Ordinal)];
    }

    private void Save(T entry) => folder.Keep(FileOf(entry.Id), entry);

    /// <summary>Reads the folder again, after a file in it was restored.</summary>
    public void Reload()
    {
        lock (Changing) _entries = null;
    }

    public IReadOnlyList<T> All()
    {
        lock (Changing) return Entries().ToList();
    }

    /// <summary>The damaged files among these.</summary>
    public IReadOnlyList<DamagedFile> Broken
    {
        get
        {
            lock (Changing)
            {
                Entries();
                return folder.Damaged.Where(d => Mine(d.Path)).ToList();
            }
        }
    }

    /// <summary>Whether any is set up, usable or not; a damaged file counts.</summary>
    public bool Configured
    {
        get
        {
            lock (Changing) return Entries().Count > 0 || Broken.Count > 0;
        }
    }

    public T? Get(string id)
    {
        lock (Changing) return Entries().FirstOrDefault(e => e.Id == id);
    }

    public static bool Usable(T? entry) => entry is { Enabled: true, Health.Failed: false };

    public bool Resting(T entry) => entry.Health.RestingUntil > Now;

    /// <summary>The first one to try: in order, those that are resting last. Null when none can be used.</summary>
    public virtual T? Pick(IReadOnlySet<string>? excluded = null)
    {
        lock (Changing)
        {
            return Entries().Where(e => Usable(e) && excluded?.Contains(e.Id) != true)
                .OrderBy(Resting).FirstOrDefault();   // OrderBy keeps the list's order among equals
        }
    }

    /// <summary>Changes one entry; null when there is no such one.</summary>
    public T? Update(string id, Func<T, T> change)
    {
        lock (Changing)
        {
            var entries = Entries();
            var at = entries.FindIndex(e => e.Id == id);
            if (at < 0) return null;
            var next = change(entries[at]);
            Save(next);
            return entries[at] = next;
        }
    }

    protected T Append(T entry)
    {
        lock (Changing)
        {
            var entries = Entries();
            var placed = Placed(entry, entries.Count == 0 ? 0 : entries.Max(e => e.Order) + 1);
            Save(placed);
            entries.Add(placed);
            return placed;
        }
    }

    public virtual bool Remove(string id)
    {
        lock (Changing)
        {
            var entries = Entries();
            if (entries.All(e => e.Id != id)) return false;
            folder.Delete(FileOf(id));
            entries.RemoveAll(e => e.Id == id);
            return true;
        }
    }

    /// <summary>Puts the entries in the order of the ids; ones not named keep their order after those.</summary>
    public void Reorder(IReadOnlyList<string> ids)
    {
        lock (Changing)
        {
            var entries = Entries();
            var ordered = entries.OrderBy(e => ids.Contains(e.Id) ? ids.TakeWhile(i => i != e.Id).Count() : ids.Count).ToList();
            for (var place = 0; place < ordered.Count; place++)
            {
                if (ordered[place].Order == place) continue;
                ordered[place] = Placed(ordered[place], place);
                Save(ordered[place]);
            }

            entries.Clear();
            entries.AddRange(ordered);
        }
    }

    public void Fail(string id, string problem)
    {
        var now = Now;
        if (Update(id, e => With(e, e.Health with { Failed = true, Problem = problem, ProblemAt = now, RestingUntil = null })) is { } failed)
            DebugLog.Write("network", $"{kind} '{failed.Name}' is marked failed: {problem}");
    }

    /// <summary>Refused for now: tried after the others for a while.</summary>
    public void Refused(string id, string problem)
    {
        var now = Now;
        if (Update(id, e => With(e, e.Health with { Problem = problem, ProblemAt = now, RestingUntil = now + Rest })) is { } resting)
            DebugLog.Write("network", $"{kind} '{resting.Name}' rests until {resting.Health.RestingUntil:u}: {problem}");
    }

    /// <summary>It worked.</summary>
    public void Worked(string id)
    {
        var now = Now;
        if (Get(id) is not { } entry || entry.Health is { Problem: null, Failed: false, WorkedAt: { } before } && now - before < Noted) return;
        // one that was marked failed meanwhile stays failed
        if (!entry.Health.Failed) Update(id, e => With(e, new Health(WorkedAt: now)));
    }

    /// <summary>The administrator fixed it, or a test passed: forget what was wrong.</summary>
    public void Clear(string id, bool worked) => Update(id, e => With(e, new Health(WorkedAt: worked ? Now : null)));
}
