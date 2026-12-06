using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A video that searching in Jellyfin turned up, as versions before search folders per term stored it.</summary>
public sealed record Seen(Video Video, DateTimeOffset At);

/// <summary>
/// One folder of "Recent searches": a term a user searched for and what it turned up, in YouTube's order, or what
/// pasted addresses brought (<c>Source</c>, null for a term: a playlist, or the single videos). <c>Term</c> is the
/// folder's name. <c>Made</c>: when it was first searched or pasted; <c>At</c>: when last.
/// </summary>
public sealed record Search(
    string Term, DateTimeOffset Made, DateTimeOffset At, IReadOnlyList<Video> Videos,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null)
{
    /// <summary>
    /// Names the search's folder. Searching the same term again, however it is capitalised, is the same search, and so
    /// is pasting the same playlist.
    /// </summary>
    [JsonIgnore]
    public string Key => SearchData.KeyOf(Term, Source);

    /// <summary>Shown in the playlist's own order.</summary>
    [JsonIgnore]
    public bool IsPlaylist => Source?.StartsWith(SearchData.PlaylistSource, StringComparison.Ordinal) == true;
}

/// <summary>
/// One user's searches, the latest first; each is a folder under "Recent searches". <c>Query</c>: the term of the last
/// search made on the YouTube page or in the search box of Jellyfin Web's YouTube folder, which the page shows.
/// <c>Saved</c> and <c>Found</c> are only read from files of earlier versions: see <see cref="Upgraded"/>.
/// </summary>
public sealed record SearchData(
    string? Query,
    IReadOnlyList<Search> Searches,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Video>? Saved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Seen>? Found = null)
{
    /// <summary>
    /// Searches kept. Beyond this many the oldest go, except those holding a video the user started or marked, of which
    /// up to <see cref="Started"/> more are kept.
    /// </summary>
    public const int Newest = 25, Started = 25;

    /// <summary>What the results of Jellyfin's search box are listed as, which earlier versions kept without their terms.</summary>
    public const string Earlier = "Earlier results";

    /// <summary>A longer term this soon after a shorter one is the same search, still being typed.</summary>
    public static readonly TimeSpan Typing = TimeSpan.FromSeconds(20);

    /// <summary>The folder of single videos whose addresses were pasted: its source, its name, and how many it keeps.</summary>
    public const string LinksSource = "links", LinksName = "Pasted links";

    public const int Links = 100;

    /// <summary>What a playlist's source starts with; its id follows.</summary>
    public const string PlaylistSource = "list:";

    public static readonly SearchData Empty = new(null, []);

    [JsonIgnore]
    public bool IsEmpty => Searches.Count == 0;

    [JsonIgnore]
    public IEnumerable<Video> Videos => Searches.SelectMany(s => s.Videos);

    // a source is set apart by a line end, which no term holds; its ids keep their capitals
    public static string KeyOf(string term, string? source = null)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source is null ? term.ToLowerInvariant() : "\n" + source)))[..16];

    public Search? Of(string key) => Searches.FirstOrDefault(s => s.Key == key);

    public Video? Find(string videoId) => Videos.FirstOrDefault(v => v.Id == videoId);

    /// <summary>
    /// The search whose folder keeps a video's item: of those that have it, the one made first, so that searching again
    /// moves nothing. The others show the same item.
    /// </summary>
    public Search? Home(string videoId)
        => Searches.Where(s => s.Videos.Any(v => v.Id == videoId)).OrderBy(s => s.Made).ThenBy(s => s.Key, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// After a search: it comes first. Videos the term turned up before stay if the user started or marked them. With
    /// <paramref name="typed"/>, a term just searched that this one continues is taken as the same search. Pasted single
    /// videos are added to those pasted before.
    /// </summary>
    public SearchData Record(
        string term, IReadOnlyList<Video> videos, Func<IReadOnlySet<string>> started, DateTimeOffset now, bool typed = false, string? source = null)
    {
        IReadOnlySet<string>? marked = null;
        IReadOnlySet<string> Marked() => marked ??= started();

        var key = KeyOf(term, source);
        var before = Of(key);
        var others = Searches.Where(s => s.Key != key).ToList();
        if (typed && source is null && others.Count > 0 && others[0].Source is null && now - others[0].At < Typing && term.StartsWith(others[0].Term, StringComparison.OrdinalIgnoreCase)
            && !others[0].Videos.Any(v => Marked().Contains(v.Id)))
        {
            others.RemoveAt(0);
        }

        var ids = videos.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        var kept = (source == LinksSource
            ? before?.Videos.Where(v => !ids.Contains(v.Id)).Take(Math.Max(0, Links - videos.Count))
            : before?.Videos.Where(v => !ids.Contains(v.Id) && Marked().Contains(v.Id)))?.ToList() ?? [];
        // a term keeps the name it was first typed with; a playlist takes the one it has now
        var name = source is null ? before?.Term ?? term : term;
        var all = others.Prepend(new Search(name, before?.Made ?? now, now, [.. videos, .. kept], source)).ToList();
        if (all.Count > Newest)
        {
            all = [.. all.Take(Newest), .. all.Skip(Newest).Where(s => s.Videos.Any(v => Marked().Contains(v.Id))).Take(Started)];
        }

        return this with { Searches = all };
    }

    /// <summary>
    /// Only what is a favourite: a favourite folder stays as it is, any other keeps its favourite videos and goes when it
    /// has none.
    /// </summary>
    public SearchData Keeping(IReadOnlySet<string> videos, IReadOnlySet<string> folders)
    {
        var kept = Searches.Select(s => folders.Contains(s.Key) ? s : s with { Videos = s.Videos.Where(v => videos.Contains(v.Id)).ToList() })
            .Where(s => folders.Contains(s.Key) || s.Videos.Count > 0).ToList();
        return this with { Searches = kept, Query = kept.Any(s => string.Equals(s.Term, Query, StringComparison.OrdinalIgnoreCase)) ? Query : null };
    }

    public SearchData Without(string key)
        => this with { Searches = Searches.Where(s => s.Key != key).ToList(), Query = string.Equals(Of(key)?.Term, Query, StringComparison.OrdinalIgnoreCase) ? null : Query };

    /// <summary>
    /// Whether this is something a search file may hold. Files of earlier versions have <c>Saved</c> and <c>Found</c>
    /// and no <c>Searches</c>.
    /// </summary>
    [JsonIgnore]
    public bool Sound
    {
        get
        {
            static bool Videos(IEnumerable<Video?> videos) => videos.All(v => v is { Id: not null, Title: not null });
            return (Searches is not null || (Saved is not null && Found is not null))
                && Searches?.All(s => s is { Term: not null, Videos: not null } && Videos(s.Videos)) != false
                && (Saved is null || Videos(Saved))
                && Found?.All(f => f?.Video is { Id: not null, Title: not null }) != false;
        }
    }

    /// <summary>In today's shape: what was saved on the page under its term, what was found without one together.</summary>
    public SearchData Upgraded()
    {
        if (Searches is not null && Saved is null && Found is null) return this;
        var searches = (Searches ?? []).ToList();
        void Add(string term, DateTimeOffset at, IReadOnlyList<Video> videos)
        {
            if (videos.Count > 0 && searches.All(s => s.Key != KeyOf(term))) searches.Add(new Search(term, at, at, videos));
        }

        var found = (Found ?? []).OrderByDescending(f => f.At).ToList();
        var latest = found.Count > 0 ? found[0].At : DateTimeOffset.UnixEpoch;
        Add(Query ?? Earlier, latest, Saved ?? []);
        Add(Earlier, latest.AddSeconds(-1), found.Select(f => f.Video).ToList());
        return new SearchData(Query, searches.OrderByDescending(s => s.At).ToList());
    }
}

/// <summary>
/// Each user's searches, in <c>users/&lt;user&gt;/search.json</c>. Items in the search folders exist for as long as they are listed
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

    private SearchData? Read(Guid user) => folder.LoadKept<SearchData>(File(user), d => d.Sound)?.Upgraded();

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

    // which videos each folder holds; not their order or when they were searched
    private static IEnumerable<(string, string, string, bool)> Shown(SearchData data)
        => data.Searches.SelectMany(s => s.Videos.Select(v => (s.Key, v.Id, v.Title, v.IsLive)).Prepend((s.Key, string.Empty, s.Term, false)))
            .OrderBy(v => v.Item1, StringComparer.Ordinal).ThenBy(v => v.Item2, StringComparer.Ordinal);
}
