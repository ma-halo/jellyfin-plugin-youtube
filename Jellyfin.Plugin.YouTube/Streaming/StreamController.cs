using System.Globalization;
using System.Net;
using System.Text;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>
/// The streams Jellyfin's own ffmpeg and ffprobe read. They carry no login, so they answer this machine only, and only
/// for an address signed by this server (<see cref="Tickets"/>). Players never come here: they get Jellyfin's streams.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("YouTube/stream/{ticket}")]
public sealed class StreamController(Tickets tickets, StreamService streams) : ControllerBase
{
    private const string Playlist = "application/vnd.apple.mpegurl";

    [HttpGet("master.m3u8")]
    public Task<ActionResult> Master(string ticket, CancellationToken cancellationToken) => Allowed(ticket, async t =>
        Content(await streams.MasterAsync(t, cancellationToken).ConfigureAwait(false), Playlist));

    /// <summary>A recording as one MP4, any part of it. Jellyfin passes it on to players that can take it as it is.</summary>
    [HttpGet("video.mp4")]
    [HttpHead("video.mp4")]
    public Task<ActionResult> Video(string ticket, CancellationToken cancellationToken) => Allowed(ticket, async t =>
    {
        var file = await streams.FileAsync(t.VideoId, cancellationToken).ConfigureAwait(false);
        Response.Headers.AcceptRanges = "bytes";
        var asked = ByteRange.Parse(Request.Headers.Range, file.Length);
        if (asked is { Satisfiable: false })
        {
            Response.Headers.ContentRange = $"bytes */{file.Length}";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        var (from, to) = asked is { } r ? (r.From, r.To) : (0, file.Length);
        DebugLog.Write("serve", $"{t.VideoId}: {Request.Method} bytes {from}-{to - 1} of {file.Length} for {DebugLog.User(t.Owner)}");
        Response.StatusCode = asked is null ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent;
        if (asked is not null) Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes {from}-{to - 1}/{file.Length}");
        Response.ContentType = "video/mp4";
        Response.ContentLength = to - from;
        if (HttpMethods.IsHead(Request.Method)) return new EmptyResult();
        // a reader that is paused, or being paced, takes nothing for a long while: that is not a dead connection
        if (HttpContext.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
        // Jellyfin's ffmpeg would read the whole video at once; everything else asks at the pace of its player
        var paced = Request.Headers.UserAgent.ToString().StartsWith("Lavf", StringComparison.Ordinal);
        await streams.WriteAsync(t, file, from, to, Response.Body, paced, cancellationToken).ConfigureAwait(false);
        return new EmptyResult();
    });

    /// <summary>Asked by Jellyfin itself, when a player picks these subtitles.</summary>
    [HttpGet("subtitles/{key}.srt")]
    public Task<ActionResult> Subtitle(string ticket, string key, CancellationToken cancellationToken) => Allowed(ticket, async t =>
        Content(await streams.SubtitleAsync(t, key, cancellationToken).ConfigureAwait(false), "application/x-subrip", Encoding.UTF8));

    [HttpGet("{session}/{track}.m3u8")]
    public Task<ActionResult> Media(string ticket, string session, string track, CancellationToken cancellationToken) => Allowed(ticket, async t =>
        Content(await streams.PlaylistAsync(t, track, cancellationToken).ConfigureAwait(false), Playlist));

    [HttpGet("{session}/{track}/{file}")]
    public Task<ActionResult> Segment(string ticket, string session, string track, string file, CancellationToken cancellationToken) => Allowed(ticket, async t =>
    {
        if (!IsSession(session)) return NotFound();
        long? number = null;
        if (file != "init.mp4")
        {
            if (!long.TryParse(file.AsSpan(0, Math.Max(0, file.IndexOf('.', StringComparison.Ordinal))), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                return NotFound();
            number = n;
        }

        using var upstream = await streams.SegmentAsync(t, session, track, number, cancellationToken).ConfigureAwait(false);
        Response.ContentType = Path.GetExtension(file) switch { ".ts" => "video/mp2t", ".aac" => "audio/aac", _ => "video/mp4" };
        Response.ContentLength = upstream.Content.Headers.ContentLength;
        await upstream.Content.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
        return new EmptyResult();
    });

    private static bool IsSession(string text) => text.Length == 16 && text.All(char.IsAsciiHexDigitLower);

    /// <summary>A request from this machine itself, not one a proxy on it passed on.</summary>
    public static bool IsLocal(IPAddress? remote, IHeaderDictionary headers)
        => remote is not null && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)
            && !headers.ContainsKey("X-Forwarded-For") && !headers.ContainsKey("Forwarded") && !headers.ContainsKey("X-Real-IP");

    private async Task<ActionResult> Allowed(string text, Func<Ticket, Task<ActionResult>> serve)
    {
        Response.Headers.CacheControl = "no-store";
        if (!IsLocal(HttpContext.Connection.RemoteIpAddress, Request.Headers) || tickets.Read(text) is not { } ticket)
        {
            DebugLog.Write("serve", "refused a stream request: it did not come from this machine, or its signature is not ours");
            return NotFound();
        }

        try
        {
            return await serve(ticket).ConfigureAwait(false);
        }
        catch (StreamError error)
        {
            DebugLog.Write("serve", $"{ticket.VideoId}: answered {error.Status}: {error.Message}");
            return Response.HasStarted ? new EmptyResult() : StatusCode(error.Status, error.Message);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or HttpRequestException)
        {
            // the player left, or a segment broke off half way: ending the connection short is what tells ffmpeg to ask again
            HttpContext.Abort();
            return new EmptyResult();
        }
    }
}
