using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Account;

/// <summary>Following the creator of a video, from the video's page.</summary>
public sealed class ChannelFollowing(UserStore users, CreatorFeeds feeds, MyLibrary mine, IYtDlp ytdlp)
{
    /// <summary>
    /// Whether the user has the creator of this video (followed, or for everyone): by its channel's id, else by such a creator having the
    /// video, else by name (a search of an earlier version kept no ids).
    /// </summary>
    public bool Follows(Guid user, Video video)
        => users.Followed(user).Any(c => video.ChannelId is { } id
            ? c.ChannelId == id
            : feeds.Peek(c.ChannelId)?.Find(video.Id) is not null || string.Equals(c.Title, video.Channel, StringComparison.Ordinal));

    /// <summary>Follows the video's creator, asking YouTube which channel that is if it is not known.</summary>
    public async Task FollowAsync(Guid user, Video video, CancellationToken cancellationToken)
    {
        if (Follows(user, video)) return;
        var channel = video.ChannelId;
        if (channel is null)
        {
            try
            {
                channel = (await ytdlp.VideoAsync(video.Id, cancellationToken).ConfigureAwait(false))?.ChannelId;
            }
            catch (ToolError error)
            {
                throw new Refusal(502, error.Message);
            }
        }

        if (channel is null) throw new Refusal(404, "YouTube did not say whose video this is");
        await mine.AddAsync(user, YoutubeAddress.ChannelById(channel), cancellationToken).ConfigureAwait(false);
    }
}
