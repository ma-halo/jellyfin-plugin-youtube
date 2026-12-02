using System.Text.Json;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Account;

public sealed record AddCreator(string? Address);

public sealed record SearchRequest(string? Query);

/// <summary>A signed-in Jellyfin user's own list. Every route acts on the caller; none takes a user id.</summary>
[ApiController]
[Authorize]
[Route("YouTube/me")]
public sealed class MyYouTubeController(MyLibrary mine, SearchService searching) : ControllerBase
{
    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [HttpGet]
    public Task<ActionResult> Me() => AsCaller(user => Task.FromResult<object>(View(user, mine.Get(user))));

    [HttpPost("creators")]
    public Task<ActionResult> Add([FromBody] AddCreator request, CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.AddAsync(user, request.Address, cancellationToken).ConfigureAwait(false)));

    [HttpDelete("creators/{channelId}")]
    public Task<ActionResult> Remove(string channelId, CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.RemoveAsync(user, channelId, cancellationToken).ConfigureAwait(false)));

    [HttpPost("search")]
    public Task<ActionResult> Search([FromBody] SearchRequest request, CancellationToken cancellationToken) => AsCaller(async user =>
    {
        await searching.SaveAsync(user, request.Query, cancellationToken).ConfigureAwait(false);
        return View(user, mine.Get(user));
    });

    [HttpDelete("search")]
    public Task<ActionResult> ClearSearch(CancellationToken cancellationToken) => AsCaller(async user =>
    {
        await searching.ClearAsync(user, cancellationToken).ConfigureAwait(false);
        return View(user, mine.Get(user));
    });

    private object View(Guid user, UserData data) => new
    {
        mine.Limit,
        Search = searching.View(user),
        Creators = data.Creators.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .Select(c => new { c.ChannelId, c.Title, c.Thumbnail, Status = mine.Status(c.ChannelId) }).ToList(),
    };

    private async Task<ActionResult> AsCaller(Func<Guid, Task<object>> act)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty)
            return BadRequest(new { detail = "sign in as a user (an API key follows nobody)" });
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
