using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube;

/// <summary>Serves the script the web page loads. Anonymous, like the rest of Jellyfin Web's static files.</summary>
[ApiController]
[AllowAnonymous]
[Route("YouTube")]
public sealed class WebAssetsController : ControllerBase
{
    [HttpGet("account.js")]
    public ActionResult Account()
    {
        var stream = typeof(WebAssetsController).Assembly.GetManifestResourceStream("YouTube.account.js");
        if (stream is null) return NotFound();
        Response.Headers.CacheControl = "no-cache";
        return File(stream, "text/javascript; charset=utf-8");
    }
}
