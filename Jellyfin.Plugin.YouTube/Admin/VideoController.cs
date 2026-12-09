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

/// <summary>For administrators: every video the plugin lists, and downloading one, from the list or from its page.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("YouTube/admin/videos")]
public sealed class VideoController(
    VideoIndex index, IUserManager accounts, ISearchShelf shelf, ILibraryManager library, VideoCatalog catalog, ItemSalt salt,
    Func<Guid, PlayPreferences> preferences, History history, Downloader downloader, CheckStore checks, VideoChecker checker) : ControllerBase
{
    private const string SwitchedOff = "downloading is switched off on the Downloads tab";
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
        return await Options(listed.Video, preferences(Guid.Empty), cancellationToken).ConfigureAwait(false);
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
        if ((quality is not null || codec is not null) && Pick(videoId, wanted.Downloads, quality, codec, highFps, out picked) is { } refused) return refused;
        var state = index.Download(videoId).State;
        DebugLog.Write("admin", $"{videoId}: asked to download it{(state is Downloading.Yes or Downloading.Running ? $": already {(state == Downloading.Yes ? "here" : "under way")}" : string.Empty)}");
        if (state is Downloading.No or Downloading.Failed)
            Keep(picked is null ? index.Fetch(listed) : index.Fetch(listed.Video, picked, wanted), ItemKind.Recording, listed.Video);
        return Answer(new { Started = true });
    }

    /// <summary>
    /// The download behind one item, for the button on its page: <c>other</c> where there can be none (not one of our
    /// recordings), else <c>no</c>, <c>running</c>, <c>yes</c> or <c>failed</c>.
    /// </summary>
    [HttpGet("~/YouTube/admin/items/{itemId:guid}/download")]
    public ActionResult ItemDownload(Guid itemId)
        => Recording(itemId) is { } found ? State(found.Video) : Answer(new { State = "other" });

    /// <summary>
    /// What the video of an item can be downloaded as under the download settings, leaving out what is smaller than
    /// the button on a video's page offers.
    /// </summary>
    [HttpGet("~/YouTube/admin/items/{itemId:guid}/download/options")]
    public async Task<ActionResult> ItemOptions(Guid itemId, CancellationToken cancellationToken)
    {
        if (Recording(itemId) is not { } found) return NotFound(new { detail = "that is not a YouTube recording the plugin lists" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = SwitchedOff });
        return await Options(found.Video, OnItemPage(found.Item.Owner), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads the video of an item now, whether or not it could be streamed: the file picked (a quality, a format,
    /// and whether at more than 30 frames), or with none picked what the settings of its owner ask for.
    /// </summary>
    [HttpPost("~/YouTube/admin/items/{itemId:guid}/download")]
    public ActionResult DownloadItem(Guid itemId, [FromQuery] int? quality = null, [FromQuery] string? codec = null, [FromQuery] bool highFps = false)
    {
        if (Recording(itemId) is not { } found) return NotFound(new { detail = "that is not a YouTube recording the plugin lists" });
        if (!index.DownloadsAllowed) return Conflict(new { detail = SwitchedOff });
        var wanted = OnItemPage(found.Item.Owner);
        DownloadOption? picked = null;
        if ((quality is not null || codec is not null) && Pick(found.Video.Id, wanted.Downloads, quality, codec, highFps, out picked) is { } refused) return refused;

        var state = index.Download(found.Video.Id).State;
        var here = picked is null ? state == Downloading.Yes : index.Has(found.Video.Id, picked);
        DebugLog.Write("admin", $"{found.Video.Id}: asked on its page to download it{(picked is null ? string.Empty : $" as {picked.Quality}p {picked.Codec} {picked.Fps}fps")}"
            + (state == Downloading.Running ? ": one is already under way" : here ? ": already here" : string.Empty));
        if (state != Downloading.Running && !here)
        {
            Keep(picked is null ? index.Fetch(found.Video, wanted) : index.Fetch(found.Video, picked, wanted), found.Item.Kind, found.Video);
        }

        return State(found.Video);
    }

    /// <summary>Stops the download of an item's video. What is already on the server stays.</summary>
    [HttpDelete("~/YouTube/admin/items/{itemId:guid}/download")]
    public async Task<ActionResult> StopItem(Guid itemId, CancellationToken cancellationToken)
    {
        if (Recording(itemId) is not { } found) return NotFound(new { detail = "that is not a YouTube recording the plugin lists" });
        DebugLog.Write("admin", $"{found.Video.Id}: stopping its download from its page");
        await downloader.StopAsync(found.Video.Id, cancellationToken).ConfigureAwait(false);
        return State(found.Video);
    }

    // it goes under the Downloaded folder of the administrator who asked (an API key has none)
    private void Keep(DownloadJob job, ItemKind kind, Video video)
    {
        if (Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var caller) && caller != Guid.Empty)
            history.Follow(job, new ItemId(kind, caller, video.Id), video);
    }

    /// <summary>The owner's settings for the button on a video's page, which offers nothing below the size set for it.</summary>
    private PlayPreferences OnItemPage(Guid owner)
    {
        var wanted = preferences(owner);
        return wanted with { Downloads = wanted.Downloads with { MinQuality = Plugin.Instance?.Configuration.DownloadMinHeight ?? 0 } };
    }

    private Listed? Known(string videoId)
        => YoutubeAddress.IsVideoId(videoId)
            ? index.All(accounts.GetUsers().Select(u => u.Id).ToHashSet()).FirstOrDefault(v => v.Video.Id == videoId)
            : null;

    /// <summary>The list to pick from. From the video's media info: YouTube is asked only when that does not say.</summary>
    private async Task<ActionResult> Options(Video video, PlayPreferences wanted, CancellationToken cancellationToken)
    {
        var problem = await checker.CheckNowAsync(video, cancellationToken).ConfigureAwait(false);
        // what was noted before still serves when YouTube cannot be asked now
        if (checks.Get(video.Id) is not { Downloads: { } all } check)
            return StatusCode(502, new { detail = problem ?? "what this video can be downloaded as is not known" });

        var rules = wanted.Downloads;
        var here = index.Download(video.Id).Files;
        var automatic = rules.Pick(all, index.Wanted(video.Id, wanted), wanted.Codecs);
        object Row(DownloadOption o) => new
        {
            o.Quality,
            o.Codec,
            o.Fps,
            o.HighFps,
            o.Hdr,
            o.Size,
            Downloaded = index.Has(video.Id, o),
            // one file for each quality: another of the same quality takes its place
            Replaces = index.Has(video.Id, o) ? null : here.Where(f => f.Quality == o.Quality)
                .Select(f => new { Codec = Codecs.Family(f.Codec), f.Fps }).FirstOrDefault(),
            Transcodes = !wanted.Codecs.Contains(o.Codec),
        };

        return Answer(new
        {
            Options = rules.Listed(all).Select(Row),
            Hidden = all.Count(o => !rules.Allows(o)),
            Automatic = automatic is null ? null : Row(automatic),
            check.At,
        });
    }

    /// <summary>The file picked from the list; else the answer that says why not. Only what the list offered can be asked for.</summary>
    private ActionResult? Pick(string videoId, DownloadRules rules, int? quality, string? codec, bool highFps, out DownloadOption? picked)
    {
        picked = checks.Get(videoId)?.Downloads?.FirstOrDefault(o => o.Quality == quality && o.Codec == codec && o.HighFps == highFps);
        if (picked is null) return UnprocessableEntity(new { detail = "that is not one of the formats of this video: open the list again" });
        return rules.Allows(picked) ? null : Conflict(new { detail = "the download settings do not allow that format" });
    }

    private (ItemId Item, Video Video)? Recording(Guid itemId)
    {
        var external = library.GetItemById(itemId)?.ExternalId;
        if (!salt.Known || ItemId.Parse(external) is not { IsVideo: true } id || external != id.External(salt.For(id.Owner))) return null;
        return catalog.Find(id) is { IsLive: false } video ? (id, video) : null;
    }

    private OkObjectResult State(Video video)
    {
        var download = index.Download(video.Id);
        var allowed = index.DownloadsAllowed;
        return Answer(new
        {
            State = download.State.ToString().ToLowerInvariant(),
            video.Title,
            download.Quality,
            download.Stage,
            download.Fraction,
            // also beside what is already here: the download of another quality that failed
            Error = download.Error ?? (download.State == Downloading.Yes ? downloader.Failure(video.Id) : null),
            Size = download.Files.Sum(f => f.Size),
            Files = download.Files.Select(f => new { f.Quality, Codec = Codecs.Family(f.Codec), f.Size, f.Fps }),
            CanDownload = allowed && download.State is Downloading.No or Downloading.Failed,
            Reason = allowed ? null : SwitchedOff,
        });
    }

    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private OkObjectResult Answer(object value) => Ok(JsonSerializer.SerializeToElement(value, Json));
}
