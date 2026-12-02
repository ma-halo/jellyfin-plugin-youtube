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

/// <summary>What one user can do with their own list: follow creators by address.</summary>
public sealed class MyLibrary(UserStore users, CreatorFeeds feeds, IYtDlp ytdlp, Func<int> limit, Action changed)
{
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
        var creator = new Creator(id, listing.Title ?? id, listing.Avatar);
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

    /// <summary>How a creator's feed stands, for the settings page.</summary>
    public string Status(string channelId) => feeds.Peek(channelId) switch
    {
        null => "Not read yet",
        { Complete: false, Error: { } error } => error,
        { } feed when feed.Live.Any() => $"Live now · {feed.Recordings.Count()} videos",
        { } feed => $"{feed.Recordings.Count()} videos",
    };
}
