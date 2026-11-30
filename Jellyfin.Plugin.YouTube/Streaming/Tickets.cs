using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Streaming;

public sealed record Ticket(Guid Owner, string VideoId, bool Live);

/// <summary>
/// What stands for a login on the stream addresses, which Jellyfin's ffmpeg asks without one: the user, the video and a
/// signature only this server can make. Nothing is stored, so addresses survive a restart.
/// </summary>
public sealed class Tickets(byte[] secret)
{
    private string Sign(string body)
        => Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes("stream|" + body)))[..32];

    public string Make(Ticket ticket)
    {
        if (!YoutubeAddress.IsVideoId(ticket.VideoId)) throw new ArgumentException("not a video id", nameof(ticket));
        var body = $"{ticket.Owner:N}.{ticket.VideoId}.{(ticket.Live ? 'l' : 'v')}";
        return body + "." + Sign(body);
    }

    public Ticket? Read(string? text)
    {
        if (text?.Split('.') is not [var owner, var video, var kind, var signature]) return null;
        if (!Guid.TryParseExact(owner, "N", out var user) || !YoutubeAddress.IsVideoId(video) || kind is not ("l" or "v")) return null;
        var expected = Sign($"{owner}.{video}.{kind}");
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.UTF8.GetBytes(signature))
            ? new Ticket(user, video, kind == "l")
            : null;
    }
}
