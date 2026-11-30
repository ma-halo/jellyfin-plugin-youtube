using System.Text.Json;
using Jellyfin.Plugin.YouTube.Google;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Account;

public sealed record AddCreator(string? Address);

public sealed record Follows(string[]? ChannelIds);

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

    [HttpPost("google/signin")]
    public Task<ActionResult> SignIn(CancellationToken cancellationToken)
        => AsCaller(async user => await mine.StartSignInAsync(user, cancellationToken).ConfigureAwait(false));

    [HttpPost("google/poll")]
    public Task<ActionResult> Poll(CancellationToken cancellationToken) => AsCaller(async user =>
    {
        var state = await mine.PollSignInAsync(user, cancellationToken).ConfigureAwait(false);
        return new { State = state.ToString().ToLowerInvariant(), Me = state == PollState.Connected ? View(user, mine.Get(user)) : null };
    });

    [HttpPost("google/refresh")]
    public Task<ActionResult> Refresh(CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.RefreshSubscriptionsAsync(user, cancellationToken).ConfigureAwait(false)));

    [HttpPut("google/follow")]
    public Task<ActionResult> Follow([FromBody] Follows request, CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.FollowSubscriptionsAsync(user, request.ChannelIds ?? [], cancellationToken).ConfigureAwait(false)));

    [HttpDelete("google")]
    public Task<ActionResult> Disconnect(CancellationToken cancellationToken)
        => AsCaller(async user => View(user, await mine.DisconnectAsync(user, cancellationToken).ConfigureAwait(false)));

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
            .Select(c => new { c.ChannelId, c.Title, c.Thumbnail, c.FromGoogle, Status = mine.Status(c.ChannelId) }).ToList(),
        Google = new
        {
            Available = mine.GoogleAvailable,
            Connected = data.Google is not null,
            data.Google?.AccountName,
            // a creator chosen earlier stays listed after an unsubscribe: leaving it out would drop it at the next save
            Subscriptions = data.Google is null ? [] : data.Google.Subscriptions
                .Concat(data.Creators.Where(c => c.FromGoogle && data.Google.Subscriptions.All(s => s.ChannelId != c.ChannelId))
                    .Select(c => new Subscription(c.ChannelId, c.Title, c.Thumbnail)))
                .Select(s => new { s.ChannelId, s.Title, s.Thumbnail, Followed = data.Follows(s.ChannelId) }).ToList(),
        },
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
        catch (GoogleError error)
        {
            return StatusCode(error.SignInAgain ? 409 : 502, new { detail = error.Message });
        }
    }
}
