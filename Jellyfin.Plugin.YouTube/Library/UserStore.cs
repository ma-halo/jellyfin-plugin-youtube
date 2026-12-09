using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A creator a user follows.</summary>
public sealed record Creator(string ChannelId, string Title, string? Thumbnail);

/// <summary>
/// What an administrator set for one user. A null leaves the server's setting. <c>AccessGranted</c> counts only while the
/// server lets selected users in (see <see cref="Access.UserAccess"/>); damaged preferences grant nothing.
/// <c>ChooseQuality</c>: the download button on a video's page lists the qualities to pick from; without it the button
/// downloads in the automatic quality.
/// </summary>
public sealed record UserPreferences(
    bool SearchBlocked = false, int? MinQuality = null, bool? PreferDownload = null, bool AccessGranted = false, bool ChooseQuality = false)
{
    public static readonly UserPreferences Default = new();
}

public sealed record UserData(IReadOnlyList<Creator> Creators, UserPreferences? Preferences = null)
{
    public static readonly UserData Empty = new([]);

    public bool Follows(string channelId) => Creators.Any(c => c.ChannelId == channelId);
}

/// <summary>The parts of a user's data, each in a file of its own.</summary>
[Flags]
public enum UserParts
{
    None = 0,
    Preferences = 1,
    Creators = 2,
}

/// <summary>
/// What each Jellyfin user follows and what was set for them, in <c>users/&lt;user&gt;/</c>: <c>preferences.json</c>,
/// and <c>creators.json</c>.
/// <para>
/// A damaged part reads as empty, except that damaged preferences keep the user from searching (they may have been what
/// forbade it). It cannot be changed until an administrator restores or deletes it; the other parts work as ever.
/// </para>
/// </summary>
public sealed class UserStore(PluginFolder folder)
{
    private readonly ConcurrentDictionary<Guid, UserData> _users = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private long _revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // starting at the clock: no cache key repeats after a restart

    /// <summary>The channels everyone has besides their own.</summary>
    public GlobalCreators Global { get; } = new(folder);

    /// <summary>Changes whenever anybody's data does, or the channels for everyone.</summary>
    public long Revision => Interlocked.Read(ref _revision) + Global.Revision;

    /// <summary>
    /// The creators whose videos a user has: their own and the channels for everyone. For what is listed and played;
    /// a user's own list, which they can change, is <see cref="Get"/>.
    /// </summary>
    public IReadOnlyList<Creator> Followed(Guid user)
    {
        var own = Get(user).Creators;
        var global = Global.Enabled;
        return global.Count == 0 ? own : [.. own, .. global.Where(g => own.All(c => c.ChannelId != g.ChannelId))];
    }

    /// <summary>Every channel somebody has; with <paramref name="accounts"/>, only their own lists count.</summary>
    public IReadOnlyList<string> ChannelIds(IReadOnlySet<Guid>? accounts = null)
        => All().Where(u => accounts?.Contains(u.Key) != false).SelectMany(u => u.Value.Creators).Concat(Global.Enabled)
            .Select(c => c.ChannelId).Distinct().ToList();

    private string Part(Guid user, string name) => Path.Combine(folder.UserFolder(user), name + ".json");

    // all of a user's data in one file, as it was: there only when it could not be split
    private string Old(Guid user) => Path.Combine(folder.Users, user.ToString("N") + ".json");

    public UserData Get(Guid user)
    {
        if (_users.TryGetValue(user, out var kept)) return kept;
        var (data, damaged) = Read(user);
        // what is damaged is read again next time: it may have been deleted meanwhile
        return damaged == UserParts.None ? _users.GetOrAdd(user, data) : data;
    }

    /// <summary>Which of a user's files are damaged.</summary>
    public UserParts Damaged(Guid user) => _users.ContainsKey(user) ? UserParts.None : Read(user).Damaged;

    private (UserData Data, UserParts Damaged) Read(Guid user)
    {
        if (File.Exists(Old(user)))
        {
            folder.MarkDamaged(Old(user), "the user's file of before could not be read");
            return (UserData.Empty with { Preferences = new UserPreferences(SearchBlocked: true) },
                UserParts.Preferences | UserParts.Creators);
        }

        var preferences = folder.LoadKept<UserPreferences>(Part(user, "preferences"));
        var creators = folder.LoadKept<List<Creator>>(Part(user, "creators"),
            list => list.All(c => c is { Title: not null } && YoutubeAddress.IsChannelId(c.ChannelId)));
        var damaged = UserParts.None;
        if (folder.IsDamaged(Part(user, "preferences")))
        {
            damaged |= UserParts.Preferences;
            preferences = new UserPreferences(SearchBlocked: true);
        }

        if (folder.IsDamaged(Part(user, "creators"))) damaged |= UserParts.Creators;
        return (new UserData(creators ?? [], preferences), damaged);
    }

    public IReadOnlyDictionary<Guid, UserData> All()
    {
        if (Directory.Exists(folder.Users))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder.Users))
            {
                var name = Path.GetFileName(entry);
                if (name.EndsWith(".json", StringComparison.Ordinal)) name = name[..^5];
                if (Guid.TryParseExact(name, "N", out var user)) Get(user);
            }
        }

        var all = _users.Where(u => u.Value.Creators.Count > 0 || u.Value.Preferences is not null).ToDictionary();
        // those with damaged files are not kept, and are read here
        if (!Directory.Exists(folder.Users)) return all;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder.Users))
        {
            if (!Guid.TryParseExact(Path.GetFileName(entry).Replace(".json", string.Empty, StringComparison.Ordinal), "N", out var user)
                || _users.ContainsKey(user)) continue;
            var (data, damaged) = Read(user);
            if (damaged != UserParts.None) all[user] = data;
        }

        return all;
    }

    /// <summary>Changes one user's data; one change at a time, saved before it is seen.</summary>
    public async Task<UserData> UpdateAsync(Guid user, Func<UserData, UserData> change, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = Get(user);
            var damaged = Damaged(user);
            var next = change(before);
            var changed = UserParts.None;
            if (!Equals(before.Preferences, next.Preferences)) changed |= UserParts.Preferences;
            if (!before.Creators.SequenceEqual(next.Creators)) changed |= UserParts.Creators;
            if ((changed & damaged) != 0)
                throw new Refusal(409, "that is stored in a damaged file: an administrator has to restore or delete it first, on the plugin's settings page");

            if (changed.HasFlag(UserParts.Creators)) folder.Keep(Part(user, "creators"), next.Creators);
            if (changed.HasFlag(UserParts.Preferences)) Store(Part(user, "preferences"), next.Preferences);
            if (damaged == UserParts.None) _users[user] = next;
            Interlocked.Increment(ref _revision);
            return next;
        }
        finally
        {
            _writing.Release();
        }
    }

    private void Store<T>(string path, T? value)
        where T : class
    {
        if (value is null) folder.Delete(path);
        else folder.Keep(path, value);
    }

    /// <summary>After a file was deleted: everything is read and listed again.</summary>
    public void Reload()
    {
        _users.Clear();
        Global.Reload();
        Interlocked.Increment(ref _revision);
    }

    public async Task RemoveAsync(Guid user, CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            folder.Delete(Old(user));
            if (Directory.Exists(folder.UserFolder(user)))
            {
                foreach (var name in new[] { "preferences", "creators" }) folder.Delete(Part(user, name));
                PluginFolder.Tidy(folder.UserFolder(user));
            }

            _users.TryRemove(user, out _);
            Interlocked.Increment(ref _revision);
        }
        finally
        {
            _writing.Release();
        }
    }
}
