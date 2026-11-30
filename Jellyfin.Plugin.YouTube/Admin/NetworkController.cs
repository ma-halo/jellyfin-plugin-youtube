using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Admin;

public sealed record CookieForm(string? Name, string? Content, bool? Enabled);

public sealed record Order(string[]? Ids);

/// <summary>
/// For administrators: the proxies and cookie sets everyone's requests to YouTube go through. Cookies are only ever
/// taken in, never handed out; of a proxy's password only whether there is one.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("YouTube/admin/network")]
public sealed class NetworkController(ProxyStore proxies, CookieStore cookies, IProxyCheck check, IYtDlp ytdlp, PluginFolder folder) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [HttpGet]
    public ActionResult All() => Answer();

    [HttpPost("proxies")]
    public Task<ActionResult> AddProxy([FromBody] ProxyForm form) => Do(() =>
    {
        var added = proxies.Add(form);
        DebugLog.Write("admin", $"added proxy '{added.Name}' ({added.Address})");
    });

    [HttpPut("proxies/{id}")]
    public Task<ActionResult> ChangeProxy(string id, [FromBody] ProxyForm form) => Do(() =>
    {
        var changed = proxies.Change(id, form);
        DebugLog.Write("admin", $"changed proxy '{changed.Name}' ({changed.Address}), on={changed.Enabled}");
    });

    [HttpDelete("proxies/{id}")]
    public Task<ActionResult> RemoveProxy(string id) => Do(() =>
    {
        if (!proxies.Remove(id)) throw new Refusal(404, "no such proxy");
        DebugLog.Write("admin", "removed a proxy");
    });

    [HttpPut("proxies/order")]
    public Task<ActionResult> OrderProxies([FromBody] Order order) => Do(() => proxies.Reorder(order.Ids ?? []));

    /// <summary>Tries the proxy now: one that answers is usable again, one that does not is marked failed.</summary>
    [HttpPost("proxies/{id}/test")]
    public async Task<ActionResult> TestProxy(string id, CancellationToken cancellationToken)
    {
        if (proxies.Get(id) is not { } proxy) return NotFound(new { detail = "no such proxy" });
        var problem = await check.ProblemAsync(proxy, cancellationToken).ConfigureAwait(false);
        if (problem is null) proxies.Clear(id, worked: true);
        else proxies.Fail(id, problem);
        return Answer(new { Works = problem is null, Message = problem ?? "YouTube answers through this proxy" });
    }

    [HttpPost("cookies")]
    public Task<ActionResult> AddCookies([FromBody] CookieForm form) => Do(() =>
    {
        var added = cookies.Add(form.Name, form.Content);
        DebugLog.Write("admin", $"added cookies '{added.Name}': {added.Info.Cookies} cookie(s), signed in={added.Info.SignedIn}");
    });

    [HttpPut("cookies/{id}")]
    public Task<ActionResult> ChangeCookies(string id, [FromBody] CookieForm form) => Do(() =>
    {
        var changed = cookies.Change(id, form.Name, form.Content, form.Enabled);
        DebugLog.Write("admin", $"changed cookies '{changed.Name}', replaced={!string.IsNullOrWhiteSpace(form.Content)}, on={changed.Enabled}");
    });

    [HttpDelete("cookies/{id}")]
    public Task<ActionResult> RemoveCookies(string id) => Do(() =>
    {
        if (!cookies.Remove(id)) throw new Refusal(404, "no such cookie set");
        DebugLog.Write("admin", "removed a cookie set");
    });

    [HttpPut("cookies/order")]
    public Task<ActionResult> OrderCookies([FromBody] Order order) => Do(() => cookies.Reorder(order.Ids ?? []));

    /// <summary>Asks YouTube whether it takes the cookies as a signed-in account.</summary>
    [HttpPost("cookies/{id}/test")]
    public async Task<ActionResult> TestCookies(string id, CancellationToken cancellationToken)
    {
        try
        {
            var test = await ytdlp.TestCookieAsync(id, cancellationToken).ConfigureAwait(false);
            return Answer(new { test.Works, test.Conclusive, test.Message });
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }
    }

    private Task<ActionResult> Do(Action change)
    {
        try
        {
            change();
        }
        catch (Refusal refusal)
        {
            return Task.FromResult<ActionResult>(StatusCode(refusal.Status, new { detail = refusal.Message }));
        }

        return Task.FromResult<ActionResult>(Answer());
    }

    private OkObjectResult Answer(object? test = null) => Ok(JsonSerializer.SerializeToElement(new
    {
        ProxyStore.Schemes,
        Proxies = proxies.All().Select(p => new
        {
            p.Id, p.Name, p.Scheme, p.Host, p.Port, p.Username, HasPassword = !string.IsNullOrEmpty(p.Password), p.Enabled,
            State = State(p, proxies.Resting(p)), p.Health.Problem, p.Health.ProblemAt, p.Health.WorkedAt, p.Health.RestingUntil,
        }),
        Cookies = cookies.All().Select(c => new
        {
            c.Id, c.Name, c.Enabled, State = State(c, cookies.Resting(c)), c.Health.Problem, c.Health.ProblemAt, c.Health.WorkedAt, c.Health.RestingUntil,
            Count = c.Info.Cookies, c.Info.SignedIn, c.Info.Expires, c.ChangedAt,
        }),
        Blocked = proxies.Configured && proxies.Pick() is null,
        BrokenProxies = proxies.Broken.Select(Broken),
        BrokenCookies = cookies.Broken.Select(Broken),
        Test = test,
    }, Json));

    // named as the list of damaged files names them, which is how one is deleted
    private object Broken(DamagedFile file)
        => new { File = Path.GetRelativePath(folder.Root, file.Path).Replace('\\', '/'), file.Problem, CopyFrom = folder.CopyOf(file.Path) };

    private static string State(IRouteEntry entry, bool resting)
        => !entry.Enabled ? "off" : entry.Health.Failed ? "failed" : resting ? "resting" : entry.Health.WorkedAt is not null ? "ok" : "untried";
}
