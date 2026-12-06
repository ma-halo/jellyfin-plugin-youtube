using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;

namespace Jellyfin.Plugin.YouTube.Search;

/// <summary>
/// Our folders in Jellyfin's database. Items are only ever made by Jellyfin itself, from the channel's listing of a
/// folder; this asks for those listings.
/// </summary>
public sealed class JellyfinSearchShelf(
    IChannelManager channels, ILibraryManager library, IUserManager users, IUserDataManager userData, ItemSalt salt, SearchStore searches,
    SortDefaults sorting)
    : ISearchShelf, IFolderShelf
{
    private Guid ChannelId => library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));

    public async Task<bool> OpenToAsync(Guid user)
    {
        // this also creates the channel's own item if nobody has opened Channels yet
        var theirs = await channels.GetChannelsInternalAsync(new ChannelQuery { UserId = user }).ConfigureAwait(false);
        var ours = ChannelId;
        return theirs.Items.Any(c => c.Id == ours);
    }

    public IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds)
        => videoIds.Count == 0
            ? []
            : [.. Owned(user, new InternalItemsQuery
                {
                    ChannelIds = [ChannelId],
                    HasAnyProviderIds = new Dictionary<string, string[]> { [YouTubeChannel.ProviderId] = [.. videoIds] },
                })
                .Select(x => new ShelfItem(x.Item.Id, x.Id.Kind, x.Id.Key))];

    public IReadOnlySet<string> Started(Guid user)
    {
        if (users.GetUserById(user) is not { } account) return new HashSet<string>();
        return Owned(user, new InternalItemsQuery { ChannelIds = [ChannelId] })
            .Where(x => x.Id.Kind is ItemKind.FoundResult or ItemKind.SearchResult
                && userData.GetUserData(account, x.Item) is { } data && (data.PlaybackPositionTicks > 0 || data.IsFavorite))
            .Select(x => x.Id.Key)
            .ToHashSet();
    }

    public (IReadOnlySet<string> Videos, IReadOnlySet<string> Folders) Favourites(Guid user)
    {
        var videos = new HashSet<string>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        if (!salt.Known || users.GetUserById(user) is not { } account) return (videos, folders);
        var mine = salt.For(user);
        foreach (var item in library.GetItemList(new InternalItemsQuery { ChannelIds = [ChannelId] }))
        {
            if (ItemId.Parse(item.ExternalId) is not { } id || id.Owner != user || item.ExternalId != id.External(mine)
                || userData.GetUserData(account, item)?.IsFavorite != true)
            {
                continue;
            }

            if (id.IsVideo) videos.Add(id.Key);
            else if (id.Kind == ItemKind.SearchTerm) folders.Add(id.Key);
        }

        return (videos, folders);
    }

    public async Task ListAsync(ItemId id, CancellationToken cancellationToken)
    {
        var external = id.External(salt.For(id.Owner));
        var folder = Child(external);
        if (folder is null)
        {
            // made by listing what it lies in
            if (id.Kind == ItemKind.SearchTerm) await ListAsync(new ItemId(ItemKind.SearchFolder, id.Owner, ItemId.RecentKey), cancellationToken).ConfigureAwait(false);
            else await ListRootAsync(cancellationToken).ConfigureAwait(false);
            folder = Child(external);
        }

        if (folder is null)
        {
            DebugLog.Write("items", $"{DebugLog.User(id.Owner)}'s {id.Kind} '{id.Key}' is not in the channel: nothing to list");
            return;
        }

        var listed = await channels.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = [ChannelId], Parent = folder }, new Progress<double>(), cancellationToken).ConfigureAwait(false);
        var fresh = await KeyAsync(listed.Items, cancellationToken).ConfigureAwait(false);
        if (id.Kind == ItemKind.SearchFolder) await DateAsync(id.Owner, listed.Items, cancellationToken).ConfigureAwait(false);
        DebugLog.Write("items", $"listed {DebugLog.User(id.Owner)}'s {id.Kind} '{id.Key}': {listed.Items.Count} item(s), {fresh} new");
    }

    // dated when last searched, so that "Recent searches" shows the latest first, as every folder of ours sorts by date
    private async Task DateAsync(Guid user, IReadOnlyList<BaseItem> folders, CancellationToken cancellationToken)
    {
        var data = searches.Get(user);
        var playlists = folders.Where(f => ItemId.Parse(f.ExternalId) is { Kind: ItemKind.SearchTerm } t && data.Of(t.Key)?.IsPlaylist == true)
            .Select(f => f.Id).ToHashSet();
        sorting.Offer(user, folders.Select(f => f.Id).ToList(), playlists);
        foreach (var item in folders)
        {
            if (ItemId.Parse(item.ExternalId) is not { Kind: ItemKind.SearchTerm } id || data.Of(id.Key) is not { } search) continue;
            var at = search.At.UtcDateTime;
            if (item.PremiereDate is { } now && Math.Abs((now - at).TotalSeconds) < 1) continue;
            item.PremiereDate = at;
            item.ProductionYear = at.Year;
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
    }

    public Guid? FolderId(ItemId folder) => salt.Known ? Child(folder.External(salt.For(folder.Owner)))?.Id : null;

    public IReadOnlyList<string> Inside(ItemId folder)
        => salt.Known && Child(folder.External(salt.For(folder.Owner))) is { } found
            ? [.. library.GetItemList(new InternalItemsQuery { ChannelIds = [ChannelId], ParentId = found.Id })
                .Select(i => ItemId.Parse(i.ExternalId)).OfType<ItemId>().Where(i => i.IsVideo).Select(i => i.Key)]
            : [];

    public Task CompleteAsync(IReadOnlyCollection<Guid> items, CancellationToken cancellationToken)
        => KeyAsync(items.Select(library.GetItemById).OfType<BaseItem>(), cancellationToken);

    // A new item gets this when Jellyfin first refreshes it, some time later. Until then a user's query groups all
    // items without it into one, so only the first would show.
    private static async Task<int> KeyAsync(IEnumerable<BaseItem> items, CancellationToken cancellationToken)
    {
        var fresh = items.Where(i => string.IsNullOrEmpty(i.PresentationUniqueKey)).ToList();
        foreach (var item in fresh)
        {
            item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
            if (string.IsNullOrEmpty(item.Tagline)) item.Tagline = item.Studios.FirstOrDefault();
            await item.UpdateToRepositoryAsync(ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
        }

        return fresh.Count;
    }

    public async Task ListRootAsync(CancellationToken cancellationToken)
    {
        if (library.GetItemById(ChannelId) is null) return;   // never opened: there is nothing in it
        // asked for without a user: the answer then holds everybody's folders, so none of those are removed
        await channels.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = [ChannelId] }, new Progress<double>(), cancellationToken).ConfigureAwait(false);
    }

    // anywhere in the channel: the folders of searches lie in "Recent searches"
    private Folder? Child(string external)
        => library.GetItemList(new InternalItemsQuery { ChannelIds = [ChannelId], IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Folder] })
            .OfType<Folder>().FirstOrDefault(f => f.ExternalId == external);

    /// <summary>Of the items asked for, those that are this user's videos.</summary>
    private IEnumerable<(BaseItem Item, ItemId Id)> Owned(Guid user, InternalItemsQuery query)
    {
        if (!salt.Known) yield break;
        var mine = salt.For(user);
        foreach (var item in library.GetItemList(query))
        {
            if (ItemId.Parse(item.ExternalId) is { IsVideo: true } id && id.Owner == user && item.ExternalId == id.External(mine))
                yield return (item, id);
        }
    }
}
