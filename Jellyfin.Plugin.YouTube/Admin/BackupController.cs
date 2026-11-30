using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Admin;

/// <summary>For administrators: the plugin's backup as a file, and taking one in.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("YouTube/admin/backup")]
public sealed class BackupController(Backup backup) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [HttpGet("parts")]
    public ActionResult Parts() => Answer(backup.Summary());

    /// <summary>The backup of the chosen parts (a comma separated list; all when left out). It holds secrets.</summary>
    [HttpGet]
    public ActionResult Export([FromQuery] string? parts)
    {
        try
        {
            var file = backup.Export(Backup.Chosen(parts), DateTimeOffset.UtcNow);
            Response.Headers.CacheControl = "no-store";
            return Content(file, "application/json");
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }
    }

    /// <summary>
    /// The body is a backup. <c>existing</c> is "keep" (default) or "replace"; with <c>dryRun</c> the answer says what
    /// would happen and nothing changes.
    /// </summary>
    [HttpPost("import")]
    [RequestSizeLimit(20_000_000)]
    public async Task<ActionResult> Import(
        [FromBody] JsonElement file, [FromQuery] string? parts, [FromQuery] string? existing, [FromQuery] bool dryRun, CancellationToken cancellationToken)
    {
        if (existing is not (null or "keep" or "replace")) return StatusCode(422, new { detail = "existing is \"keep\" or \"replace\"" });
        try
        {
            return Answer(await backup.ImportAsync(file, Backup.Chosen(parts), existing == "replace", dryRun, cancellationToken).ConfigureAwait(false));
        }
        catch (Refusal refusal)
        {
            return StatusCode(refusal.Status, new { detail = refusal.Message });
        }
    }

    // Written out as elements: the server's JSON settings would otherwise change the casing the page reads
    private OkObjectResult Answer(object value) => Ok(JsonSerializer.SerializeToElement(value, Json));
}
