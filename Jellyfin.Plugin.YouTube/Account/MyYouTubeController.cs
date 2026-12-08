using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Account;

public sealed record AddCreator(string? Address);

public sealed record SearchRequest(string? Query);

/// <summary>A signed-in Jellyfin user's own list. Every route acts on the caller; none takes a user id.</summary>
[ApiController]
[Authorize]
[Route("YouTube/me")]
public sealed class MyYouTubeController(
    MyLibrary mine, SearchService searching, UserAccess access, UserStore users, ILibraryManager library, WebPlugins web, Branding branding,
    ItemSalt salt, VideoCatalog catalog, ChannelFollowing following, SearchStore searches) : ControllerBase
{
    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Whether the caller may use the plugin: the web page shows the entry in the user's settings only if so.</summary>
    [HttpGet("access")]
    public ActionResult Access()
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty)
            return BadRequest(new { detail = "sign in as a user (an API key follows nobody)" });
        return Ok(JsonSerializer.SerializeToElement(new { Allowed = access.Allowed(user) }, Json));
    }

    /// <summary>
    /// What Jellyfin Web adds to the page of a folder (see <c>hint.js</c>). <c>inside</c>: it is the YouTube folder or one
    /// of the caller's folders in it. Then <c>searchBox</c>: whether to show the box; <c>term</c>: the search whose folder
    /// it is, which can be deleted; <c>show</c>: whether to say where to follow creators, as they follow nobody.
    /// </summary>
    [HttpGet("page")]
    public ActionResult Page([FromQuery] Guid id)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty)
            return BadRequest(new { detail = "sign in as a user (an API key follows nobody)" });
        var channel = library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));
        var folder = id == channel ? null : Own(user, id);
        var video = id == channel || folder is not null || !access.Allowed(user) ? null : OwnVideo(user, id);
        var data = searches.Get(user);
        var inside = access.Allowed(user) && (id == channel || folder is not null);
        return Ok(JsonSerializer.SerializeToElement(
            new
            {
                Inside = inside,
                ChannelId = channel.ToString("N"),
                SearchBox = inside && (Plugin.Instance?.Configuration.WebSearchBox ?? true) && searching.Allowed(user),
                Term = inside && folder is { Id.Kind: ItemKind.SearchTerm } term ? term.Name : null,
                // on "Recent searches": the folders that can be deleted from their cards
                Searches = inside && folder is { Id.Kind: ItemKind.SearchFolder } ? Folders(user, data) : null,
                // on a video's page: whose it is, to follow
                Video = video is { Channel: { } by } ? new { Channel = by, Following = following.Follows(user, video) } : null,
                Show = id == channel && web.AccountRegistered && FollowsNobody(users, access, user),
            }, Json));
    }

    /// <summary>Follows the creator of one of the caller's videos.</summary>
    [HttpPost("items/{itemId:guid}/follow")]
    public Task<ActionResult> Follow(Guid itemId, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        var video = OwnVideo(user, itemId) ?? throw new Refusal(404, "there is no such video");
        await following.FollowAsync(user, video, cancellationToken).ConfigureAwait(false);
        return new { Following = true };
    });

    /// <summary>The video behind one of the caller's items; null for everything else.</summary>
    private Video? OwnVideo(Guid user, Guid item)
        => salt.Known && library.GetItemById(item) is { } found && ItemId.Parse(found.ExternalId) is { IsVideo: true } id
           && id.Owner == user && found.ExternalId == id.External(salt.For(user)) && catalog.Find(id) is { } video
            // a creator's list names its creator once, for all its videos
            ? video with { Channel = video.Channel ?? found.Studios.FirstOrDefault() }
            : null;

    private List<object> Folders(Guid user, SearchData data)
        => data.Searches.Select(s => (s.Term, Id: searching.FolderOf(user, s.Key))).Where(s => s.Id is not null)
            .Select(s => (object)new { Id = s.Id!.Value.ToString("N"), s.Term }).ToList();

    /// <summary>Deletes the search whose folder this is; <c>next</c> is the folder to go to then.</summary>
    [HttpDelete("searches/{folderId:guid}")]
    public Task<ActionResult> Forget(Guid folderId, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        if (Own(user, folderId) is not { Id.Kind: ItemKind.SearchTerm } folder
            || !await searching.ForgetAsync(user, folder.Id.Key, listed: true, cancellationToken).ConfigureAwait(false))
        {
            throw new Refusal(404, "there is no such search");
        }

        var next = searching.RecentFolder(user) ?? library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));
        return new { Next = next.ToString("N") };
    });

    /// <summary>The caller's folder behind an item; null for everything else.</summary>
    private (ItemId Id, string Name)? Own(Guid user, Guid item)
        => salt.Known && library.GetItemById(item) is { } found && ItemId.Parse(found.ExternalId) is { IsVideo: false } id
           && id.Owner == user && found.ExternalId == id.External(salt.For(user))
            ? (id, found.Name)
            : null;

    /// <summary>A damaged list is not an empty one: it says nothing about whom the user follows.</summary>
    public static bool FollowsNobody(UserStore users, UserAccess access, Guid user)
        => access.Allowed(user) && users.Followed(user).Count == 0 && !users.Damaged(user).HasFlag(UserParts.Creators) && !users.Global.Damaged;

    [HttpGet]
    public Task<ActionResult> Me() => AsCaller(user => Task.FromResult<object>(View(user, mine.Get(user))));

    [HttpPost("creators")]
    public Task<ActionResult> Add([FromBody] AddCreator request, CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.AddAsync(user, request.Address, cancellationToken).ConfigureAwait(false)));

    /// <summary>
    /// The search for channels: <c>added</c> names the channel a typed handle followed; else <c>channels</c> are those
    /// found, and which of them the caller follows.
    /// </summary>
    [HttpPost("creators/search")]
    public Task<ActionResult> FindCreators([FromBody] SearchRequest request, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        var (added, channels) = await mine.FindAsync(user, request.Query, searching.Allowed(user), cancellationToken).ConfigureAwait(false);
        var data = mine.Get(user);
        return new
        {
            Added = added,
            Channels = channels.Select(h => new { h.ChannelId, h.Title, h.Handle, h.Thumbnail, h.Followers, h.Description, Following = data.Follows(h.ChannelId) }).ToList(),
            Me = View(user, data),
        };
    });

    [HttpDelete("creators/{channelId}")]
    public Task<ActionResult> Remove(string channelId, CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.RemoveAsync(user, channelId, cancellationToken).ConfigureAwait(false)));

    [HttpPost("search")]
    public Task<ActionResult> Search([FromBody] SearchRequest request, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        var opened = await searching.SaveAsync(user, request.Query, cancellationToken).ConfigureAwait(false);
        return View(user, mine.Get(user), opened);
    });

    [HttpDelete("search")]
    public Task<ActionResult> ClearSearch([FromQuery] bool keepFavourites, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        await searching.ClearAsync(user, cancellationToken, keepFavourites).ConfigureAwait(false);
        return View(user, mine.Get(user));
    });

    private object View(Guid user, UserData data, Opened? opened = null) => new
    {
        // where the search just made leads
        Opened = opened is null ? null : new { FolderId = opened.FolderId?.ToString("N"), ItemId = opened.ItemId?.ToString("N") },
        mine.Limit,
        // what the collection is called, for telling where things went
        Collection = branding.Name,
        Search = searching.View(user),
        Creators = data.Creators.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(c => new { c.ChannelId, c.Title, c.Thumbnail, Status = mine.Status(c.ChannelId) }).ToList(),
    };

    private async Task<ActionResult> AsCaller(Func<Guid, Task<object>> act)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty)
            return BadRequest(new { detail = "sign in as a user (an API key follows nobody)" });
        if (!access.Allowed(user)) return StatusCode(403, new { detail = "you have not been given access to YouTube on this server" });
        try
        {
            return Ok(JsonSerializer.SerializeToElement(await act(user).ConfigureAwait(false), Json));
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }
    }
}
