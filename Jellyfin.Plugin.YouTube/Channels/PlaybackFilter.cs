using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Adjusts what Jellyfin tells a player about our videos ("PlaybackInfo").
/// <para>
/// A recording's address answers this machine only. Jellyfin Web would still hand it to a browser it takes for local
/// (which includes anyone behind a proxy on this machine), so the answer says "a file on the server": players then ask
/// Jellyfin for it, which passes our file on. Subtitle links are pointed at Jellyfin the same way, and where a
/// downloaded video lies on the server is not told.
/// </para>
/// <para>
/// Firefox does not use the file's index: seeking an hour in reads everything before it. It is not offered the file as
/// it is, so Jellyfin repackages it (without re-encoding).
/// </para>
/// <para>
/// Jellyfin keeps what a channel said an item plays for five minutes, under the item's external id. A video downloaded
/// (or deleted) meanwhile would go on being played the old way: an answer that no longer fits is dropped first.
/// </para>
/// </summary>
public sealed class PlaybackFilter(ILibraryManager library, DownloadStore downloads, PlaySessions sessions, IMemoryCache kept) : IAsyncActionFilter
{
    private const string Ours = "/YouTube/stream/";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "MediaInfo" }
            || !context.ActionArguments.TryGetValue("itemId", out var value) || value is not Guid id
            || library.GetItemById(id) is not { } item || ItemId.Parse(item.ExternalId) is not { } ours)
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (ours.IsVideo && kept.TryGetValue(item.ExternalId, out IEnumerable<MediaSourceInfo>? before) && before is not null)
        {
            var copy = downloads.Find(ours.Key, 0);
            if (Outdated(before, copy is null ? null : downloads.FileOf(copy), copy?.Size, downloads.Folder))
            {
                DebugLog.Write("play", $"{ours.Key}: what Jellyfin kept for this item no longer fits what is downloaded: asked again");
                kept.Remove(item.ExternalId);
            }
        }

        var repackaged = NeedsRepackaging(context.HttpContext.Request.Headers.UserAgent.ToString());
        if (repackaged) NoDirectPlay(context.ActionArguments);
        DebugLog.Write("play", $"a player ({context.HttpContext.Request.Headers.UserAgent}) asks how to play item {id:N}{(repackaged ? ": not offered the file as it is (Firefox)" : string.Empty)}");
        var done = await next().ConfigureAwait(false);
        if (done.Result is ObjectResult { Value: PlaybackInfoResponse answer })
        {
            // the player may ask for the file with no token, only this session: it is this user's
            if (Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var user)) sessions.Grant(answer.PlaySessionId, id, user);
            ForPlayers(answer, id, context.HttpContext.User.FindFirst("Jellyfin-Token")?.Value, downloads.Folder);
        }
    }

    /// <summary>
    /// Whether sources given earlier are not what would be given now: there is a download (<paramref name="copy"/>, its
    /// file) they do not play, or they play one that is no longer there.
    /// </summary>
    public static bool Outdated(IEnumerable<MediaSourceInfo> sources, string? copy, long? size, string downloads)
        => copy is null
            ? sources.Any(s => s.Path?.StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true)
            : !sources.Any(s => s.Path == copy && s.Size == size);

    public static bool NeedsRepackaging(string userAgent) => userAgent.Contains("Firefox/", StringComparison.Ordinal);

    private static void NoDirectPlay(IDictionary<string, object?> arguments)
    {
        arguments["enableDirectPlay"] = false;
        // the same switch in the request's body; its type belongs to Jellyfin's API assembly, which plugins do not reference
        if (arguments.TryGetValue("playbackInfoDto", out var body) && body?.GetType().GetProperty("EnableDirectPlay") is { } property)
            property.SetValue(body, false);
    }

    /// <summary>The answer is Jellyfin's own copy, made for this request: changing it changes nothing it keeps.</summary>
    public static void ForPlayers(PlaybackInfoResponse answer, Guid item, string? token, string downloads)
    {
        foreach (var source in answer.MediaSources ?? [])
        {
            var download = source.Path?.StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true;
            if (!download && source.Path?.Contains(Ours, StringComparison.Ordinal) != true) continue;
            if (download || source.Path!.EndsWith("/video.mp4", StringComparison.Ordinal))
            {
                source.Protocol = MediaProtocol.File;
                source.Path = "youtube.mp4";
            }

            foreach (var stream in (source.MediaStreams ?? []).Where(s => s.Type == MediaStreamType.Subtitle && s.Path?.Contains(Ours, StringComparison.Ordinal) == true))
            {
                stream.Path = null;
                if (!stream.IsExternalUrl.GetValueOrDefault()) continue;
                stream.IsExternalUrl = false;
                stream.DeliveryUrl = $"/Videos/{item:N}/{source.Id}/Subtitles/{stream.Index}/0/Stream.srt" + (token is null ? string.Empty : "?ApiKey=" + token);
            }
        }
    }
}
