using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Account;

/// <summary>A refusal in words fit to show the user.</summary>
public sealed class Refusal(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Following creators by address: a user's own list, and the administrator's channels for everyone.</summary>
public sealed class MyLibrary(UserStore users, CreatorFeeds feeds, IYtDlp ytdlp, Func<int> limit, Action changed, Func<bool>? live = null)
{
    public int Limit => limit();

    public UserData Get(Guid user) => users.Get(user);

    private Refusal TooMany(int wanted) => new(409, $"at most {limit()} creators per user: this would make {wanted}");

    private static string Page(string? address) => YoutubeAddress.Creator(address)
        ?? throw new Refusal(422, "that is not a creator's page: paste something like @NASA or https://www.youtube.com/@NASA");

    public async Task<UserData> AddAsync(Guid user, string? address, CancellationToken cancellationToken)
    {
        var url = Page(address);
        if (users.Get(user).Creators.Count >= limit()) throw TooMany(users.Get(user).Creators.Count + 1);
        var creator = await LookUpAsync(url, cancellationToken).ConfigureAwait(false);
        var id = creator.ChannelId;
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

    /// <summary>Gives a channel to everyone. It does not count towards anybody's limit.</summary>
    public async Task<GlobalCreator> AddForEveryoneAsync(string? address, CancellationToken cancellationToken)
    {
        var url = Page(address);
        var found = await LookUpAsync(url, cancellationToken).ConfigureAwait(false);
        var added = new GlobalCreator(found.ChannelId, found.Title, found.Thumbnail);
        users.Global.Update(list => list.Any(c => c.ChannelId == added.ChannelId)
            ? throw new Refusal(409, $"{added.Title} is in the list already")
            : [.. list, added]);
        DebugLog.Write("admin", $"{added.Title} ({added.ChannelId}) is now a channel for everyone, added as {url}");
        changed();
        return added;
    }

    /// <summary>Hides a channel for everyone without taking it off the list, or shows it again.</summary>
    public void DisableForEveryone(string channelId, bool disabled)
    {
        users.Global.Update(list => list.Any(c => c.ChannelId == channelId)
            ? list.Select(c => c.ChannelId == channelId ? c with { Disabled = disabled } : c).ToList()
            : throw new Refusal(404, "that channel is not in the list"));
        DebugLog.Write("admin", $"the channel for everyone {channelId} is {(disabled ? "disabled" : "enabled")}");
        changed();
    }

    /// <summary>The most newest videos that can be asked for: no folder lists more.</summary>
    public const int MostDownloaded = 200;

    /// <summary>How many of a channel's newest videos are downloaded; null: as the server's setting says.</summary>
    public void DownloadForEveryone(string channelId, int? count)
    {
        if (count is < 0 or > MostDownloaded) throw new Refusal(422, $"give a number from 0 to {MostDownloaded}, or none for the default");
        users.Global.Update(list => list.Any(c => c.ChannelId == channelId)
            ? list.Select(c => c.ChannelId == channelId ? c with { Download = count } : c).ToList()
            : throw new Refusal(404, "that channel is not in the list"));
        DebugLog.Write("admin", $"the channel for everyone {channelId} downloads {(count is { } n ? $"its newest {n}" : "as the server's setting says")}");
        changed();
    }

    public void RemoveForEveryone(string channelId)
    {
        users.Global.Update(list => list.Where(c => c.ChannelId != channelId).ToList());
        DebugLog.Write("admin", $"{channelId} is no longer a channel for everyone");
        changed();
    }

    /// <summary>The channel an address names, asked of YouTube.</summary>
    private async Task<Creator> LookUpAsync(string url, CancellationToken cancellationToken)
    {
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
        return new Creator(id, listing.Title ?? id, listing.Avatar);
    }

    /// <summary>How many channels a search for them shows.</summary>
    public const int ChannelsShown = 15;

    /// <summary>
    /// What was typed into the search for channels. A handle ("@name") that names a channel follows it: <c>Added</c>.
    /// So does a channel's address or id. Words, and a handle that names no channel, are searched for (without the "@")
    /// if the user may search.
    /// </summary>
    public async Task<(string? Added, IReadOnlyList<ChannelHit> Channels)> FindAsync(
        Guid user, string? typed, bool maySearch, CancellationToken cancellationToken)
    {
        var text = (typed ?? string.Empty).Trim();
        if (YoutubeAddress.IsLinkLike(text) || YoutubeAddress.IsChannelId(text))
        {
            // an address says which channel is meant: what is wrong with it is said, not searched for
            var held = users.Get(user).Creators.Select(c => c.ChannelId).ToHashSet();
            var followed = await AddAsync(user, text, cancellationToken).ConfigureAwait(false);
            return (followed.Creators.FirstOrDefault(c => !held.Contains(c.ChannelId))?.Title ?? "that channel", []);
        }

        if (text.StartsWith('@'))
        {
            if (!text.Any(char.IsWhiteSpace) && YoutubeAddress.Creator(text) is not null)
            {
                var before = users.Get(user).Creators.Select(c => c.ChannelId).ToHashSet();
                try
                {
                    var after = await AddAsync(user, text, cancellationToken).ConfigureAwait(false);
                    // followed already: said by name all the same
                    var added = after.Creators.FirstOrDefault(c => !before.Contains(c.ChannelId))?.Title;
                    return (added ?? text, []);
                }
                catch (Refusal refusal) when (refusal.Status == 422 && NotThere(refusal.Message))
                {
                    DebugLog.Write("creator", $"there is no channel {text}: searching for it instead");
                }
            }

            text = text.TrimStart('@');
        }

        if (!maySearch) throw new Refusal(403, "search is switched off for you: follow a channel by its @name");
        var query = SearchTerms.Clean(text) ?? throw new Refusal(422, $"search for {SearchTerms.MinLength} to {SearchTerms.MaxLength} characters");
        try
        {
            var found = await ytdlp.SearchChannelsAsync(query, ChannelsShown, cancellationToken).ConfigureAwait(false);
            return (null, found.Take(ChannelsShown).ToList());
        }
        catch (ToolError error)
        {
            throw new Refusal(502, error.Message);
        }
    }

    // as opposed to YouTube not answering, a bot check or a bad proxy, which say nothing about the name
    private static bool NotThere(string message)
        => message.Contains("HTTP Error 404", StringComparison.OrdinalIgnoreCase)
           || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
           || message.Contains("no channel was found", StringComparison.OrdinalIgnoreCase);

    public async Task<UserData> RemoveAsync(Guid user, string channelId, CancellationToken cancellationToken)
    {
        DebugLog.Write("creator", $"{DebugLog.User(user)} no longer follows {channelId}");
        var result = await users.UpdateAsync(user,
            data => data with { Creators = data.Creators.Where(c => c.ChannelId != channelId).ToList() }, cancellationToken).ConfigureAwait(false);
        changed();
        return result;
    }

    /// <summary>How a creator's feed stands, for the settings page.</summary>
    public string Status(string channelId) => feeds.Peek(channelId) switch
    {
        null => "Not read yet",
        { Complete: false, Error: { } error } => error,
        { } feed when live?.Invoke() != false && feed.Live.Any() => $"Live now · {feed.Recordings.Count()} videos",
        { } feed => $"{feed.Recordings.Count()} videos",
    };
}
