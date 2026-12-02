using System.Globalization;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Downloads;

/// <summary>One downloaded video. <c>Quality</c> is the picture's shorter side, as in "1080p".</summary>
public sealed record LocalVideo(
    string VideoId, int Quality, string? Codec, long Size, string? Title, DateTimeOffset DownloadedAt, DateTimeOffset UsedAt);

/// <summary>
/// The downloaded videos, in <c>youtube-plugin/downloads</c>: for each an MP4 file and a note about it. They are public
/// videos, shared by everyone who plays them; who may play one is decided by the items, as for streams.
/// </summary>
public sealed class DownloadStore
{
    // how often "somebody is watching this" is written down
    private static readonly TimeSpan Noted = TimeSpan.FromMinutes(1);

    private readonly PluginFolder _files;
    private readonly string _folder;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _changing = new();
    private Dictionary<(string Video, int Quality), LocalVideo>? _videos;

    public DownloadStore(PluginFolder folder, Func<DateTimeOffset>? clock = null)
    {
        _files = folder;
        _folder = folder.Downloads;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private long _revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // starting at the clock: no cache key repeats after a restart

    public string Folder => _folder;

    /// <summary>Changes when a download appears or is removed.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    private string Temporary => Path.Combine(_folder, "partial");

    private string Base(string videoId, int quality) => YoutubeAddress.IsVideoId(videoId)
        ? Path.Combine(_folder, videoId + "." + quality.ToString(CultureInfo.InvariantCulture))
        : throw new ArgumentException("not a video id", nameof(videoId));

    public string FileOf(LocalVideo video) => Base(video.VideoId, video.Quality) + ".mp4";

    private string NoteOf(LocalVideo video) => Base(video.VideoId, video.Quality) + ".json";

    // call with the lock held
    private Dictionary<(string Video, int Quality), LocalVideo> Videos()
    {
        if (_videos is not null) return _videos;
        _videos = [];
        if (!Directory.Exists(_folder)) return _videos;
        foreach (var note in Directory.EnumerateFiles(_folder, "*.json"))
        {
            if (_files.Load<LocalVideo>(note, v => YoutubeAddress.IsVideoId(v.VideoId) && v.Quality > 0
                    && Base(v.VideoId, v.Quality) + ".json" == note) is { } video)
                _videos[(video.VideoId, video.Quality)] = video;
        }

        return _videos;
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<LocalVideo> All()
    {
        lock (_changing) return Videos().Values.Where(v => File.Exists(FileOf(v))).OrderByDescending(v => v.DownloadedAt).ToList();
    }

    /// <summary>The best download of a video that is at least of this quality.</summary>
    public LocalVideo? Find(string videoId, int quality)
    {
        lock (_changing)
        {
            return Videos().Values.Where(v => v.VideoId == videoId && v.Quality >= quality && File.Exists(FileOf(v))).MaxBy(v => v.Quality);
        }
    }

    /// <summary>A fresh folder to download into; <see cref="Add"/> takes the file out of it.</summary>
    public string NewTemporary()
    {
        var path = Path.Combine(Temporary, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>What a download interrupted by a restart left behind.</summary>
    public void ClearTemporary()
    {
        if (Directory.Exists(Temporary)) Directory.Delete(Temporary, recursive: true);
    }

    public LocalVideo Add(string videoId, string? title, int quality, string? codec, string file)
    {
        var now = _clock();
        var video = new LocalVideo(videoId, quality, codec, new FileInfo(file).Length, title, now, now);
        lock (_changing)
        {
            Directory.CreateDirectory(_folder);
            File.Move(file, FileOf(video), overwrite: true);
            _files.Delete(NoteOf(video));   // a damaged note goes with the file it was about
            PluginFolder.Save(NoteOf(video), video);
            Videos()[(videoId, quality)] = video;
            Interlocked.Increment(ref _revision);
        }

        return video;
    }

    /// <summary>Somebody is watching it: it is kept longer.</summary>
    public void Touch(string videoId)
    {
        var now = _clock();
        lock (_changing)
        {
            foreach (var video in Videos().Values.Where(v => v.VideoId == videoId && now - v.UsedAt >= Noted).ToList())
            {
                var used = video with { UsedAt = now };
                PluginFolder.Save(NoteOf(used), used);
                Videos()[(videoId, used.Quality)] = used;
            }
        }
    }

    /// <summary>Removes every download of a video; true when there was one.</summary>
    public bool Delete(string videoId)
    {
        lock (_changing) return Remove(Videos().Values.Where(v => v.VideoId == videoId).ToList()) > 0;
    }

    /// <summary>Removes what nobody has watched for this long.</summary>
    public int Prune(TimeSpan unwatched)
    {
        var before = _clock() - unwatched;
        lock (_changing) return Remove(Videos().Values.Where(v => v.UsedAt < before).ToList());
    }

    // call with the lock held
    private int Remove(IReadOnlyList<LocalVideo> videos)
    {
        foreach (var video in videos)
        {
            DebugLog.Write("download", $"{video.VideoId}: removing the {video.Quality}p download, last watched {video.UsedAt:u}");
            File.Delete(FileOf(video));
            File.Delete(NoteOf(video));
            Videos().Remove((video.VideoId, video.Quality));
            Interlocked.Increment(ref _revision);
        }

        return videos.Count;
    }
}
