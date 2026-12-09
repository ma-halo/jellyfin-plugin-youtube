using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Account;

/// <summary>
/// The download button on a video's page, for anybody the plugin lets in. It always downloads in the automatic quality
/// (the preferred quality, in the formats the download settings put first); the list of qualities to pick from is for
/// the users an administrator let choose. Only the caller's own items can be downloaded.
/// </summary>
[ApiController]
[Authorize]
[Route("YouTube/me/items/{itemId:guid}/download")]
public sealed class ItemDownloadController(
    ILibraryManager library, VideoCatalog catalog, ItemSalt salt, UserAccess access, UserStore users, VideoIndex index,
    DownloadActions actions, Downloader downloader, History history, Func<Guid, PlayPreferences> preferences) : ControllerBase
{
    private const string NotOurs = "that is not a YouTube recording the plugin lists";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The download behind an item: <c>other</c> where there can be none (not one of the caller's recordings), else
    /// <c>no</c>, <c>running</c>, <c>yes</c> or <c>failed</c>, and whether the caller may pick a quality.
    /// </summary>
    [HttpGet]
    public ActionResult State(Guid itemId)
        => Own(itemId) is { } own ? Answer(actions.State(own.Video, CanChoose(own.User))) : Answer(new { State = "other" });

    /// <summary>What the video can be downloaded as under the download settings, leaving out what the button on a video's page leaves out.</summary>
    [HttpGet("options")]
    public async Task<ActionResult> Options(Guid itemId, CancellationToken cancellationToken)
    {
        if (Own(itemId) is not { } own) return NotFound(new { detail = NotOurs });
        if (!CanChoose(own.User)) return StatusCode(403, new { detail = "you may download in the automatic quality only" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = DownloadActions.SwitchedOff });
        var (list, refused) = await actions.OptionsAsync(own.Video, OnItemPage(own.User), cancellationToken).ConfigureAwait(false);
        return refused is null ? Answer(list!) : Turned(refused);
    }

    /// <summary>
    /// Downloads the video now, whether or not it could be streamed: in the automatic quality, or for a user who may
    /// choose, the file picked (a quality, a format, and whether at more than 30 frames).
    /// </summary>
    [HttpPost]
    public ActionResult Start(Guid itemId, [FromQuery] int? quality = null, [FromQuery] string? codec = null, [FromQuery] bool highFps = false)
    {
        if (Own(itemId) is not { } own) return NotFound(new { detail = NotOurs });
        var picks = quality is not null || codec is not null;
        if (picks && !CanChoose(own.User)) return StatusCode(403, new { detail = "you may download in the automatic quality only" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = DownloadActions.SwitchedOff });
        var wanted = OnItemPage(own.User);
        DownloadOption? picked = null;
        if (picks && actions.Pick(own.Video.Id, wanted.Downloads, quality, codec, highFps, out picked) is { } refused) return Turned(refused);

        var state = index.Download(own.Video.Id).State;
        var here = picked is null ? state == Downloading.Yes : index.Has(own.Video.Id, picked);
        DebugLog.Write("download", $"{own.Video.Id}: {DebugLog.User(own.User)} asked on its page to download it{(picked is null ? " in the automatic quality" : $" as {picked.Quality}p {picked.Codec} {picked.Fps}fps")}"
            + (state == Downloading.Running ? ": one is already under way" : here ? ": already here" : string.Empty));
        if (state != Downloading.Running && !here)
        {
            var job = picked is null ? index.Fetch(own.Video, wanted, own.User) : index.Fetch(own.Video, picked, wanted, own.User);
            // it goes under the user's Downloaded folder
            history.Follow(job, own.Item, own.Video);
        }

        return State(itemId);
    }

    /// <summary>
    /// Stops the download. What is already on the server stays. An administrator stops it for everybody; anybody else
    /// only withdraws their own request, and a download others want carries on.
    /// </summary>
    [HttpDelete]
    public async Task<ActionResult> Stop(Guid itemId, CancellationToken cancellationToken)
    {
        if (Own(itemId) is not { } own) return NotFound(new { detail = NotOurs });
        if (User.IsInRole("Administrator"))
        {
            DebugLog.Write("download", $"{own.Video.Id}: {DebugLog.User(own.User)} (an administrator) stops its download from its page");
            await downloader.StopAsync(own.Video.Id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            DebugLog.Write("download", $"{own.Video.Id}: {DebugLog.User(own.User)} withdraws from its download");
            var jobs = downloader.Running.Where(j => j.VideoId == own.Video.Id).ToList();
            foreach (var job in jobs) downloader.Leave(job, own.User);
            // those that are ending, not for ever
            await Task.WhenAny(Task.WhenAll(jobs.Select(j => (Task)j.Result)), Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)).ConfigureAwait(false);
        }

        return State(itemId);
    }

    private bool CanChoose(Guid user) => users.Get(user).Preferences?.ChooseQuality == true;

    /// <summary>The user's settings for the button on a video's page, which offers nothing below the size set for it.</summary>
    private PlayPreferences OnItemPage(Guid user)
    {
        var wanted = preferences(user);
        return wanted with { Downloads = wanted.Downloads with { MinQuality = Plugin.Instance?.Configuration.DownloadMinHeight ?? 0 } };
    }

    /// <summary>The caller's own recording behind an item; null for everything else, and for anybody the plugin does not let in.</summary>
    private (Guid User, ItemId Item, Video Video)? Own(Guid itemId)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty || !access.Allowed(user)) return null;
        var external = library.GetItemById(itemId)?.ExternalId;
        if (!salt.Known || ItemId.Parse(external) is not { IsVideo: true } id || id.Owner != user || external != id.External(salt.For(user))) return null;
        return catalog.Find(id) is { IsLive: false } video ? (user, id, video) : null;
    }

    private ObjectResult Turned(Refused refused) => StatusCode(refused.Status, new { detail = refused.Detail });

    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private OkObjectResult Answer(object value) => Ok(JsonSerializer.SerializeToElement(value, Json));
}
