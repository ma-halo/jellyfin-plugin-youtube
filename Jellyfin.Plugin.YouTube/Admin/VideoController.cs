using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Admin;

/// <summary>For administrators: every video the plugin lists, and downloading one from the list, in any quality.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("YouTube/admin/videos")]
public sealed class VideoController(
    VideoIndex index, IUserManager accounts, ISearchShelf shelf, Func<Guid, PlayPreferences> preferences, History history, DownloadActions actions)
    : ControllerBase
{
    private const string SwitchedOff = DownloadActions.SwitchedOff;
    private const string NotListed = "the plugin does not list that video";
    private const int PageSize = 50;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// One page. <c>download</c>: downloaded, downloading, none or failed; <c>check</c>: checked, unchecked or problem.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult> List(
        [FromQuery] string? search, [FromQuery] Guid? user, [FromQuery] string? download, [FromQuery] string? check, [FromQuery] int page = 1)
    {
        var everyone = accounts.GetUsers().ToDictionary(u => u.Id);
        var all = index.All(everyone.Keys.ToHashSet())
            .Select(v => (Listed: v, Check: index.Check(v), Download: index.Download(v.Video.Id))).ToList();
        var words = search?.Trim();
        var found = all.Where(v =>
            (string.IsNullOrEmpty(words) || v.Listed.Video.Title.Contains(words, StringComparison.OrdinalIgnoreCase)
                || v.Listed.Creator?.Contains(words, StringComparison.OrdinalIgnoreCase) == true || v.Listed.Video.Id == words)
            && (user is null || v.Listed.Holders.Any(h => h.User == user))
            && download switch
            {
                "downloaded" => v.Download.Files.Count > 0,
                "downloading" => v.Download.State == Downloading.Running,
                "none" => v.Download.Files.Count == 0,
                "failed" => v.Download.State == Downloading.Failed,
                _ => true,
            }
            && check switch
            {
                "checked" => v.Check.State == Checked.Yes,
                "unchecked" => v.Check.State is Checked.No or Checked.Waiting,
                "problem" => v.Check.State is Checked.Retrying or Checked.Failed,
                _ => true,
            }).ToList();
        var pages = Math.Max(1, (found.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 1, pages);
        var shown = found.Skip((page - 1) * PageSize).Take(PageSize).ToList();

        var holding = all.SelectMany(v => v.Listed.Holders).Select(h => h.User).Distinct().ToList();
        var open = new Dictionary<Guid, bool>();
        foreach (var holder in shown.SelectMany(v => v.Listed.Holders).Select(h => h.User).Distinct())
        {
            // an administrator may have taken the channel, or the account, away from them
            open[holder] = !everyone[holder].HasPermission(PermissionKind.IsDisabled) && await shelf.OpenToAsync(holder).ConfigureAwait(false);
        }

        var allowed = index.DownloadsAllowed;
        return Answer(new
        {
            Page = page,
            Pages = pages,
            Found = found.Count,
            Total = all.Count,
            Checked = all.Count(v => v.Check.State == Checked.Yes),
            Downloaded = all.Count(v => v.Download.Files.Count > 0),
            Downloading = all.Count(v => v.Download.State == Downloading.Running),
            DownloadsAllowed = allowed,
            Users = holding.Select(u => new { Id = u.ToString("N"), Name = everyone[u].Username }).OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase),
            Videos = shown.Select(v => new
            {
                VideoId = v.Listed.Video.Id,
                v.Listed.Video.Title,
                v.Listed.Creator,
                v.Listed.Video.Duration,
                v.Listed.Video.Published,
                Live = v.Listed.Video.IsLive,
                v.Listed.Video.Thumbnail,
                Users = v.Listed.Holders.OrderBy(h => everyone[h.User].Username, StringComparer.OrdinalIgnoreCase)
                    .Select(h => new { everyone[h.User].Username, h.Follows, h.Searched, Access = open[h.User] }),
                Check = new { State = v.Check.State.ToString().ToLowerInvariant(), v.Check.Words, v.Check.At },
                Download = new
                {
                    State = v.Download.State.ToString().ToLowerInvariant(),
                    v.Download.Quality,
                    v.Download.Stage,
                    v.Download.Fraction,
                    v.Download.Error,
                    Size = v.Download.Files.Sum(f => f.Size),
                    Files = v.Download.Files.Select(f => new { f.Quality, f.Codec, f.Size, f.DownloadedAt, f.UsedAt }),
                },
                CanDownload = allowed && !v.Listed.Video.IsLive && v.Download.State is Downloading.No or Downloading.Failed,
            }),
        });
    }

    /// <summary>What a listed video can be downloaded as under the download settings, every quality they let.</summary>
    [HttpGet("{videoId}/download/options")]
    public async Task<ActionResult> VideoOptions(string videoId, CancellationToken cancellationToken)
    {
        if (Known(videoId) is not { } listed) return NotFound(new { detail = NotListed });
        if (listed.Video.IsLive) return UnprocessableEntity(new { detail = "a live stream cannot be downloaded" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = SwitchedOff });
        var (list, refused) = await actions.OptionsAsync(listed.Video, preferences(Guid.Empty), cancellationToken).ConfigureAwait(false);
        return refused is null ? Answer(list!) : StatusCode(refused.Status, new { detail = refused.Detail });
    }

    /// <summary>
    /// Starts downloading a video: the file picked, or with none picked what the server's settings ask for. Stopping or
    /// deleting it is <c>DELETE admin/downloads/{videoId}</c>.
    /// </summary>
    [HttpPost("{videoId}/download")]
    public ActionResult Download(string videoId, [FromQuery] int? quality = null, [FromQuery] string? codec = null, [FromQuery] bool highFps = false)
    {
        if (Known(videoId) is not { } listed) return NotFound(new { detail = NotListed });
        if (listed.Video.IsLive) return UnprocessableEntity(new { detail = "a live stream cannot be downloaded" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = SwitchedOff });
        var wanted = preferences(Guid.Empty);
        DownloadOption? picked = null;
        if ((quality is not null || codec is not null) && actions.Pick(videoId, wanted.Downloads, quality, codec, highFps, out picked) is { } refused)
            return StatusCode(refused.Status, new { detail = refused.Detail });
        var state = index.Download(videoId).State;
        DebugLog.Write("admin", $"{videoId}: asked to download it{(state is Downloading.Yes or Downloading.Running ? $": already {(state == Downloading.Yes ? "here" : "under way")}" : string.Empty)}");
        if (state is Downloading.No or Downloading.Failed)
            Keep(picked is null ? index.Fetch(listed) : index.Fetch(listed.Video, picked, wanted), listed.Video);
        return Answer(new { Started = true });
    }

    // it goes under the Downloaded folder of the administrator who asked (an API key has none)
    private void Keep(DownloadJob job, Video video)
    {
        if (Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var caller) && caller != Guid.Empty)
            history.Follow(job, new ItemId(ItemKind.Recording, caller, video.Id), video);
    }

    private Listed? Known(string videoId)
        => YoutubeAddress.IsVideoId(videoId)
            ? index.All(accounts.GetUsers().Select(u => u.Id).ToHashSet()).FirstOrDefault(v => v.Video.Id == videoId)
            : null;

    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private OkObjectResult Answer(object value) => Ok(JsonSerializer.SerializeToElement(value, Json));
}
