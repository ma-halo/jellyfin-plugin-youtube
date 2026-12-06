using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Account;

public sealed record DatesRequest(string[]? Ids);

/// <summary>
/// What the web page asks about the caller's own items, and nobody else's: before playing, whether the video is ready
/// and how far its download is, so that it can show a progress bar instead of waiting in the dark; before Media Info
/// is shown, that the video is checked; and the days videos came out.
/// </summary>
[ApiController]
[Authorize]
[Route("YouTube/me/play")]
public sealed class PlayController(
    ILibraryManager library, VideoCatalog catalog, PlayPreparer preparer, ItemSalt salt, VideoChecker checker, CheckStore checks, UserAccess access)
    : ControllerBase
{
    private const int MostDates = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Starts making an item ready. <c>other</c>: nothing the player has to wait for.</summary>
    [HttpPost("{itemId:guid}")]
    public ActionResult Start(Guid itemId)
    {
        if (Own(itemId) is not { } own) return State("other");
        DebugLog.Write("play", $"{own.Video.Id}: the web player asks to have it ready before it plays");
        return Answer(own.Video, preparer.Start(own.User, own.Video, again: true, kind: own.Kind));
    }

    [HttpGet("{itemId:guid}")]
    public ActionResult Progress(Guid itemId)
        => Own(itemId) is { } own && preparer.Find(own.User, own.Video.Id) is { } preparation ? Answer(own.Video, preparation) : State("other");

    [HttpDelete("{itemId:guid}")]
    public ActionResult Cancel(Guid itemId)
    {
        if (Own(itemId) is { } own) preparer.Cancel(own.User, own.Video.Id);
        return NoContent();
    }

    /// <summary>
    /// Collects an item's media info, if that has not been done, and answers when it has: <c>ready</c>, <c>failed</c>
    /// (with why), or <c>other</c> for anything that is not a recording of the caller's.
    /// </summary>
    [HttpPost("~/YouTube/me/info/{itemId:guid}")]
    public async Task<ActionResult> Info(Guid itemId, CancellationToken cancellationToken)
    {
        if (Own(itemId) is not { } own) return State("other");
        var problem = await checker.CheckNowAsync(own.Video, cancellationToken);
        return problem is null ? State("ready") : Ok(JsonSerializer.SerializeToElement(new { State = "failed", Message = problem }, Json));
    }

    /// <summary>
    /// When the videos behind these items came out, by item id. <c>exact</c> is false while only the listing's rounded
    /// date is known (until the video has been checked). Items that are not the caller's videos are left out.
    /// </summary>
    [HttpPost("~/YouTube/me/dates")]
    public ActionResult Dates([FromBody] DatesRequest request)
    {
        var dates = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var asked in (request.Ids ?? []).Take(MostDates))
        {
            if (!Guid.TryParse(asked, out var itemId) || Own(itemId) is not { } own) continue;
            var exact = checks.Get(own.Video.Id)?.Published;
            if ((exact ?? own.Video.Published) is { } date) dates[asked] = new { date, exact = exact is not null };
        }

        return Ok(JsonSerializer.SerializeToElement(dates));
    }

    /// <summary>The caller's recording behind an item; null for everything else.</summary>
    private (Guid User, Video Video, ItemKind Kind)? Own(Guid itemId)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty || !access.Allowed(user)) return null;
        var external = library.GetItemById(itemId)?.ExternalId;
        // without the secret an item cannot be checked: the player goes on without the progress bar
        if (!salt.Known || ItemId.Parse(external) is not { IsVideo: true } id || id.Owner != user || external != id.External(salt.For(user))) return null;
        return catalog.Find(id) is { IsLive: false } video ? (user, video, id.Kind) : null;
    }

    private ActionResult Answer(Video video, Preparation preparation)
    {
        var status = preparation.Status;
        return Ok(JsonSerializer.SerializeToElement(new
        {
            State = status.State.ToString().ToLowerInvariant(), status.Fraction, status.Stage, status.Message, video.Title,
        }, Json));
    }

    private ActionResult State(string state) => Ok(JsonSerializer.SerializeToElement(new { State = state }, Json));
}
