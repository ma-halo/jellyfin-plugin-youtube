using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>Reading the followed creators' tabs again, as the scheduled tasks ask.</summary>
public sealed class CreatorChecks(
    UserStore users, CreatorFeeds feeds, Func<IReadOnlySet<Guid>> accounts, Func<PluginConfiguration> settings, Func<bool> ready, Action changed)
{
    private static readonly TimeSpan Now = TimeSpan.Zero, Never = TimeSpan.MaxValue;

    /// <summary>The videos of every followed creator; without "Live now" their live tabs too, for finished streams.</summary>
    public Task NewVideosAsync(IProgress<double>? progress, CancellationToken cancellationToken)
        => ReadAsync(Now, settings().ShowLiveNow ? Never : Now, progress, cancellationToken);

    /// <summary>The live tab of every followed creator.</summary>
    public Task LiveStreamsAsync(IProgress<double>? progress, CancellationToken cancellationToken)
        => settings().ShowLiveNow ? ReadAsync(Never, Now, progress, cancellationToken) : Task.CompletedTask;

    /// <summary>What has not been read for longer than its interval, as after the server was off for a while.</summary>
    public Task CatchUpAsync(CancellationToken cancellationToken)
    {
        var current = settings();
        var videos = TimeSpan.FromMinutes(Math.Max(10, current.VideoCheckMinutes));
        return ReadAsync(videos, current.ShowLiveNow ? TimeSpan.FromMinutes(Math.Max(2, current.LiveCheckMinutes)) : videos, null, cancellationToken);
    }

    /// <summary>Only what has never been read: a creator just followed.</summary>
    public Task FirstReadAsync(CancellationToken cancellationToken) => ReadAsync(Never, Never, null, cancellationToken);

    private async Task ReadAsync(TimeSpan videosAge, TimeSpan streamsAge, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (ready())
        {
            var existing = accounts();
            var followed = users.All().Where(u => existing.Contains(u.Key)).SelectMany(u => u.Value.Creators).Select(c => c.ChannelId)
                .Distinct().ToList();
            var limit = Math.Clamp(settings().VideosPerCreator, 1, 200);
            var done = 0;
            var before = followed.Sum(feeds.Revision);
            await Parallel.ForEachAsync(followed, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
                async (channel, token) =>
                {
                    await feeds.RefreshAsync(channel, videosAge, streamsAge, limit, token).ConfigureAwait(false);
                    progress?.Report(100.0 * Interlocked.Increment(ref done) / followed.Count);
                }).ConfigureAwait(false);
            // the folders are looked after at once when something is new
            if (followed.Sum(feeds.Revision) != before) changed();
        }

        progress?.Report(100);
    }
}
