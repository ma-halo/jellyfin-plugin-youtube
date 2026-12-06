using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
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
/// Changes how Jellyfin answers an app that lists one of the user's own folders: the latest release comes first (see
/// <see cref="SortDefaults"/>), and "All videos", "Recently watched", "Downloaded" and a search's folder are answered with
/// the items of their videos, most of which Jellyfin keeps in other folders.
/// </summary>
public sealed class FolderFilter(
    ILibraryManager library, IUserManager users, IDtoService dtos, FolderViews views, SortDefaults sorting, SearchStore searches)
    : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var (answered, after) = await AnsweredAsync(context).ConfigureAwait(false);
        if (answered) return;
        var done = await next().ConfigureAwait(false);
        after?.Invoke(done);
    }

    /// <summary>The page asked for, of items put in the order of <paramref name="ids"/>.</summary>
    public static IReadOnlyList<T> InOrder<T>(IEnumerable<T> items, Func<T, Guid> id, IReadOnlyList<Guid> ids, int? start, int? limit)
    {
        var place = ids.Select((value, index) => (value, index)).ToDictionary(x => x.value, x => x.index);
        var ordered = items.OrderBy(i => place.GetValueOrDefault(id(i), int.MaxValue)).Skip(start ?? 0);
        return (limit is > 0 ? ordered.Take(limit.Value) : ordered).ToList();
    }

    /// <summary>
    /// Adjusts the request. <c>Answered</c> when it has been answered here; <c>After</c> is what to do with Jellyfin's
    /// answer.
    /// </summary>
    private async Task<(bool Answered, Action<ActionExecutedContext>? After)> AnsweredAsync(ActionExecutingContext context)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action) return default;
        var channelRoute = action is { ControllerName: "Channels", ActionName: "GetChannelItems" };
        if (!channelRoute && action is not { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" }) return default;

        var arguments = context.ActionArguments;
        var parent = channelRoute ? "folderId" : "parentId";
        if (arguments.TryGetValue(parent, out var value) is false || value is not Guid id || library.GetItemById(id) is not { } item
            || ItemId.Parse(item.ExternalId) is not { IsVideo: false } folder)
        {
            return default;
        }

        // only the owner's own requests: anybody else's go on as they are, for Jellyfin to judge
        var principal = context.HttpContext.User;
        var asking = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var signedIn) && signedIn != Guid.Empty
            ? signedIn
            : arguments.TryGetValue("userId", out var named) && named is Guid other ? other : Guid.Empty;
        if (asking != folder.Owner || users.GetUserById(asking) is not { } user || !item.IsVisibleStandalone(user)) return default;

        var sortBy = arguments.TryGetValue("sortBy", out var by) && by is ItemSortBy[] fields ? fields : [];
        var sortOrder = arguments.TryGetValue("sortOrder", out var order) && order is SortOrder[] orders ? orders : [];
        // Jellyfin Web, in a browser or inside an app; playing a folder asks for everything under it
        var webList = context.HttpContext.Request.Headers.UserAgent.ToString().Contains("Mozilla/", StringComparison.Ordinal)
            && !(arguments.TryGetValue("recursive", out var deep) && deep is true);
        var usual = sorting.Replaces(asking, item.Id, sortBy, sortOrder, webList);
        // a playlist's own order is its usual one
        var inOrder = usual && folder.Kind == ItemKind.SearchTerm && searches.Get(folder.Owner).Of(folder.Key)?.IsPlaylist == true;
        if (usual && !inOrder)
        {
            var watched = folder.Kind == ItemKind.LibraryFolder && folder.Key == ItemId.WatchedKey;
            arguments["sortBy"] = sortBy = watched ? SortDefaults.PlayedSortBy : SortDefaults.SortBy;
            arguments["sortOrder"] = sortOrder = watched ? SortDefaults.PlayedSortOrders : SortDefaults.SortOrders;
        }

        if (folder.Kind is not (ItemKind.LibraryFolder or ItemKind.AllFolder or ItemKind.SearchTerm)) return default;
        var ids = await views.ItemsAsync(folder, context.HttpContext.RequestAborted).ConfigureAwait(false);
        DebugLog.Write("channel", $"'{item.Name}' of {DebugLog.User(asking)}: {ids.Count} item(s)");
        if (ids.Count == 0) return default;   // an empty list of ids would ask for everything
        var start = arguments.TryGetValue("startIndex", out var from) ? from as int? : null;
        var most = arguments.TryGetValue("limit", out var upTo) ? upTo as int? : null;
        if (!channelRoute)
        {
            arguments["ids"] = ids.ToArray();
            arguments[parent] = null;
            if (!inOrder) return default;
            // all of them are asked for, and the page wanted is cut from them in order
            arguments["startIndex"] = null;
            arguments["limit"] = null;
            return (false, done =>
            {
                if (done.Result is ObjectResult { Value: QueryResult<BaseItemDto> all } result)
                    result.Value = new QueryResult<BaseItemDto>(start, all.TotalRecordCount, InOrder(all.Items, d => d.Id, ids, start, most));
            });
        }

        // this route takes no ids: answered as Jellyfin would
        var options = new DtoOptions { Fields = arguments.TryGetValue("fields", out var wanted) && wanted is ItemFields[] asked ? asked : [] };
        var found = library.GetItemsResult(new InternalItemsQuery(user)
        {
            ItemIds = [.. ids],
            OrderBy = sortBy.Select((f, i) => (f, i < sortOrder.Length ? sortOrder[i] : sortOrder.FirstOrDefault())).ToArray(),
            StartIndex = inOrder ? null : start,
            Limit = inOrder ? null : most,
            DtoOptions = options,
        });
        var shown = inOrder ? InOrder(found.Items, i => i.Id, ids, start, most) : found.Items;
        context.Result = new ObjectResult(new QueryResult<BaseItemDto>(start, found.TotalRecordCount, dtos.GetBaseItemDtos(shown, options, user)));
        return (true, null);
    }
}
