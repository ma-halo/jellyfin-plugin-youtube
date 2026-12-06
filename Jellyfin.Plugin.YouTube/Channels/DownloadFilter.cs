using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Downloads;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Lets apps download a video that has been downloaded to the server. Jellyfin offers a download only for an item that
/// is a file, which a channel's video is not: the item says it can be downloaded (to a user who may download at all),
/// and the request to do so is answered with the file.
/// </summary>
public sealed class DownloadFilter(ILibraryManager library, IUserManager users, DownloadStore downloads) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var principal = context.HttpContext.User;
        var user = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? users.GetUserById(id) : null;
        if (user is null || !user.HasPermission(PermissionKind.EnableContentDownloading))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Library", ActionName: "GetDownload" }
            && context.ActionArguments.TryGetValue("itemId", out var asked) && asked is Guid itemId)
        {
            var wanted = Local(itemId, user.Id);
            if (wanted is not null)
            {
                context.Result = new PhysicalFileResult(downloads.FileOf(wanted), "video/mp4")
                {
                    FileDownloadName = FileName(wanted.Title ?? wanted.VideoId),
                    EnableRangeProcessing = true,
                };
                return;
            }
        }

        var done = await next().ConfigureAwait(false);
        if (done.Result is not ObjectResult { Value: { } value }) return;
        foreach (var dto in FolderTypeFilter.Dtos(value).Where(d => d.Type == Jellyfin.Data.Enums.BaseItemKind.Video))
        {
            if (Local(dto.Id, user.Id) is not { } have) continue;
            dto.CanDownload = true;
            // Jellyfin Web names the file after this; a name, not where the file lies
            dto.Path ??= FileName(have.Title ?? have.VideoId);
        }
    }

    /// <summary>The download of the video behind one of this user's items, if it is on the server.</summary>
    private LocalVideo? Local(Guid item, Guid user)
        => library.GetItemById(item) is { } found && ItemId.Parse(found.ExternalId) is { IsVideo: true, Kind: not ItemKind.Live } ours && ours.Owner == user
            ? downloads.Find(ours.Key, 0)
            : null;

    public static string FileName(string title)
    {
        var clean = string.Concat(title.Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c != '"')).Trim();
        return (clean.Length == 0 ? "video" : clean.Length > 120 ? clean[..120] : clean) + ".mp4";
    }
}
