using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// What Jellyfin already has in the channel, listed again as it is. Used while a user's file, or the secret, is damaged:
/// Jellyfin deletes whatever a listing leaves out, and an error would also break the channel's "Latest" list for
/// everybody.
/// </summary>
public interface IKeptItems
{
    /// <summary>The folders a user has now; everybody's when <paramref name="user"/> is empty.</summary>
    IReadOnlyList<ChannelItemInfo> Folders(Guid user);

    /// <summary>What is in one folder now, named by its external id.</summary>
    IReadOnlyList<ChannelItemInfo> Inside(string folder);
}

public sealed class LibraryKeptItems(IServiceProvider services) : IKeptItems
{
    // asked for late: the channel is made before the library is ready
    private ILibraryManager Library => services.GetRequiredService<ILibraryManager>();

    private Guid Channel => Library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));

    private IEnumerable<BaseItem> Under(Guid parent) => Library.GetItemList(new InternalItemsQuery { ChannelIds = [Channel], ParentId = parent });

    public IReadOnlyList<ChannelItemInfo> Folders(Guid user)
        => Under(Channel).Where(i => i is Folder && ItemId.Parse(i.ExternalId) is { IsVideo: false } id && (user == Guid.Empty || id.Owner == user))
            .Select(Again).ToList();

    // videos, and the folders of searches inside "Recent searches"
    public IReadOnlyList<ChannelItemInfo> Inside(string folder)
        => Library.GetItemList(new InternalItemsQuery { ChannelIds = [Channel] }).FirstOrDefault(i => i.ExternalId == folder) is { } found
            ? Under(found.Id).Where(i => ItemId.Parse(i.ExternalId) is not null).Select(Again).ToList()
            : [];

    // for an item it already has, Jellyfin takes little from the listing: what it does take is given back unchanged
    private static ChannelItemInfo Again(BaseItem item) => new()
    {
        Id = item.ExternalId,
        Name = item.Name,
        Type = item is Folder ? ChannelItemType.Folder : ChannelItemType.Media,
        FolderType = ChannelFolderType.Container,
        MediaType = ChannelMediaType.Video,
        ContentType = ChannelMediaContentType.Clip,
        IsLiveStream = item.Tags.Contains("livestream", StringComparer.OrdinalIgnoreCase),
        RunTimeTicks = item.RunTimeTicks,
        Tags = [.. item.Tags],
        ProviderIds = new Dictionary<string, string>(item.ProviderIds),
    };
}
