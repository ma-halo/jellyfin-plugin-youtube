using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// What a creator had at the last look: the Videos tab and the Live tab. A tab is null until it has been read once,
/// and keeps its last good answer when a later read fails.
/// </summary>
public sealed record Feed(
    string ChannelId, string? Title, string? Avatar, IReadOnlyList<Video>? Videos, IReadOnlyList<Video>? Streams,
    DateTimeOffset VideosAt, DateTimeOffset StreamsAt, string? Error)
{
    [JsonIgnore]
    public bool Complete => Videos is not null && Streams is not null;

    [JsonIgnore]
    public IEnumerable<Video> Live => (Streams ?? []).Where(v => v.IsLive);

    /// <summary>Uploads and finished streams together, newest first.</summary>
    [JsonIgnore]
    public IEnumerable<Video> Recordings => (Videos ?? []).Concat(Streams ?? []).Where(v => v.IsRecording)
        .DistinctBy(v => v.Id).OrderByDescending(v => v.Published ?? DateTimeOffset.MinValue);

    public Video? Find(string videoId) => (Streams ?? []).Concat(Videos ?? []).FirstOrDefault(v => v.Id == videoId);
}

/// <summary>Every followed creator's feed, shared between the users who follow them (it is all public).</summary>
public sealed class CreatorFeeds(PluginFolder folder, IYtDlp ytdlp, ILogger<CreatorFeeds> logger)
{
    private readonly ConcurrentDictionary<string, Feed?> _feeds = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reading = new();
    private readonly ConcurrentDictionary<string, long> _revisions = new();

    private string File(string channelId) => YoutubeAddress.IsChannelId(channelId)
        ? Path.Combine(folder.Feeds, channelId + ".json")
        : throw new ArgumentException("not a channel id", nameof(channelId));

    public Feed? Peek(string channelId) => _feeds.GetOrAdd(channelId, id => folder.LoadCache<Feed>(File(id),
        feed => feed.ChannelId == id && (feed.Videos ?? []).Concat(feed.Streams ?? []).All(v => v is { Id: not null, Title: not null })));

    /// <summary>Changes when what the creator's folder lists does.</summary>
    public long Revision(string channelId) => _revisions.GetValueOrDefault(channelId);

    /// <summary>The feed with both tabs, read now if never read. Throws when it cannot be: an empty answer would delete the items.</summary>
    public async Task<Feed> GetAsync(string channelId, int limit, CancellationToken cancellationToken)
    {
        if (Peek(channelId) is { Complete: true } known) return known;
        var feed = await RefreshAsync(channelId, TimeSpan.FromHours(1), TimeSpan.FromHours(1), limit, cancellationToken).ConfigureAwait(false);
        return feed.Complete ? feed : throw new ToolError(feed.Error ?? "the creator's videos could not be read");
    }

    /// <summary>Re-reads each tab that is older than asked. Failures are recorded, never thrown.</summary>
    public async Task<Feed> RefreshAsync(string channelId, TimeSpan videosAge, TimeSpan streamsAge, int limit, CancellationToken cancellationToken)
    {
        var gate = _reading.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = Peek(channelId) ?? new Feed(channelId, null, null, null, null, default, default, null);
            var now = DateTimeOffset.UtcNow;
            var wantVideos = before.Videos is null || now - before.VideosAt >= videosAge;
            var wantStreams = before.Streams is null || now - before.StreamsAt >= streamsAge;
            if (!wantVideos && !wantStreams) return before;

            var after = before with { Error = null };
            DebugLog.Write("creator", $"reading {before.Title ?? channelId}: {(wantStreams ? "live tab " : string.Empty)}{(wantVideos ? "videos tab" : string.Empty)}");
            if (wantStreams)
            {
                var (listing, error) = await TabAsync(channelId, "streams", limit, cancellationToken).ConfigureAwait(false);
                // a failed read is tried again after the same wait, not at once
                after = after with
                {
                    StreamsAt = now, Streams = listing?.Videos ?? after.Streams, Title = listing?.Title ?? after.Title,
                    Avatar = listing?.Avatar ?? after.Avatar, Error = error ?? after.Error,
                };
            }

            if (wantVideos)
            {
                var (listing, error) = await TabAsync(channelId, "videos", limit, cancellationToken).ConfigureAwait(false);
                after = after with
                {
                    VideosAt = now, Videos = listing?.Videos ?? after.Videos, Title = listing?.Title ?? after.Title,
                    Avatar = listing?.Avatar ?? after.Avatar, Error = error ?? after.Error,
                };
            }

            DebugLog.Write("creator", $"{after.Title ?? channelId}: {after.Live.Count()} live now, {after.Recordings.Count()} recording(s){(after.Error is { } problem ? "; problem: " + problem : string.Empty)}");
            PluginFolder.Save(File(channelId), after);
            _feeds[channelId] = after;
            if (!Shown(before).SequenceEqual(Shown(after))) _revisions.AddOrUpdate(channelId, 1, (_, r) => r + 1);
            return after;
        }
        finally
        {
            gate.Release();
        }
    }

    // not the dates: YouTube's are rounded ("3 days ago") and move between reads
    private static IEnumerable<(string, string, bool)> Shown(Feed feed)
        => feed.Live.Select(v => (v.Id, v.Title, true)).Concat(feed.Recordings.Select(v => (v.Id, v.Title, false)));

    private async Task<(Listing? Listing, string? Error)> TabAsync(string channelId, string tab, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return (await ytdlp.ListAsync($"{YoutubeAddress.ChannelById(channelId)}/{tab}", limit, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ToolError error) when (error.Message.Contains($"does not have a {tab} tab", StringComparison.OrdinalIgnoreCase))
        {
            return (new Listing(channelId, null, null, []), null);
        }
        catch (ToolError error)
        {
            logger.LogWarning("the {Tab} of creator {Channel} could not be read: {Reason}", tab, channelId, error.Message);
            DebugLog.Write("creator", $"the {tab} tab of {channelId} could not be read: {error.Message}");
            return (null, error.Message);
        }
    }
}
