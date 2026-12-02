using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// The release dates items are sorted by. A creator's list only says "3 weeks ago", which gives many videos the same
/// date, so the order they are listed in (the newest first) decides between them: each is dated at least a second after
/// the one listed below it. A date learnt from the video itself is taken as it is.
/// </summary>
public static class ReleaseDates
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The date for each video of one list. <paramref name="exact"/> is the day learnt from the video;
    /// <paramref name="current"/> is what its item says now, which is kept where it fits (it was made when YouTube's
    /// rounded date said more). Giving the answers back as the current dates changes nothing.
    /// </summary>
    public static Dictionary<string, DateTimeOffset> InOrder(
        IReadOnlyList<Video> newestFirst, Func<string, DateTimeOffset?> exact, Func<string, DateTimeOffset?> current)
    {
        var count = newestFirst.Count;
        var known = newestFirst.Select(v => exact(v.Id)).ToArray();

        // the latest an unknown date can be: before every exact one listed above it
        var latest = new DateTimeOffset?[count];
        DateTimeOffset? ceiling = null;
        for (var i = 0; i < count; i++)
        {
            latest[i] = ceiling;
            if (known[i] is { } date) ceiling = date - Step;
            else ceiling -= Step;
        }

        var dates = new DateTimeOffset?[count];
        DateTimeOffset? floor = null;
        for (var i = count - 1; i >= 0; i--)
        {
            var date = known[i];
            if (date is null)
            {
                date = current(newestFirst[i].Id) ?? newestFirst[i].Published;
                if (latest[i] is { } most && date > most) date = most;
                if (floor is { } least && (date is null || date < least)) date = least;
            }
            else if (floor is { } least && date < least && date.Value.UtcDateTime.Date == least.UtcDateTime.Date)
            {
                date = least;   // known to the day only: the list's order decides within it
            }

            dates[i] = date;
            if (date is { } set) floor = set + Step;
        }

        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        DateTimeOffset? above = null;
        for (var i = 0; i < count; i++)
        {
            if ((dates[i] ?? above - Step) is not { } date) continue;   // nothing says when
            result[newestFirst[i].Id] = date;
            above = date;
        }

        return result;
    }

    /// <summary>The dates for what a creator's folder lists. Uploads and past streams are listed apart by YouTube.</summary>
    public static Dictionary<string, DateTimeOffset> For(
        Feed feed, int limit, Func<string, DateTimeOffset?> exact, Func<string, DateTimeOffset?> current)
    {
        var listed = feed.Recordings.Take(limit).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var tab in new[] { feed.Videos, feed.Streams })
        {
            var videos = (tab ?? []).Where(v => v.IsRecording && listed.Contains(v.Id)).DistinctBy(v => v.Id).ToList();
            foreach (var (id, date) in InOrder(videos, exact, current)) result.TryAdd(id, date);
        }

        return result;
    }
}
