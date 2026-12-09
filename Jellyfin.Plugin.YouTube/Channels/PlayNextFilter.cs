using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// "Allow play next". Players go on to a next video only from an episode of a series, so that is what they are told one
/// of our recordings is: when an app asks about the video itself, it is an episode whose series is the folder it is
/// played from, and the series' episodes are that folder's videos from this one on. In a creator's or search folder the
/// next is the next older release; in a playlist, the next in the playlist.
/// <para>
/// Nothing Jellyfin stores changes (an item's id comes from its type: other types would be other items, without their
/// watch positions), and folder listings are answered as before.
/// </para>
/// </summary>
public sealed class PlayNextFilter(
    ILibraryManager library, IUserManager users, IDtoService dtos, PlayNext playNext, FolderViews views, History history,
    ISearchShelf shelf, SearchStore searches) : IAsyncActionFilter
{
    private static bool Enabled => Plugin.Instance?.Configuration.AllowPlayNext == true;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!Enabled || context.ActionDescriptor is not ControllerActionDescriptor action)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var arguments = context.ActionArguments;
        var principal = context.HttpContext.User;
        var asking = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var signedIn) && signedIn != Guid.Empty
            ? signedIn
            : arguments.TryGetValue("userId", out var named) && named is Guid other ? other : Guid.Empty;
        var device = principal.FindFirst("Jellyfin-DeviceId")?.Value ?? string.Empty;

        if (action is { ControllerName: "TvShows", ActionName: "GetEpisodes" }
            && arguments.TryGetValue("seriesId", out var series) && series is Guid seriesId && Folder(seriesId, asking) is var (folder, item, user))
        {
            context.Result = new ObjectResult(await EpisodesAsync(folder, item, user, arguments, context.HttpContext.RequestAborted).ConfigureAwait(false));
            return;
        }

        var items = action is { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" };
        var parent = items ? "parentId" : action is { ControllerName: "Channels", ActionName: "GetChannelItems" } ? "folderId" : null;
        // noted before other filters turn the request for a search's folder into one for its items
        if (parent is not null && arguments.TryGetValue(parent, out var listed) && listed is Guid listedId && Folder(listedId, asking) is var (opened, _, _))
            playNext.Listed(device, opened);

        var done = await next().ConfigureAwait(false);

        // only where an app asks about videos by themselves: an item's page, and the items it is about to play
        var about = action is { ControllerName: "UserLibrary", ActionName: "GetItem" or "GetItemLegacy" }
            || (items && context.HttpContext.Request.Query.ContainsKey("ids"));
        if (about && asking != Guid.Empty && done.Result is ObjectResult { Value: { } value }) Present(FolderTypeFilter.Dtos(value), asking, device);
    }

    /// <summary>The user's own creator or search folder behind an item; null for everything else.</summary>
    private (ItemId Folder, BaseItem Item, User User)? Folder(Guid id, Guid asking)
        => library.GetItemById(id) is { } item && ItemId.Parse(item.ExternalId) is { } folder && PlayNext.Orders(folder)
            && folder.Owner == asking && users.GetUserById(asking) is { } user && item.IsVisibleStandalone(user)
            ? (folder, item, user)
            : null;

    private void Present(IEnumerable<BaseItemDto> answered, Guid asking, string device)
    {
        IReadOnlyDictionary<string, ItemId>? homes = null;
        var folders = new Dictionary<ItemId, Guid?>();
        foreach (var dto in answered.Where(d => d.Type == BaseItemKind.Video))
        {
            if (library.GetItemById(dto.Id) is not { } item || ItemId.Parse(item.ExternalId) is not { } video
                || !PlayNext.Follows(video) || video.Owner != asking) continue;
            if (playNext.FolderOf(asking, device, video.Key, homes ??= history.Homes(asking)) is not { } folder) continue;
            if (!folders.TryGetValue(folder, out var series)) folders[folder] = series = shelf.FolderId(folder);
            if (series is not { } id) continue;
            Episode(dto, item, id);
        }
    }

    // the name shown over the video's title: its channel's
    private void Episode(BaseItemDto dto, BaseItem item, Guid series)
    {
        dto.Type = BaseItemKind.Episode;
        dto.SeriesId = series;
        dto.SeriesName = item.Studios.FirstOrDefault() ?? library.GetItemById(series)?.Name;
    }

    private async Task<QueryResult<BaseItemDto>> EpisodesAsync(
        ItemId folder, BaseItem folderItem, User user, IDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var ordered = await OrderedAsync(folder, folderItem, user, cancellationToken).ConfigureAwait(false);
        var startItem = arguments.TryGetValue("startItemId", out var from) ? from as Guid? : null;
        // the same video may be listed by another of the user's items for it: the one being played stands in
        if (startItem is { } playing && ordered.All(i => i.Id != playing) && library.GetItemById(playing) is { } asked
            && ItemId.Parse(asked.ExternalId) is { IsVideo: true } id && id.Owner == folder.Owner)
        {
            ordered = ordered.Select(i => ItemId.Parse(i.ExternalId)?.Key == id.Key ? asked : i).ToList();
        }

        var wanted = PlayNext.From(
            ordered, startItem is { } start ? i => i.Id == start : null,
            arguments.TryGetValue("startIndex", out var skip) ? skip as int? : null,
            arguments.TryGetValue("limit", out var most) ? most as int? : null);
        var options = new DtoOptions { Fields = arguments.TryGetValue("fields", out var fields) && fields is ItemFields[] named ? named : [] };
        var answer = dtos.GetBaseItemDtos(wanted, options, user);
        for (var i = 0; i < answer.Count; i++) Episode(answer[i], wanted[i], folderItem.Id);
        DebugLog.Write("play", $"play next: {answer.Count} of {ordered.Count} video(s) of '{folderItem.Name}' for {DebugLog.User(folder.Owner)}");
        return new QueryResult<BaseItemDto>(0, ordered.Count, answer);
    }

    /// <summary>The folder's recordings: a playlist's in its own order, else the latest release first.</summary>
    private async Task<IReadOnlyList<BaseItem>> OrderedAsync(ItemId folder, BaseItem folderItem, User user, CancellationToken cancellationToken)
    {
        var query = new InternalItemsQuery(user)
        {
            OrderBy = SortDefaults.SortBy.Zip(SortDefaults.SortOrders).ToArray(),
        };
        IReadOnlyList<Guid>? ids = null;
        var playlist = false;
        if (folder.Kind == ItemKind.SearchTerm)
        {
            // a search shows items Jellyfin mostly keeps in other folders
            ids = await views.ItemsAsync(folder, cancellationToken).ConfigureAwait(false);
            if (ids.Count == 0) return [];
            query.ItemIds = [.. ids];
            playlist = searches.Get(folder.Owner).Of(folder.Key)?.IsPlaylist == true;
        }
        else
        {
            query.ParentId = folderItem.Id;
        }

        var found = library.GetItemList(query);
        var ordered = playlist ? FolderFilter.InOrder(found, i => i.Id, ids!, null, null) : found;
        return ordered.Where(i => ItemId.Parse(i.ExternalId) is { } id && PlayNext.Follows(id)).ToList();
    }
}
