using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>
/// Applies the visibility rule to every API request that names one of our items. Jellyfin 12.4 does not do it
/// everywhere: its video and audio stream routes serve an item to anyone who knows the id, signed in or not, and
/// for our items the answer would be what another user follows and watches.
/// <para>
/// Some players ask for the file without a token. Those are told apart by the play session in their request, which
/// <see cref="PlaySessions"/> remembers as given to an allowed user for that very item.
/// </para>
/// </summary>
public sealed class ItemAccessFilter(ILibraryManager library, IUserManager users, UserAccess access, PlaySessions sessions) : IAsyncActionFilter
{
    // the "route…" ones are how Jellyfin's subtitle address names them, which asks for no login of its own
    private static readonly HashSet<string> Names =
        new(["itemId", "videoId", "id", "mediaSourceId", "routeItemId", "routeMediaSourceId"], StringComparer.OrdinalIgnoreCase);

    // what a request names when it browses: a user the settings keep out may not browse our channel or its folders either
    private static readonly HashSet<string> Browsed = new(["channelId", "parentId"], StringComparer.OrdinalIgnoreCase);

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Logos load without a login; HLS segments of a transcode that a signed-in request started carry no item access of their own
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Image" or "HlsSegment" }) return next();

        Guid? channel = null;
        foreach (var id in Candidates(context))
        {
            if (library.GetItemById(id) is not { } item) continue;
            channel ??= library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));
            var isChannel = item.Id == channel.Value;
            if (item.ChannelId != channel.Value && !isChannel) continue;

            var principal = context.HttpContext.User;
            if (bool.TryParse(principal.FindFirst("Jellyfin-IsApiKey")?.Value, out var apiKey) && apiKey) continue;
            var user = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var userId) && userId != Guid.Empty
                ? users.GetUserById(userId)
                : null;
            if (user is null && !isChannel && sessions.UserOf(PlaySessionOf(context.HttpContext.Request), item.Id) is { } sessionUser)
            {
                user = users.GetUserById(sessionUser);
                if (user is not null) DebugLog.Write("access", $"{context.HttpContext.Request.Path} for item {item.Id:N}: no login, but a play session of {user.Username}'s");
            }

            if (user is null && isChannel) continue;   // the channel's own item is no secret, and its images load without a login
            if (user is null)
            {
                DebugLog.Write("access", $"refused {context.HttpContext.Request.Path} for item {item.Id:N}: nobody is signed in");
                context.Result = new UnauthorizedResult();
                return Task.CompletedTask;
            }

            if (!access.Allowed(user.Id))
            {
                DebugLog.Write("access", $"refused {context.HttpContext.Request.Path} for item {item.Id:N}: {user.Username} is not let in");
                context.Result = new NotFoundResult();
                return Task.CompletedTask;
            }

            if (isChannel) continue;
            if (!item.IsVisibleStandalone(user))
            {
                DebugLog.Write("access", $"refused {context.HttpContext.Request.Path} for item {item.Id:N}: it is not {user.Username}'s to see");
                context.Result = new NotFoundResult();
                return Task.CompletedTask;
            }
        }

        return next();
    }

    private static string? PlaySessionOf(HttpRequest request) => request.Query.TryGetValue("playSessionId", out var value) ? value.ToString() : null;

    /// <summary>The ids a request names: in the route, the query string, the bound arguments and the body.</summary>
    private static HashSet<Guid> Candidates(ActionExecutingContext context)
    {
        var ids = new HashSet<Guid>();

        void Add(object? value)
        {
            if (value is Guid guid && guid != Guid.Empty) ids.Add(guid);
            else if (value is not null && Guid.TryParse(value.ToString(), out var parsed) && parsed != Guid.Empty) ids.Add(parsed);
        }

        foreach (var (name, value) in context.RouteData.Values)
        {
            if (Names.Contains(name) || Browsed.Contains(name)) Add(value);
        }

        foreach (var (name, values) in context.HttpContext.Request.Query)
        {
            if (!Names.Contains(name) && !Browsed.Contains(name)) continue;
            foreach (var value in values) Add(value);
        }

        foreach (var (name, argument) in context.ActionArguments)
        {
            if (argument is null) continue;
            if (Names.Contains(name)) Add(argument);
            else if (argument.GetType() is { IsClass: true } type && type != typeof(string))
            {
                foreach (var property in type.GetProperties().Where(p => p.Name is "ItemId" or "MediaSourceId" && p.GetIndexParameters().Length == 0))
                    Add(property.GetValue(argument));
            }
        }

        return ids;
    }
}
