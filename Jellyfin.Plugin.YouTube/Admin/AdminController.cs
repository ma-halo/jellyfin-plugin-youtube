using System.Globalization;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Admin;

/// <summary>What an administrator may set for one user; a null leaves the server's setting.</summary>
public sealed record UserSettings(bool SearchBlocked, int? MinQuality, bool? PreferDownload, bool ChooseQuality = false);

/// <summary>Whether a channel for everyone is kept but hidden.</summary>
public sealed record ChannelSettings(bool Disabled);

/// <summary>How many of a channel's newest videos are downloaded; null leaves the server's setting.</summary>
public sealed record ChannelDownloadCount(int? Count);

/// <summary>Whether a user is among those let in while the server lets in only selected users.</summary>
public sealed record UserAccessRequest(bool Allowed);

/// <summary>
/// For administrators: the state of yt-dlp and installing it, the downloaded videos, the channels for everyone, and each
/// user's YouTube settings.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("YouTube/admin")]
public sealed class AdminController(
    Tools tools, UserStore users, CreatorFeeds feeds, SyncService sync, IUserManager accounts, MyLibrary library,
    SearchStore searches, SearchService searching, DownloadStore downloads, Downloader downloader, ProxyStore proxies, CookieStore cookies,
    DamagedFiles damaged, UserAccess access, ChannelAccess channelAccess, WebPlugins web, IPluginManager plugins, Branding branding,
    AutoDownloads automatic)
    : ControllerBase
{
    private static readonly int[] Qualities = [360, 480, 720, 1080, 1440, 2160, 4320];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [HttpGet("status")]
    public async Task<ActionResult> Status(CancellationToken cancellationToken)
    {
        var everyone = users.All();
        var followed = everyone.Values.SelectMany(u => u.Creators).Concat(users.Global.Enabled).DistinctBy(c => c.ChannelId).ToList();
        // the page that asks this saves the folder's name, and checks that it exists
        downloads.MakeOwn();
        var stored = downloads.All();
        return Answer(new
        {
            YtDlp = await tools.StateAsync(tools.YtDlpPath, cancellationToken).ConfigureAwait(false),
            Deno = await tools.StateAsync(tools.DenoPath, cancellationToken).ConfigureAwait(false),
            tools.Installing,
            Users = everyone.Count(u => u.Value.Creators.Count > 0),
            Creators = followed.Count,
            Log = DebugLog.Today,
            Web = web.Check(WebPlugins.Installed(plugins)),
            TakenNames = branding.Taken(),
            Network = new
            {
                Proxies = proxies.All().Count, ProxiesFailed = proxies.All().Count(p => p.Health.Failed),
                Cookies = cookies.All().Count, CookiesFailed = cookies.All().Count(c => c.Health.Failed),
                Blocked = proxies.Configured && proxies.Pick() is null,
                ProxiesDamaged = proxies.Broken.Count,
            },
            Downloads = new { stored.Count, Bytes = stored.Sum(d => d.Size), Running = downloader.Running.Count, Folder = downloads.Folder },
            Problems = followed.Select(c => new { c.Title, feeds.Peek(c.ChannelId)?.Error }).Where(p => p.Error is not null),
        });
    }

    /// <summary>Downloads yt-dlp and Deno, or brings the installed copies up to date.</summary>
    [HttpPost("tools")]
    public async Task<ActionResult> Install(CancellationToken cancellationToken)
    {
        try
        {
            await tools.InstallAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ToolError error)
        {
            return StatusCode(502, new { detail = error.Message });
        }

        sync.Wake();
        return await Status(cancellationToken).ConfigureAwait(false);
    }

    // ── damaged files ───────────────────────────────────────────────────────

    [HttpGet("damaged")]
    public ActionResult Damaged()
        => Answer(damaged.All(id => accounts.GetUserById(id)?.Username));

    /// <summary>Puts the spare copy in a damaged file's place.</summary>
    [HttpPost("damaged/restore")]
    public ActionResult RestoreDamaged([FromQuery] string file)
        => damaged.Restore(file) ? Damaged() : NotFound(new { detail = "that is not a damaged file with a copy that can be used" });

    /// <summary>Deletes one of the damaged files, so that what it held can be made anew.</summary>
    [HttpDelete("damaged")]
    public ActionResult DeleteDamaged([FromQuery] string file)
        => damaged.Delete(file) ? Damaged() : NotFound(new { detail = "that is not a damaged file" });

    // ── channels for everyone ───────────────────────────────────────────────

    [HttpGet("channels")]
    public ActionResult Channels() => Answer(new
    {
        users.Global.Damaged,
        DefaultDownload = Plugin.Instance?.Configuration.AutoDownloadCount ?? 0,
        DownloadsAllowed = Plugin.Instance?.Configuration.AllowDownloads ?? true,
        Channels = users.Global.All().OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(c => new
            {
                c.ChannelId, c.Title, c.Thumbnail, c.Disabled, c.Download, Status = library.Status(c.ChannelId),
                Automatic = automatic.Of(c),
            }).ToList(),
    });

    [HttpPost("channels")]
    public Task<ActionResult> AddChannel([FromBody] AddCreator request, CancellationToken cancellationToken)
        => ForEveryone(() => library.AddForEveryoneAsync(request.Address, cancellationToken));

    [HttpPut("channels/{channelId}")]
    public Task<ActionResult> SetChannel(string channelId, [FromBody] ChannelSettings wanted)
        => ForEveryone(() =>
        {
            library.DisableForEveryone(channelId, wanted.Disabled);
            return Task.CompletedTask;
        });

    [HttpPut("channels/{channelId}/downloads")]
    public Task<ActionResult> SetChannelDownloads(string channelId, [FromBody] ChannelDownloadCount wanted)
        => ForEveryone(() =>
        {
            library.DownloadForEveryone(channelId, wanted.Count);
            return Task.CompletedTask;
        });

    [HttpDelete("channels/{channelId}")]
    public Task<ActionResult> RemoveChannel(string channelId)
        => ForEveryone(() =>
        {
            library.RemoveForEveryone(channelId);
            return Task.CompletedTask;
        });

    /// <summary>Changes the channels for everyone and answers with the list as it is then.</summary>
    private async Task<ActionResult> ForEveryone(Func<Task> act)
    {
        try
        {
            await act().ConfigureAwait(false);
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }

        return Channels();
    }

    // ── users ───────────────────────────────────────────────────────────────

    [HttpGet("users")]
    public ActionResult Users()
        => Answer(accounts.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(u => Row(u)).ToList());

    [HttpGet("users/{userId:guid}")]
    public Task<ActionResult> Details(Guid userId) => For(userId, _ => Task.CompletedTask);

    [HttpPost("users/{userId:guid}/creators")]
    public Task<ActionResult> Add(Guid userId, [FromBody] AddCreator request, CancellationToken cancellationToken)
        => For(userId, user => library.AddAsync(user, request.Address, cancellationToken));

    [HttpDelete("users/{userId:guid}/creators/{channelId}")]
    public Task<ActionResult> Remove(Guid userId, string channelId, CancellationToken cancellationToken)
        => For(userId, user => library.RemoveAsync(user, channelId, cancellationToken));

    [HttpDelete("users/{userId:guid}/search")]
    public Task<ActionResult> ClearSearch(Guid userId, CancellationToken cancellationToken)
        => For(userId, user => searching.ClearAsync(user, cancellationToken));

    [HttpPut("users/{userId:guid}/settings")]
    public Task<ActionResult> Set(Guid userId, [FromBody] UserSettings wanted, CancellationToken cancellationToken) => For(userId, user =>
    {
        if (wanted.MinQuality is { } quality && !Qualities.Contains(quality)) throw new Refusal(422, "that is not one of the qualities offered");
        DebugLog.Write("admin", $"settings for {DebugLog.User(user)}: search blocked={wanted.SearchBlocked}, minimum quality={wanted.MinQuality?.ToString(CultureInfo.InvariantCulture) ?? "server's"}, prefers download={wanted.PreferDownload?.ToString() ?? "server's"}, chooses the quality of downloads={wanted.ChooseQuality}");
        // whether they are let in is set apart from these, and stays as it is
        return users.UpdateAsync(user, data => data with
        {
            Preferences = Tidy((data.Preferences ?? UserPreferences.Default) with
            {
                SearchBlocked = wanted.SearchBlocked, MinQuality = wanted.MinQuality, PreferDownload = wanted.PreferDownload,
                ChooseQuality = wanted.ChooseQuality,
            }),
        }, cancellationToken);
    });

    [HttpPut("users/{userId:guid}/access")]
    public Task<ActionResult> SetAccess(Guid userId, [FromBody] UserAccessRequest wanted, CancellationToken cancellationToken) => For(userId, async user =>
    {
        DebugLog.Write("admin", $"access for {DebugLog.User(user)}: {(wanted.Allowed ? "let in" : "not let in")} while only selected users are");
        await users.UpdateAsync(user, data => data with
        {
            Preferences = Tidy((data.Preferences ?? UserPreferences.Default) with { AccessGranted = wanted.Allowed }),
        }, cancellationToken).ConfigureAwait(false);
        // the YouTube channel is ticked or unticked in the user's account to match
        await channelAccess.ReconcileUserAsync(user, cancellationToken).ConfigureAwait(false);
    });

    /// <summary>Preferences that say nothing are not stored.</summary>
    private static UserPreferences? Tidy(UserPreferences preferences) => preferences == UserPreferences.Default ? null : preferences;

    // ── downloads ───────────────────────────────────────────────────────────

    [HttpGet("downloads")]
    public ActionResult Downloaded() => Answer(new
    {
        Running = downloader.Running.Select(j => new { j.VideoId, j.Title, j.Quality, j.Stage, j.Fraction }),
        Videos = downloads.All().Select(d => new { d.VideoId, d.Title, d.Quality, d.Codec, d.Size, d.DownloadedAt, d.UsedAt }),
    });

    /// <summary>Stops a download, or removes a downloaded video.</summary>
    [HttpDelete("downloads/{videoId}")]
    public ActionResult Delete(string videoId)
    {
        if (!YoutubeAddress.IsVideoId(videoId)) return NotFound();
        DebugLog.Write("admin", $"{videoId}: removing its downloads");
        downloader.Stop(videoId);
        downloads.Delete(videoId);
        return Downloaded();
    }

    private object Row(User account, bool details = false)
    {
        var data = users.Get(account.Id);
        var search = searches.Get(account.Id);
        return new
        {
            Id = account.Id.ToString("N"),
            Name = account.Username,
            Creators = data.Creators.Count,
            Damaged = users.Damaged(account.Id) != UserParts.None || searches.Damaged(account.Id),
            SearchBlocked = data.Preferences?.SearchBlocked == true,
            Access = access.Everyone || data.Preferences?.AccessGranted == true,
            AccessGranted = data.Preferences?.AccessGranted == true,
            SearchResults = search.Videos.Select(v => v.Id).Distinct().Count(),
            data.Preferences?.MinQuality,
            data.Preferences?.PreferDownload,
            ChooseQuality = data.Preferences?.ChooseQuality == true,
            Following = !details ? null : data.Creators.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .Select(c => new { c.ChannelId, c.Title, c.Thumbnail, Status = library.Status(c.ChannelId) }).ToList(),
            Limit = library.Limit,
        };
    }

    /// <summary>Does something for a user of this server and answers with how they stand afterwards.</summary>
    private async Task<ActionResult> For(Guid userId, Func<Guid, Task> act)
    {
        if (accounts.GetUserById(userId) is not { } account) return NotFound(new { detail = "no such user" });
        try
        {
            await act(userId).ConfigureAwait(false);
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }

        return Answer(Row(account, details: true));
    }

    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private OkObjectResult Answer(object value) => Ok(JsonSerializer.SerializeToElement(value, Json));
}
