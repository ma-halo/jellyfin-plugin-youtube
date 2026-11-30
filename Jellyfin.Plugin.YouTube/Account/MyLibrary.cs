using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Google;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Account;

/// <summary>A refusal in words fit to show the user.</summary>
public sealed class Refusal(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record SignInStarted(string UserCode, string VerificationUrl, int ExpiresIn, int Interval);

/// <summary>What one user can do with their own list: follow creators by address, or from their Google subscriptions.</summary>
public sealed class MyLibrary(
    UserStore users, CreatorFeeds feeds, IYtDlp ytdlp, GoogleClient google, Func<GoogleApp?> app, Func<int> limit, Action changed,
    Func<DateTimeOffset>? clock = null)
{
    private sealed record Pending(DeviceCode Code, DateTimeOffset Expires, DateTimeOffset NextPoll, TimeSpan Interval);

    private readonly ConcurrentDictionary<Guid, Pending> _signIns = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _polling = new();

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    public bool GoogleAvailable => app() is not null;

    public int Limit => limit();

    public UserData Get(Guid user) => users.Get(user);

    private Refusal TooMany(int wanted) => new(409, $"at most {limit()} creators per user: this would make {wanted}");

    public async Task<UserData> AddAsync(Guid user, string? address, CancellationToken cancellationToken)
    {
        var url = YoutubeAddress.Creator(address)
            ?? throw new Refusal(422, "that is not a creator's page: paste something like @NASA or https://www.youtube.com/@NASA");
        if (users.Get(user).Creators.Count >= limit()) throw TooMany(users.Get(user).Creators.Count + 1);
        Listing listing;
        try
        {
            // one entry is enough to learn which channel the address names
            listing = await ytdlp.ListAsync(url + "/videos", 1, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolError error) when (error.Message.Contains("does not have a videos tab", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                listing = await ytdlp.ListAsync(url + "/streams", 1, cancellationToken).ConfigureAwait(false);
            }
            catch (ToolError again)
            {
                throw new Refusal(422, again.Message);
            }
        }
        catch (ToolError error)
        {
            throw new Refusal(422, error.Message);
        }

        var id = listing.ChannelId ?? throw new Refusal(422, "no channel was found at that address");
        var creator = new Creator(id, listing.Title ?? id, listing.Avatar, FromGoogle: false);
        DebugLog.Write("creator", $"{DebugLog.User(user)} follows {creator.Title} ({id}), added as {url}");
        var result = await users.UpdateAsync(user, data =>
        {
            if (data.Follows(id)) return data;
            if (data.Creators.Count >= limit()) throw TooMany(data.Creators.Count + 1);
            return data with { Creators = [.. data.Creators, creator] };
        }, cancellationToken).ConfigureAwait(false);
        changed();
        return result;
    }

    public async Task<UserData> RemoveAsync(Guid user, string channelId, CancellationToken cancellationToken)
    {
        DebugLog.Write("creator", $"{DebugLog.User(user)} no longer follows {channelId}");
        var result = await users.UpdateAsync(user,
            data => data with { Creators = data.Creators.Where(c => c.ChannelId != channelId).ToList() }, cancellationToken).ConfigureAwait(false);
        changed();
        return result;
    }

    // ── Google ──────────────────────────────────────────────────────────────

    private GoogleApp App() => app() ?? throw new Refusal(409, "Google sign-in is not set up: ask your administrator");

    public async Task<SignInStarted> StartSignInAsync(Guid user, CancellationToken cancellationToken)
    {
        var code = await google.StartAsync(App(), cancellationToken).ConfigureAwait(false);
        var now = Now;
        _signIns[user] = new Pending(code, now + code.Lifetime, now + code.Interval, code.Interval);
        return new SignInStarted(code.UserCode, code.VerificationUrl, (int)code.Lifetime.TotalSeconds, (int)code.Interval.TotalSeconds);
    }

    /// <summary>Asks Google how this user's sign-in stands, no more often than Google asked for.</summary>
    public async Task<PollState> PollSignInAsync(Guid user, CancellationToken cancellationToken)
    {
        var gate = _polling.GetOrAdd(user, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_signIns.TryGetValue(user, out var pending) || pending.Expires <= Now)
            {
                _signIns.TryRemove(user, out _);
                // a second tab, or a repeat of the poll that finished it
                return users.Get(user).Google is not null ? PollState.Connected : PollState.Expired;
            }

            if (Now < pending.NextPoll) return PollState.Pending;
            var application = App();
            var poll = await google.PollAsync(application, pending.Code.Secret, cancellationToken).ConfigureAwait(false);
            if (poll.State is PollState.Pending or PollState.SlowDown)
            {
                var interval = poll.State == PollState.SlowDown ? pending.Interval + TimeSpan.FromSeconds(5) : pending.Interval;
                // only the sign-in still wanted is put back
                _signIns.TryUpdate(user, pending with { NextPoll = Now + interval, Interval = interval }, pending);
                return PollState.Pending;
            }

            if (!_signIns.TryRemove(new KeyValuePair<Guid, Pending>(user, pending))) return PollState.Pending;   // replaced meanwhile
            DebugLog.Write("google", $"{DebugLog.User(user)}'s sign-in: {poll.State}");
            if (poll.State != PollState.Connected) return poll.State;
            // kept before anything else is asked: if the list cannot be read, the person need not sign in again
            await users.UpdateAsync(user,
                data => data with { Google = new GoogleLink(poll.RefreshToken!, null, [], Now, Now) }, cancellationToken).ConfigureAwait(false);
            try
            {
                await ReadAccountAsync(user, poll.AccessToken!, cancellationToken).ConfigureAwait(false);
            }
            catch (GoogleError error)
            {
                throw new GoogleError(error.Message + " (You are signed in: press \"Refresh subscriptions\" once this is sorted out.)");
            }

            return PollState.Connected;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<UserData> RefreshSubscriptionsAsync(Guid user, CancellationToken cancellationToken)
    {
        var link = users.Get(user).Google ?? throw new Refusal(409, "connect Google first");
        var token = await google.AccessTokenAsync(App(), link.RefreshToken, cancellationToken).ConfigureAwait(false);
        return await ReadAccountAsync(user, token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores what the signed-in account subscribes to, and its name.</summary>
    private async Task<UserData> ReadAccountAsync(Guid user, string accessToken, CancellationToken cancellationToken)
    {
        var subscriptions = await google.SubscriptionsAsync(accessToken, cancellationToken).ConfigureAwait(false);
        DebugLog.Write("google", $"{DebugLog.User(user)}: {subscriptions.Count} subscription(s) listed");
        var name = await google.OwnChannelAsync(accessToken, cancellationToken).ConfigureAwait(false);
        return await users.UpdateAsync(user, data => data.Google is not { } current ? data
            : data with { Google = current with { AccountName = name ?? current.AccountName, Subscriptions = subscriptions, RefreshedAt = Now } },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Follow exactly these from the subscriptions; creators added by address stay as they are.</summary>
    public async Task<UserData> FollowSubscriptionsAsync(Guid user, IReadOnlyList<string> channelIds, CancellationToken cancellationToken)
    {
        var result = await users.UpdateAsync(user, data =>
        {
            var link = data.Google ?? throw new Refusal(409, "connect Google first");
            var known = link.Subscriptions.ToDictionary(s => s.ChannelId);
            var wanted = channelIds.Distinct().ToHashSet();
            // chosen earlier and unsubscribed since: still choosable
            var kept = data.Creators.Where(c => !c.FromGoogle || wanted.Contains(c.ChannelId)).ToList();
            var added = new List<Creator>();
            foreach (var id in wanted.Where(id => kept.All(c => c.ChannelId != id)))
            {
                var subscription = known.GetValueOrDefault(id) ?? throw new Refusal(422, $"'{id}' is not among your subscriptions");
                added.Add(new Creator(id, subscription.Title, subscription.Thumbnail, FromGoogle: true));
            }

            if (kept.Count + added.Count > limit()) throw TooMany(kept.Count + added.Count);
            return data with { Creators = [.. kept, .. added] };
        }, cancellationToken).ConfigureAwait(false);
        changed();
        return result;
    }

    public async Task<UserData> DisconnectAsync(Guid user, CancellationToken cancellationToken)
    {
        _signIns.TryRemove(user, out _);
        DebugLog.Write("google", $"disconnecting {DebugLog.User(user)}");
        var link = users.Get(user).Google;
        var result = await users.UpdateAsync(user,
            data => data with { Creators = data.Creators.Where(c => !c.FromGoogle).ToList(), Google = null }, cancellationToken).ConfigureAwait(false);
        if (link is not null) await google.RevokeAsync(link.RefreshToken, cancellationToken).ConfigureAwait(false);
        changed();
        return result;
    }

    /// <summary>How a creator's feed stands, for the settings page.</summary>
    public string Status(string channelId) => feeds.Peek(channelId) switch
    {
        null => "Not read yet",
        { Complete: false, Error: { } error } => error,
        { } feed when feed.Live.Any() => $"Live now · {feed.Recordings.Count()} videos",
        { } feed => $"{feed.Recordings.Count()} videos",
    };
}
