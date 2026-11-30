using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>The video behind one of our items, while its owner still follows its creator or has it among search results.</summary>
public sealed class VideoCatalog(UserStore users, CreatorFeeds feeds, SearchStore searches)
{
    public Video? Find(ItemId item) => item.Kind switch
    {
        ItemKind.SearchResult or ItemKind.FoundResult => searches.Get(item.Owner).Find(item.Key),
        ItemKind.Recording or ItemKind.Live => users.Get(item.Owner).Creators
            .Select(c => feeds.Peek(c.ChannelId)?.Find(item.Key)).FirstOrDefault(v => v is not null),
        _ => null,
    };
}
