using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>
/// Which of our videos are paused, from what players report to Jellyfin. The stream addresses are asked by Jellyfin's
/// ffmpeg, which carries on while the player is paused; this is how the downloading stops with it. What is watched is
/// passed on to the history.
/// </summary>
public sealed class PlaybackWatcher(ISessionManager sessions, DownloadStore? downloads = null, IPlayLog? log = null) : IHostedService
{
    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(2);   // players report every few seconds, paused or not
    private readonly ConcurrentDictionary<string, (Guid Owner, string VideoId, bool Paused, DateTimeOffset At)> _plays = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart += OnProgress;
        sessions.PlaybackProgress += OnProgress;
        sessions.PlaybackStopped += OnStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart -= OnProgress;
        sessions.PlaybackProgress -= OnProgress;
        sessions.PlaybackStopped -= OnStopped;
        return Task.CompletedTask;
    }

    /// <summary>Somebody is playing this and every one of them has paused. Unknown counts as playing.</summary>
    public bool IsPaused(Guid owner, string videoId)
    {
        var any = false;
        foreach (var play in _plays.Values)
        {
            if (play.Owner != owner || play.VideoId != videoId || DateTimeOffset.UtcNow - play.At > Silence) continue;
            if (!play.Paused) return false;
            any = true;
        }

        return any;
    }

    public void Report(string play, Guid owner, string videoId, bool paused)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _plays)
        {
            if (now - value.At > Silence) _plays.TryRemove(key, out _);
        }

        _plays[play] = (owner, videoId, paused, now);
    }

    public void Forget(string play) => _plays.TryRemove(play, out _);

    private static string? Key(PlaybackProgressEventArgs e) => e.PlaySessionId ?? e.DeviceId;

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // another channel's ids do not parse as ours: ours carry a secret-derived salt in a form of our own
        if (Key(e) is { } key && ItemId.Parse(e.Item?.ExternalId) is { Kind: ItemKind.Recording or ItemKind.SearchResult or ItemKind.FoundResult } id)
        {
            Report(key, id.Owner, id.Key, e.IsPaused);
            downloads?.Touch(id.Key);
        }

        Note(e);
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (Key(e) is { } key) Forget(key);
        Note(e);
    }

    private void Note(PlaybackProgressEventArgs e)
    {
        if (ItemId.Parse(e.Item?.ExternalId) is { IsVideo: true } id) log?.Played(id, TimeSpan.FromTicks(e.PlaybackPositionTicks ?? 0));
    }
}
