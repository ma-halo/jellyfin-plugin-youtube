using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A subtitle track YouTube offers for a video: enough to list it on the item's page.</summary>
public sealed record OfferedSubtitle(string Key, string Language, string Label);

/// <summary>Whether the files picked then could be streamed as one: which picture it was, and what went wrong.</summary>
public sealed record FileTest(string Codec, int Quality, bool Works, string? Problem);

/// <summary>
/// What was found out about one recording. Facts, not a verdict: whether it streams or has to be downloaded follows
/// from them and the settings of the day (see <see cref="PlayForecast"/>). <c>Files</c> is null while YouTube has not
/// answered for it. <c>Downloads</c> is every file it could be downloaded as. <c>RetryAt</c> is set while another try is to come; otherwise the video is not asked about again.
/// <c>Published</c> is the exact day it came out, and <c>Subtitles</c> the tracks offered then in the languages set (both
/// null in checks made before they were kept). <c>Description</c> is the video's whole one, empty when it has none.
/// </summary>
public sealed record VideoCheck(
    string VideoId, DateTimeOffset At, int? BestQuality, IReadOnlyList<OfferedFile>? Files, OfferedSound? Sound, FileTest? Test,
    string? Problem = null, int Failures = 0, DateTimeOffset? RetryAt = null, DateTimeOffset? Published = null,
    IReadOnlyList<OfferedSubtitle>? Subtitles = null, IReadOnlyList<DownloadOption>? Downloads = null, string? Description = null)
{
    private static readonly TimeSpan Young = TimeSpan.FromDays(1), Settling = TimeSpan.FromHours(1);

    /// <summary>
    /// Whether what it says can be downloaded still holds. YouTube adds qualities for a while after a video came out, so
    /// a list read within a day of that is read again once it is an hour old. Checks of earlier versions have none.
    /// </summary>
    public bool KnowsDownloads(DateTimeOffset now)
        => Downloads is not null && !(Published is { } released && At - released < Young && now - At >= Settling);

    /// <summary>Settled before subtitles were kept: asked about once more, to learn them.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsSubtitles => Files is not null && Subtitles is null && Failures == 0;

    /// <summary>The same for the description.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsDescription => Files is not null && Description is null && Failures == 0;
}

/// <summary>The checks, in <c>youtube-plugin/checks</c>: one small file per video, kept as long as the plugin lists it.</summary>
public sealed class CheckStore(PluginFolder folder)
{
    public const int Tries = 3;
    private static readonly TimeSpan[] Waits = [TimeSpan.FromHours(1), TimeSpan.FromHours(6)];

    private readonly ConcurrentDictionary<string, VideoCheck?> _checks = new(StringComparer.Ordinal);
    private readonly Lock _writing = new();

    private string File(string videoId) => YoutubeAddress.IsVideoId(videoId)
        ? Path.Combine(folder.Checks, videoId + ".json")
        : throw new ArgumentException("not a video id", nameof(videoId));

    public VideoCheck? Get(string videoId) => _checks.GetOrAdd(videoId, id => folder.LoadCache<VideoCheck>(File(id),
        check => check.VideoId == id && check.Files?.All(f => f is { Codec: not null }) != false
            && check.Downloads?.All(d => d is { Codec: not null }) != false));

    /// <summary>
    /// Notes what YouTube answered. With <paramref name="problem"/> the check is not settled (it is tried again, a few
    /// times). A test made earlier is kept when none was made now.
    /// </summary>
    public VideoCheck Learn(string videoId, Resolved resolved, FileTest? test, DateTimeOffset now, string? problem = null)
    {
        lock (_writing)
        {
            var before = Get(videoId);
            var check = new VideoCheck(videoId, now, resolved.BestQuality, resolved.Offered, resolved.Sound, test ?? before?.Test,
                Published: resolved.Published ?? before?.Published,
                Subtitles: [.. resolved.Subtitles.Select(s => new OfferedSubtitle(s.Key, s.Language, s.Label))],
                Downloads: resolved.Downloadable,
                Description: resolved.Description ?? before?.Description ?? string.Empty);
            if (problem is not null) return Save(Unsettled(check, before, problem, now));
            // nothing tested now, and the test that failed is still to be repeated: that stays so
            return Save(test is null && before is { RetryAt: not null, Test.Works: false }
                ? check with { Problem = before.Problem, Failures = before.Failures, RetryAt = before.RetryAt }
                : check);
        }
    }

    /// <summary>YouTube gave no answer. What an earlier try found stays.</summary>
    public VideoCheck Failed(string videoId, string problem, DateTimeOffset now)
    {
        lock (_writing)
        {
            var before = Get(videoId);
            return Save(Unsettled(before ?? new VideoCheck(videoId, now, null, null, null, null), before, problem, now) with { At = now });
        }
    }

    private static VideoCheck Unsettled(VideoCheck check, VideoCheck? before, string problem, DateTimeOffset now)
    {
        var failures = (before?.Failures ?? 0) + 1;
        return check with { Problem = problem, Failures = failures, RetryAt = failures < Tries ? now + Waits[Math.Min(failures, Waits.Length) - 1] : null };
    }

    private VideoCheck Save(VideoCheck check)
    {
        PluginFolder.Save(File(check.VideoId), check);
        _checks[check.VideoId] = check;
        return check;
    }

    /// <summary>Forgets every video but these; how many were forgotten.</summary>
    public int Keep(IReadOnlySet<string> videoIds)
    {
        lock (_writing)
        {
            if (!Directory.Exists(folder.Checks)) return 0;
            var gone = Directory.EnumerateFiles(folder.Checks, "*.json").Select(f => Path.GetFileNameWithoutExtension(f))
                .Where(id => !videoIds.Contains(id)).ToList();
            foreach (var id in gone)
            {
                System.IO.File.Delete(Path.Combine(folder.Checks, id + ".json"));
                _checks.TryRemove(id, out _);
            }

            foreach (var id in _checks.Keys.Where(id => !videoIds.Contains(id)).ToList()) _checks.TryRemove(id, out _);
            return gone.Count;
        }
    }
}
