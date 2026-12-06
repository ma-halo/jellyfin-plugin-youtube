using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>Our folders in Jellyfin's database. Items are only ever made by Jellyfin, from the channel's listing of a folder.</summary>
public interface IFolderShelf
{
    /// <summary>The items the user already has for any of these videos.</summary>
    IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds);

    /// <summary>The videos whose items Jellyfin keeps in this folder now.</summary>
    IReadOnlyList<string> Inside(ItemId folder);

    /// <summary>Has Jellyfin make the items of one folder match what the channel lists for it.</summary>
    Task ListAsync(ItemId folder, CancellationToken cancellationToken);

    /// <summary>Makes new items show one by one: see <c>JellyfinSearchShelf</c>.</summary>
    Task CompleteAsync(IReadOnlyCollection<Guid> items, CancellationToken cancellationToken);
}

/// <summary>
/// What "All videos", "Recently watched", "Downloaded" and a search's folder show: the user's items for those videos, wherever Jellyfin
/// keeps them, so that a video has one watch position everywhere.
/// </summary>
public sealed class FolderViews(History history, IFolderShelf shelf)
{
    /// <summary>
    /// Has the folder list the videos no other folder does. A video that another folder lists again is handed over
    /// first, so that its item moves there instead of being deleted.
    /// </summary>
    public async Task RefreshAsync(ItemId folder, CancellationToken cancellationToken)
    {
        await ListHomesAsync(folder.Owner, shelf.Inside(folder), cancellationToken).ConfigureAwait(false);
        await shelf.ListAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Guid>> ItemsAsync(ItemId folder, CancellationToken cancellationToken)
    {
        await RefreshAsync(folder, cancellationToken).ConfigureAwait(false);
        var videos = history.Videos(folder.Owner, folder.Key);
        if (videos.Count == 0) return [];
        IReadOnlyCollection<string> ids = [.. videos.Select(k => k.Video.Id)];
        var items = shelf.Items(folder.Owner, ids);

        // a creator's or search folder nobody has opened has no items yet
        if (await ListHomesAsync(folder.Owner, ids.Except(items.Select(i => i.VideoId)), cancellationToken).ConfigureAwait(false))
            items = shelf.Items(folder.Owner, ids);

        var chosen = Pick(videos, items);
        await shelf.CompleteAsync(chosen, cancellationToken).ConfigureAwait(false);
        return chosen;
    }

    /// <summary>Lists the creator and search folders that have any of these videos; true when there was one.</summary>
    private async Task<bool> ListHomesAsync(Guid user, IEnumerable<string> videoIds, CancellationToken cancellationToken)
    {
        var homes = history.Homes(user);
        var wanted = videoIds.Select(id => homes.GetValueOrDefault(id)).OfType<ItemId>().Distinct().ToList();
        foreach (var home in wanted)
        {
            try
            {
                await shelf.ListAsync(home, cancellationToken).ConfigureAwait(false);
            }
            catch (ToolError error)
            {
                // a creator who cannot be read just now: the rest is still shown
                DebugLog.Write("items", $"{home.Kind} {home.Key} of {DebugLog.User(user)} could not be listed: {error.Message}");
            }
        }

        return wanted.Count > 0;
    }

    /// <summary>One item for each video: the one it was watched or downloaded with, else a creator's before a search's.</summary>
    public static IReadOnlyList<Guid> Pick(IReadOnlyList<Kept> videos, IReadOnlyList<ShelfItem> items)
    {
        var of = items.ToLookup(i => i.VideoId, StringComparer.Ordinal);
        return videos
            .Select(k => of[k.Video.Id].OrderBy(i => i.Kind == k.Kind ? -1 : (int)i.Kind).FirstOrDefault())
            .OfType<ShelfItem>().Select(i => i.ItemId).Distinct().ToList();
    }
}
