using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Diagnostics;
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
/// <see cref="SortDefaults"/>), and "Recently watched" and "Downloaded" are answered with the items of those videos,
/// most of which Jellyfin keeps in other folders.
/// </summary>
public sealed class FolderFilter(
    ILibraryManager library, IUserManager users, IDtoService dtos, FolderViews views, SortDefaults sorting) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!await AnsweredAsync(context).ConfigureAwait(false)) await next().ConfigureAwait(false);
    }

    /// <summary>Adjusts the request; true when it has been answered here.</summary>
    private async Task<bool> AnsweredAsync(ActionExecutingContext context)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action) return false;
        var channelRoute = action is { ControllerName: "Channels", ActionName: "GetChannelItems" };
        if (!channelRoute && action is not { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" }) return false;

        var arguments = context.ActionArguments;
        var parent = channelRoute ? "folderId" : "parentId";
        if (arguments.TryGetValue(parent, out var value) is false || value is not Guid id || library.GetItemById(id) is not { } item
            || ItemId.Parse(item.ExternalId) is not { IsVideo: false } folder)
        {
            return false;
        }

        // only the owner's own requests: anybody else's go on as they are, for Jellyfin to judge
        var principal = context.HttpContext.User;
        var asking = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var signedIn) && signedIn != Guid.Empty
            ? signedIn
            : arguments.TryGetValue("userId", out var named) && named is Guid other ? other : Guid.Empty;
        if (asking != folder.Owner || users.GetUserById(asking) is not { } user || !item.IsVisibleStandalone(user)) return false;

        var sortBy = arguments.TryGetValue("sortBy", out var by) && by is ItemSortBy[] fields ? fields : [];
        var sortOrder = arguments.TryGetValue("sortOrder", out var order) && order is SortOrder[] orders ? orders : [];
        // Jellyfin Web, in a browser or inside an app; playing a folder asks for everything under it
        var webList = context.HttpContext.Request.Headers.UserAgent.ToString().Contains("Mozilla/", StringComparison.Ordinal)
            && !(arguments.TryGetValue("recursive", out var deep) && deep is true);
        if (sorting.Replaces(asking, item.Id, sortBy, sortOrder, webList))
        {
            arguments["sortBy"] = sortBy = SortDefaults.SortBy;
            arguments["sortOrder"] = sortOrder = SortDefaults.SortOrders;
        }

        if (folder.Kind != ItemKind.LibraryFolder) return false;
        var ids = await views.ItemsAsync(folder, context.HttpContext.RequestAborted).ConfigureAwait(false);
        DebugLog.Write("channel", $"'{item.Name}' of {DebugLog.User(asking)}: {ids.Count} item(s)");
        if (ids.Count == 0) return false;   // an empty list of ids would ask for everything
        if (!channelRoute)
        {
            arguments["ids"] = ids.ToArray();
            arguments[parent] = null;
            return false;
        }

        // this route takes no ids: answered as Jellyfin would
        var start = arguments.TryGetValue("startIndex", out var from) ? from as int? : null;
        var options = new DtoOptions { Fields = arguments.TryGetValue("fields", out var wanted) && wanted is ItemFields[] asked ? asked : [] };
        var found = library.GetItemsResult(new InternalItemsQuery(user)
        {
            ItemIds = [.. ids],
            OrderBy = sortBy.Select((f, i) => (f, i < sortOrder.Length ? sortOrder[i] : sortOrder.FirstOrDefault())).ToArray(),
            StartIndex = start,
            Limit = arguments.TryGetValue("limit", out var most) ? most as int? : null,
            DtoOptions = options,
        });
        context.Result = new ObjectResult(new QueryResult<BaseItemDto>(start, found.TotalRecordCount, dtos.GetBaseItemDtos(found.Items, options, user)));
        return true;
    }
}
