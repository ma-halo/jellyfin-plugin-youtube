using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// The "YouTube" entry under Channels: for each user, a "Live now" folder and one folder per creator they follow, plus
/// folders of what they searched for, watched and downloaded.
/// A recording is offered as one MP4 file with its subtitles, which most players take as it is, streamed or downloaded
/// first (see <see cref="PlayPreparer"/>); a live stream as HLS, which Jellyfin repackages.
/// </summary>
public sealed class YouTubeChannel(
    UserStore users, CreatorFeeds feeds, SearchStore searches, VideoCatalog catalog, UserScoping scoping, ItemSalt salt,
    PlayPreparer preparer, DownloadStore downloads, Tickets tickets, IServerApplicationHost host, IMediaEncoder encoder,
    IKeptItems kept, HistoryStore histories, History history, CheckStore checks, ILogger<YouTubeChannel> logger)
    : IChannel, IHasCacheKey, IRequiresMediaInfoCallback, ISupportsLatestMedia
{
    public const string ChannelName = "YouTube";
    public const string ProviderId = "YouTubeVideo";
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProbeKept = TimeSpan.FromHours(6);

    // players that do not show our progress wait for a download this long; it carries on, and a later play finds it
    private static readonly TimeSpan DownloadWait = TimeSpan.FromSeconds(90);

    // Jellyfin asks for a video's source again every few minutes while it plays: only the first time waits for ffprobe
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, byte[] Found)> _probes = new();

    private sealed record Probe(List<MediaStream> Streams, string? Container, int? Bitrate, long? RunTimeTicks);

    public string Name => ChannelName;

    public string Description => "The YouTube creators you follow";

    public string DataVersion => "1";   // raise when the items change shape: Jellyfin then drops its cached listings

    public string HomePageUrl => "https://www.youtube.com";

    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip],
    };

    public bool IsEnabledFor(string userId) => Guid.TryParse(userId, out var user) && user != Guid.Empty;

    public string? GetCacheKey(string? userId)
        => Guid.TryParse(userId, out var user)
            ? $"{user:N}-{Revisions()}-{users.Get(user).Creators.Sum(c => feeds.Revision(c.ChannelId))}"
            : $"{Revisions()}-{users.All().Values.SelectMany(u => u.Creators).Sum(c => feeds.Revision(c.ChannelId))}";

    private string Revisions() => $"{users.Revision}-{searches.Revision}-{histories.Revision}-{downloads.Revision}";

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        // Jellyfin creates and deletes items from this answer, so the access rules have to be in place first
        await scoping.SyncAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<ChannelItemInfo>();
        if (!salt.Known)
        {
            // without the secret no id can be made: everything stays as Jellyfin has it
            items.AddRange(string.IsNullOrEmpty(query.FolderId) ? kept.Folders(query.UserId) : kept.Inside(query.FolderId));
        }
        else if (string.IsNullOrEmpty(query.FolderId))
        {
            // Without a user (a server task) the answer holds everyone's folders, so that none of them are deleted
            var owners = query.UserId == Guid.Empty
                ? users.All().Keys.Union(searches.Owners()).Union(histories.Owners()).ToList()
                : [query.UserId];
            foreach (var owner in owners)
            {
                // what a damaged file said is not known: the folders it made are listed as Jellyfin has them
                var unread = Unread(owner);
                if (unread.Count > 0)
                    items.AddRange(kept.Folders(owner).Where(f => ItemId.Parse(f.Id) is { } id && unread.Contains(id.Kind)));

                var creators = users.Get(owner).Creators;
                if (creators.Count > 0)
                {
                    items.Add(Folder(new ItemId(ItemKind.LiveFolder, owner, "all"), "Live now", null));
                    items.AddRange(creators.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                        .Select(c => Folder(new ItemId(ItemKind.CreatorFolder, owner, c.ChannelId), c.Title, c.Thumbnail)));
                }

                if (!unread.Contains(ItemKind.LibraryFolder))
                {
                    if (history.Videos(owner, ItemId.WatchedKey).Count > 0)
                        items.Add(Folder(new ItemId(ItemKind.LibraryFolder, owner, ItemId.WatchedKey), "Recently watched", null));
                    if (history.Videos(owner, ItemId.DownloadedKey).Count > 0)
                        items.Add(Folder(new ItemId(ItemKind.LibraryFolder, owner, ItemId.DownloadedKey), "Downloaded", null));
                }

                var search = searches.Get(owner);
                if (search.Saved.Count > 0) items.Add(Folder(new ItemId(ItemKind.SearchFolder, owner, ItemId.SavedKey), "Search results", null));
                if (search.Found.Count > 0) items.Add(Folder(new ItemId(ItemKind.SearchFolder, owner, ItemId.FoundKey), "Found by search", null));
            }
        }
        else if (ItemId.Parse(query.FolderId) is { } folder)
        {
            // an empty answer would delete what Jellyfin has in the folder
            var unread = Unread(folder.Owner).Contains(folder.Kind);
            if (unread) items.AddRange(kept.Inside(query.FolderId));

            // A folder's contents depend only on the folder: whoever may open it sees the same items
            var creators = users.Get(folder.Owner).Creators;
            if (unread)
            {
                // listed above
            }
            else if (folder.Kind == ItemKind.LiveFolder)
            {
                // from what the last check found: listing must not wait for every creator
                items.AddRange(creators.SelectMany(c => (feeds.Peek(c.ChannelId)?.Live ?? []).Select(v => Followed(folder.Owner, v, c))));
            }
            else if (folder.Kind == ItemKind.CreatorFolder && creators.FirstOrDefault(c => c.ChannelId == folder.Key) is { } creator)
            {
                // throws when it was never read and cannot be: an empty answer would delete the items
                var feed = await feeds.GetAsync(creator.ChannelId, Limit(), cancellationToken).ConfigureAwait(false);
                var dates = ReleaseDates.For(feed, Limit(), id => checks.Get(id)?.Published, _ => null);
                items.AddRange(feed.Recordings.Take(Limit())
                    .Select(v => Followed(folder.Owner, dates.TryGetValue(v.Id, out var date) ? v with { Published = date } : v, creator)));
            }
            else if (folder.Kind == ItemKind.LibraryFolder)
            {
                // only what no other folder lists: the rest is shown here without being moved (see FolderViews)
                items.AddRange(history.Own(folder.Owner, folder.Key).Select(k => k.Kind is ItemKind.SearchResult or ItemKind.FoundResult
                    ? Result(folder.Owner, k.Kind, k.Video)
                    : Media(new ItemId(ItemKind.Recording, folder.Owner, k.Video.Id), k.Video, k.Video.Channel, k.Video.Published?.UtcDateTime)));
            }
            else if (folder.Kind == ItemKind.SearchFolder)
            {
                // from what is stored: nothing is searched while Jellyfin waits for a listing
                var search = searches.Get(folder.Owner);
                if (folder.Key == ItemId.SavedKey)
                    items.AddRange(search.Saved.Select(v => Result(folder.Owner, ItemKind.SearchResult, v)));
                else if (folder.Key == ItemId.FoundKey)
                    items.AddRange(search.Found.Select(s => Result(folder.Owner, ItemKind.FoundResult, s.Video)));
            }
        }

        if (DebugLog.On)
        {
            var asked = string.IsNullOrEmpty(query.FolderId) ? "the channel's root"
                : ItemId.Parse(query.FolderId) is { } listed ? $"{listed.Kind} {listed.Key} of {DebugLog.User(listed.Owner)}" : "a folder that is not ours";
            DebugLog.Write("channel", $"Jellyfin lists {asked} for {(query.UserId == Guid.Empty ? "the server" : DebugLog.User(query.UserId))}: {items.Count} item(s)");
        }

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>The kinds of a user's folders whose contents cannot be known, as their file is damaged.</summary>
    private HashSet<ItemKind> Unread(Guid owner)
    {
        var unread = new HashSet<ItemKind>();
        if (users.Damaged(owner).HasFlag(UserParts.Creators)) unread.UnionWith([ItemKind.LiveFolder, ItemKind.CreatorFolder]);
        if (searches.Damaged(owner)) unread.Add(ItemKind.SearchFolder);
        // what these hold depends on all three
        if (unread.Count > 0 || histories.Damaged(owner)) unread.Add(ItemKind.LibraryFolder);
        return unread;
    }

    /// <summary>Jellyfin's "Latest" row is made from the items it knows, newest first; it asks the folders itself.</summary>
    public Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
        => Task.FromResult<IEnumerable<ChannelItemInfo>>([]);

    /// <summary>What an item plays, decided when it is played: a stream, or a download that may have to be made first.</summary>
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (ItemId.Parse(id) is not { IsVideo: true } item) return [];
        DebugLog.Write("play", $"{item.Key}: Jellyfin asks what to play ({item.Kind} of {DebugLog.User(item.Owner)})");
        if (catalog.Find(item) is not { } video)
        {
            DebugLog.Write("play", $"{item.Key}: no longer among what this user follows or searched for: nothing to play");
            return [];   // no longer among what this user follows or searched for
        }

        var preparation = preparer.Start(item.Owner, video, kind: item.Kind);
        PlayChoice choice;
        try
        {
            choice = await preparation.Result.WaitAsync(DownloadWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Jellyfin keeps no answer that failed: the next play asks again
            var percent = preparation.Download?.Fraction is { } done ? $" ({done:P0})" : string.Empty;
            throw new StreamError(503, $"the video is still downloading{percent}: play it again in a little while");
        }

        var resolved = choice.Resolved;
        var live = resolved?.IsLive == true;
        var ticket = tickets.Make(new Ticket(item.Owner, video.Id, live));
        var address = $"{host.GetApiUrlForLocalAccess(IPAddress.Loopback, allowHttps: false)}/YouTube/stream/{ticket}";
        var local = choice.Local;
        var file = choice.File;
        var source = new MediaSourceInfo
        {
            Name = video.Title,
            // a download is a file like any other; a stream's address answers this machine only, and players get it,
            // or a repackaged form of it, from Jellyfin
            Path = local is not null ? downloads.FileOf(local) : address + (file is null ? "/master.m3u8" : "/video.mp4"),
            Protocol = local is not null ? MediaProtocol.File : MediaProtocol.Http,
            IsRemote = local is null && file is null,
            IsInfiniteStream = live,
            SupportsDirectPlay = local is not null || file is not null,   // Jellyfin never passes a playlist on as it is
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = false,
            UseMostCompatibleTranscodingProfile = true,
        };
        var key = local is not null ? $"{video.Id}/download/{local.Quality}/{local.Size}" : $"{video.Id}/{file?.Length}/{resolved?.Height}";
        var probe = await DescribeAsync(source, key, live, resolved?.Bandwidth ?? 5_000_000, cancellationToken).ConfigureAwait(false);
        // the probe knows the length of a stream that ended after the last look
        if (!live) source.RunTimeTicks = video.Duration is { } seconds ? TimeSpan.FromSeconds(seconds).Ticks : probe.RunTimeTicks;
        var size = local?.Size ?? file?.Length;
        if (size is { } bytes)
        {
            source.Container = "mp4";
            source.Size = bytes;
            if (source.RunTimeTicks is > 0 and var ticks) source.Bitrate = (int)Math.Min(int.MaxValue, bytes * 8 / TimeSpan.FromTicks(ticks).TotalSeconds);
        }

        var next = source.MediaStreams.Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1;
        source.MediaStreams = [.. source.MediaStreams, .. (resolved?.Subtitles ?? []).Select((s, i) => new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = next + i,
            // not the name any player asks for, so Jellyfin always converts and never hands our address to a player
            Codec = "subrip",
            Language = s.Language,
            Title = s.Label,
            IsExternal = true,
            SupportsExternalStream = true,
            Path = $"{address}/subtitles/{s.Key}.srt",
        })];
        if (DebugLog.On)
        {
            var streams = string.Join(", ", source.MediaStreams.Select(m => m.Type == MediaStreamType.Video ? $"picture {m.Codec} {m.Width}x{m.Height}"
                : m.Type == MediaStreamType.Audio ? $"sound {m.Codec} {m.Channels}ch" : $"{m.Type} {m.Language}"));
            DebugLog.Write("play", $"{video.Id}: Jellyfin is given a {(local is not null ? "file on disk" : file is not null ? "streamed MP4" : "HLS stream")} "
                + $"({source.Container}, {source.Size?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} bytes, {source.Bitrate} bit/s; {streams})");
        }

        return [source];
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    public IEnumerable<ImageType> GetSupportedChannelImages() => [];

    private static int Limit() => Math.Clamp(Plugin.Instance?.Configuration.VideosPerCreator ?? 30, 1, 200);

    /// <summary>
    /// Asks ffprobe what the stream holds, so Jellyfin can decide between playing it as it is, copying and transcoding.
    /// </summary>
    private async Task<Probe> DescribeAsync(MediaSourceInfo source, string key, bool live, long bandwidth, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var found = !live && _probes.TryGetValue(key, out var kept) && now - kept.At < ProbeKept
            ? JsonSerializer.Deserialize<Probe>(kept.Found)
            : null;
        if (found is null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ProbeLimit);
            var info = await encoder.GetMediaInfo(
                new MediaInfoRequest { MediaSource = source, MediaType = DlnaProfileType.Video, ExtractChapters = false },
                limit.Token).ConfigureAwait(false);
            found = new Probe(
                info.MediaStreams.Where(s => s.Type == MediaStreamType.Video).Take(1)
                    .Concat(info.MediaStreams.Where(s => s.Type == MediaStreamType.Audio).Take(1)).ToList(),
                info.Container, info.Bitrate, info.RunTimeTicks);
            foreach (var stream in found.Streams.Where(s => s.Type == MediaStreamType.Video))
            {
                stream.IsAVC = null;
                // Jellyfin copies video only when its bitrate is known and fits; a probe of parts has none
                stream.BitRate ??= (int)Math.Min(bandwidth, int.MaxValue);
            }

            foreach (var (old, value) in _probes)
            {
                if (now - value.At >= ProbeKept) _probes.TryRemove(old, out _);
            }

            if (!live) _probes[key] = (now, JsonSerializer.SerializeToUtf8Bytes(found));
            logger.LogDebug("YouTube probed {Name}: {Container}", source.Name, found.Container);
            DebugLog.Write("play", $"probed '{source.Name}' with ffprobe: {found.Container}, {found.Streams.Count} stream(s)");
        }

        source.MediaStreams = found.Streams;
        source.Container = found.Container;
        source.Bitrate = found.Bitrate;
        source.InferTotalBitrate(true);
        return found;
    }

    private ChannelItemInfo Followed(Guid owner, Video video, Creator creator)
        => Media(new ItemId(video.IsLive ? ItemKind.Live : ItemKind.Recording, owner, video.Id), video, creator.Title,
            video.IsLive ? DateTime.UtcNow : video.Published?.UtcDateTime);

    // dated long ago, so that Jellyfin's "Latest" row keeps to the creators the user follows
    private ChannelItemInfo Result(Guid owner, ItemKind kind, Video video)
        => Media(new ItemId(kind, owner, video.Id), video, video.Channel, DateTime.UnixEpoch);

    private ChannelItemInfo Media(ItemId id, Video video, string? by, DateTime? added)
    {
        var published = video.Published?.UtcDateTime;
        return new()
        {
            Id = id.External(salt.For(id.Owner)),
            Name = video.Title,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            IsLiveStream = video.IsLive,
            RunTimeTicks = video.IsRecording ? TimeSpan.FromSeconds(video.Duration!.Value).Ticks : null,
            ImageUrl = video.Thumbnail,
            Overview = by,
            Studios = by is null ? [] : [by],
            PremiereDate = published,
            ProductionYear = published?.Year,
            DateCreated = added,
            Tags = [OwnerTags.For(id.Owner)],
            HomePageUrl = YoutubeAddress.Watch(video.Id),
            ProviderIds = new Dictionary<string, string> { [ProviderId] = video.Id },
        };
    }

    private ChannelItemInfo Folder(ItemId id, string name, string? image) => new()
    {
        Id = id.External(salt.For(id.Owner)),
        Name = name,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
        ImageUrl = image,
        Tags = [OwnerTags.For(id.Owner)],
    };
}
