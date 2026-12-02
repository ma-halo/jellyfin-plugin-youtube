using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Tells every app that the YouTube channel and its folders are plain folders. Jellyfin calls them "Channel" and
/// "ChannelFolderItem", which some apps (Wholphin) have no screen for; all of them open a "Folder", and a folder in a
/// channel lists its items the same way.
/// </summary>
public sealed class FolderTypeFilter(ILibraryManager library) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        if (done.Result is not ObjectResult { Value: { } value }) return;
        var channel = library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));
        foreach (var dto in Dtos(value)) Apply(dto, channel);
    }

    /// <summary>The answer's items that are the channel or lie in it, as plain folders.</summary>
    public static void Apply(BaseItemDto dto, Guid channel)
    {
        if (dto.Type == BaseItemKind.Channel && dto.Id == channel
            || dto.Type == BaseItemKind.ChannelFolderItem && dto.ChannelId == channel)
        {
            dto.Type = BaseItemKind.Folder;
        }
    }

    private static IEnumerable<BaseItemDto> Dtos(object value) => value switch
    {
        BaseItemDto one => [one],
        QueryResult<BaseItemDto> many => many.Items,
        IEnumerable<BaseItemDto> list => list,
        _ => [],
    };
}
