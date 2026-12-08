using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// The video behind one of our items, while its owner still has its creator (followed, or for everyone), has it among search results, or has it
/// in their history.
/// </summary>
public sealed class VideoCatalog(UserStore users, CreatorFeeds feeds, SearchStore searches, HistoryStore? history = null)
{
    public Video? Find(ItemId item) => item.Kind switch
    {
        ItemKind.SearchResult or ItemKind.FoundResult => searches.Get(item.Owner).Find(item.Key) ?? Remembered(item),
        ItemKind.Recording => Followed(item) ?? Remembered(item),
        ItemKind.Live => Followed(item),
        _ => null,
    };

    private Video? Followed(ItemId item) => users.Followed(item.Owner)
        .Select(c => feeds.Peek(c.ChannelId)?.Find(item.Key)).FirstOrDefault(v => v is not null);

    // as it was when watched or downloaded: only a recording can still be played from that
    private Video? Remembered(ItemId item) => history?.Get(item.Owner).Find(item.Key) is { IsRecording: true } video ? video : null;
}
