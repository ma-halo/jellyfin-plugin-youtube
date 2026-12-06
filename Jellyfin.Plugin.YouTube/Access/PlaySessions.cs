using System.Collections.Concurrent;

namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>
/// The play sessions that Jellyfin has handed to a signed-in user, for one of our items. Some players (Wholphin,
/// Swiftfin) ask for the file itself without a token: only the session id in the address says who they are. A
/// session is made when Jellyfin answers "how do I play this", which only an allowed user gets, so a request that names
/// one is that user's, and one that names none, or one made for another item, is nobody's.
/// </summary>
public sealed class PlaySessions(TimeProvider? clock = null)
{
    /// <summary>A session stays good this long after it was last used: a film can be paused for hours.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(12);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Session, Guid Item), (Guid User, DateTimeOffset Used)> _sessions = new();
    private long _lastPruned;

    /// <summary>Notes that Jellyfin answered the user's question how to play the item, with this session.</summary>
    public void Grant(string? session, Guid item, Guid user)
    {
        if (string.IsNullOrEmpty(session) || item == Guid.Empty || user == Guid.Empty) return;
        var now = _clock.GetUtcNow();
        Prune(now);
        _sessions[(session, item)] = (user, now);
    }

    /// <summary>The user the session was given to for this item, or null when there is none, or it has lapsed.</summary>
    public Guid? UserOf(string? session, Guid item)
    {
        if (string.IsNullOrEmpty(session) || !_sessions.TryGetValue((session, item), out var found)) return null;
        var now = _clock.GetUtcNow();
        if (now - found.Used >= Kept)
        {
            _sessions.TryRemove(new KeyValuePair<(string, Guid), (Guid, DateTimeOffset)>((session, item), found));
            return null;
        }

        _sessions[(session, item)] = (found.User, now);
        return found.User;
    }

    private void Prune(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastPruned);
        if (now.UtcTicks - last < TimeSpan.FromMinutes(10).Ticks || Interlocked.CompareExchange(ref _lastPruned, now.UtcTicks, last) != last) return;
        foreach (var (key, value) in _sessions)
        {
            if (now - value.Used >= Kept) _sessions.TryRemove(new KeyValuePair<(string, Guid), (Guid, DateTimeOffset)>(key, value));
        }
    }
}
