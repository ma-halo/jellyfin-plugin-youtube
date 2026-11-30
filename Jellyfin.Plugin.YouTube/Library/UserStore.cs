using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A creator a user follows. <c>FromGoogle</c>: chosen from the subscriptions, so it goes when Google is disconnected.</summary>
public sealed record Creator(string ChannelId, string Title, string? Thumbnail, bool FromGoogle);

public sealed record Subscription(string ChannelId, string Title, string? Thumbnail);

public sealed record GoogleLink(
    string RefreshToken, string? AccountName, IReadOnlyList<Subscription> Subscriptions, DateTimeOffset ConnectedAt, DateTimeOffset RefreshedAt);

/// <summary>What an administrator set for one user. A null leaves the server's setting.</summary>
public sealed record UserPreferences(bool SearchBlocked = false, int? MinQuality = null, bool? PreferDownload = null)
{
    public static readonly UserPreferences Default = new();
}

public sealed record UserData(IReadOnlyList<Creator> Creators, GoogleLink? Google, UserPreferences? Preferences = null)
{
    public static readonly UserData Empty = new([], null);

    public bool Follows(string channelId) => Creators.Any(c => c.ChannelId == channelId);
}

/// <summary>The parts of a user's data, each in a file of its own.</summary>
[Flags]
public enum UserParts
{
    None = 0,
    Preferences = 1,
    Creators = 2,
    Google = 4,
}

/// <summary>
/// What each Jellyfin user follows and what was set for them, in <c>users/&lt;user&gt;/</c>: <c>preferences.json</c>,
/// <c>creators.json</c> and <c>google.json</c>. The Google sign-in is not encrypted: the files are readable by the
/// server's account only, as Jellyfin's own database with its access tokens is.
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

    /// <summary>Changes whenever anybody's data does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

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
                UserParts.Preferences | UserParts.Creators | UserParts.Google);
        }

        var preferences = folder.LoadKept<UserPreferences>(Part(user, "preferences"));
        var creators = folder.LoadKept<List<Creator>>(Part(user, "creators"),
            list => list.All(c => c is { Title: not null } && YoutubeAddress.IsChannelId(c.ChannelId)));
        var google = folder.LoadKept<GoogleLink>(Part(user, "google"),
            link => !string.IsNullOrEmpty(link.RefreshToken) && link.Subscriptions?.All(s => s is { ChannelId: not null, Title: not null }) == true);

        var damaged = UserParts.None;
        if (folder.IsDamaged(Part(user, "preferences")))
        {
            damaged |= UserParts.Preferences;
            preferences = new UserPreferences(SearchBlocked: true);
        }

        if (folder.IsDamaged(Part(user, "creators"))) damaged |= UserParts.Creators;
        if (folder.IsDamaged(Part(user, "google"))) damaged |= UserParts.Google;
        return (new UserData(creators ?? [], google, preferences), damaged);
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

        var all = _users.Where(u => u.Value.Creators.Count > 0 || u.Value.Google is not null || u.Value.Preferences is not null).ToDictionary();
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
            if (!Equals(before.Google, next.Google)) changed |= UserParts.Google;
            if ((changed & damaged) != 0)
                throw new Refusal(409, "that is stored in a damaged file: an administrator has to restore or delete it first, on the plugin's settings page");

            if (changed.HasFlag(UserParts.Creators)) folder.Keep(Part(user, "creators"), next.Creators);
            if (changed.HasFlag(UserParts.Google)) Store(Part(user, "google"), next.Google);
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
                foreach (var name in new[] { "preferences", "creators", "google" }) folder.Delete(Part(user, name));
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
