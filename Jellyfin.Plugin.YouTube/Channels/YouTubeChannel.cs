using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// The "YouTube" entry under Channels: for each user, a "Live now" folder, an "All videos" folder and one folder per
/// creator they follow or everyone has, plus folders of what they searched for, watched and downloaded.
/// A recording is offered as one MP4 file with its subtitles, which most players take as it is, streamed or downloaded
/// first (see <see cref="PlayPreparer"/>); a live stream as HLS, which Jellyfin repackages.
/// </summary>
public sealed class YouTubeChannel(
    UserStore users, CreatorFeeds feeds, SearchStore searches, VideoCatalog catalog, UserScoping scoping, UserAccess access, ItemSalt salt,
    PlayPreparer preparer, DownloadStore downloads, Tickets tickets, IServerApplicationHost host, IMediaEncoder encoder,
    IKeptItems kept, HistoryStore histories, History history, CheckStore checks, Branding branding, IServiceProvider services,
    IUserManager accounts, ILogger<YouTubeChannel> logger)
    : IChannel, IHasCacheKey, IRequiresMediaInfoCallback, ISupportsLatestMedia, ISupportsDelete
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

    public string DataVersion => "3";   // raise when the items change shape: Jellyfin then drops its cached listings

    public string HomePageUrl => "https://www.youtube.com";

    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip],
    };

    /// <summary>Jellyfin lists the channel only for the users it is enabled for: those the settings let in.</summary>
    public bool IsEnabledFor(string userId) => Guid.TryParse(userId, out var user) && access.Allowed(user);

    public string? GetCacheKey(string? userId)
        => Guid.TryParse(userId, out var user)
            ? $"{user:N}-{Revisions()}-{users.Followed(user).Sum(c => feeds.Revision(c.ChannelId))}"
            // an account made or let in has to be in the next answer for everybody, or its folders would be dropped
            : $"{Revisions()}-{users.ChannelIds().Sum(feeds.Revision)}-{string.Join(',', GlobalAudience().Order()).GetHashCode(StringComparison.Ordinal)}";

    private IReadOnlyList<Guid> GlobalAudience() => access.GlobalAudience(accounts.GetUsers().Select(u => u.Id));

    private string Revisions() => $"{users.Revision}-{searches.Revision}-{histories.Revision}-{downloads.Revision}-{(LiveNow ? 1 : 0)}";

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
                ? users.All().Keys.Union(searches.Owners()).Union(histories.Owners()).Union(GlobalAudience()).ToList()
                : [query.UserId];
            foreach (var owner in owners)
            {
                // what a damaged file said is not known: the folders it made are listed as Jellyfin has them
                var unread = Unread(owner);
                if (unread.Count > 0)
                    items.AddRange(kept.Folders(owner).Where(f => ItemId.Parse(f.Id) is { } id && unread.Contains(id.Kind)));

                var creators = users.Followed(owner);
                if (creators.Count > 0)
                {
                    if (LiveNow) items.Add(Own(new ItemId(ItemKind.LiveFolder, owner, "all"), "Live now"));
                    // lists nothing of its own: FolderViews shows the items of the creators' folders
                    items.Add(Own(new ItemId(ItemKind.AllFolder, owner, ItemId.AllKey), "All videos"));
                    items.AddRange(creators.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                        .Select(c => Folder(new ItemId(ItemKind.CreatorFolder, owner, c.ChannelId), c.Title, c.Thumbnail)));
                }

                if (!unread.Contains(ItemKind.LibraryFolder))
                {
                    if (history.Videos(owner, ItemId.WatchedKey).Count > 0)
                        items.Add(Own(new ItemId(ItemKind.LibraryFolder, owner, ItemId.WatchedKey), "Recently watched"));
                    if (history.Videos(owner, ItemId.DownloadedKey).Count > 0)
                        items.Add(Own(new ItemId(ItemKind.LibraryFolder, owner, ItemId.DownloadedKey), "Downloaded"));
                }

                if (!searches.Get(owner).IsEmpty) items.Add(Own(new ItemId(ItemKind.SearchFolder, owner, ItemId.RecentKey), "Recent searches"));
            }
        }
        else if (ItemId.Parse(query.FolderId) is { } folder)
        {
            // A folder's contents depend only on the folder: whoever may open it sees the same items
            var creators = users.Followed(folder.Owner);

            // an empty answer would delete what Jellyfin has in the folder. A creator still known can be listed anew,
            // whichever file is damaged
            var unread = Unread(folder.Owner).Contains(folder.Kind)
                && !(folder.Kind == ItemKind.CreatorFolder && creators.Any(c => c.ChannelId == folder.Key));
            if (unread) items.AddRange(kept.Inside(query.FolderId));

            if (unread)
            {
                // listed above
            }
            else if (folder.Kind == ItemKind.LiveFolder)
            {
                // from what the last check found: listing must not wait for every creator
                if (LiveNow) items.AddRange(creators.SelectMany(c => (feeds.Peek(c.ChannelId)?.Live ?? []).Select(v => Followed(folder.Owner, v, c))));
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
            else if (folder.Kind == ItemKind.SearchFolder && folder.Key == ItemId.RecentKey)
            {
                // from what is stored: nothing is searched while Jellyfin waits for a listing
                items.AddRange(searches.Get(folder.Owner).Searches
                    .Select(s => Folder(new ItemId(ItemKind.SearchTerm, folder.Owner, s.Key), s.Term, s.Videos.FirstOrDefault()?.Thumbnail)));
            }
            else if (folder.Kind == ItemKind.SearchTerm && searches.Get(folder.Owner).Of(folder.Key) is { } search)
            {
                // only what no other folder lists; the rest of the search's videos are shown here too (see FolderViews)
                var homes = history.Homes(folder.Owner);
                items.AddRange(search.Videos.Where(v => homes.GetValueOrDefault(v.Id) == folder).Select(v => Result(folder.Owner, ItemKind.FoundResult, v)));
            }
        }

        // a folder kept for want of a damaged file may also be listed from a good one
        items = items.DistinctBy(i => i.Id).ToList();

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
        if (users.Damaged(owner).HasFlag(UserParts.Creators) || users.Global.Damaged) unread.UnionWith([ItemKind.LiveFolder, ItemKind.CreatorFolder, ItemKind.AllFolder]);
        if (searches.Damaged(owner)) unread.UnionWith([ItemKind.SearchFolder, ItemKind.SearchTerm]);
        // what these hold depends on all three
        if (unread.Count > 0 || histories.Damaged(owner)) unread.Add(ItemKind.LibraryFolder);
        return unread;
    }

    /// <summary>
    /// The folder of one search is the only thing that can be deleted. Jellyfin offers it to those allowed to delete
    /// media from this channel; Jellyfin Web has a button of ours for everybody else (see <c>hint.js</c>).
    /// </summary>
    public bool CanDelete(MediaBrowser.Controller.Entities.BaseItem item) => ItemId.Parse(item.ExternalId) is { Kind: ItemKind.SearchTerm };

    public async Task DeleteItem(string id, CancellationToken cancellationToken)
    {
        if (ItemId.Parse(id) is not { Kind: ItemKind.SearchTerm } folder || !salt.Known || id != folder.External(salt.For(folder.Owner))) return;
        // asked for late: the search service needs Jellyfin's channel manager, which is made with the channels
        await services.GetRequiredService<SearchService>().ForgetAsync(folder.Owner, folder.Key, listed: false, cancellationToken).ConfigureAwait(false);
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
        // Not GetApiUrlForLocalAccess: it answers with an administrator's published server address when one is set for
        // local sources ("http://jellyfin", say, without the port), and Jellyfin's own reads of our streams and
        // subtitles then go to a place that does not answer
        var address = $"{host.GetLocalApiUrl(IPAddress.Loopback.ToString(), Uri.UriSchemeHttp, host.HttpPort)}/YouTube/stream/{ticket}";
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
        // Jellyfin Web puts this in the file's address. A download has the same address as the stream it replaces, and
        // without it the browser goes on with the parts of the stream it kept
        source.ETag = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        // the probe knows the length of a stream that ended after the last look
        if (!live) source.RunTimeTicks = video.Duration is { } seconds ? TimeSpan.FromSeconds(seconds).Ticks : probe.RunTimeTicks;
        var size = local?.Size ?? file?.Length;
        if (size is { } bytes)
        {
            source.Container = "mp4";
            source.Size = bytes;
            if (source.RunTimeTicks is > 0 and var ticks) source.Bitrate = (int)Math.Min(int.MaxValue, bytes * 8 / TimeSpan.FromTicks(ticks).TotalSeconds);
        }

        var next = Math.Max(MediaInfoFilter.FirstSubtitleIndex, source.MediaStreams.Select(s => s.Index).DefaultIfEmpty(-1).Max() + 1);
        source.MediaStreams = [.. source.MediaStreams, .. choice.Subtitles.Select((s, i) => new MediaStream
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

    private static bool LiveNow => Plugin.Instance?.Configuration.ShowLiveNow ?? true;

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
            // the whole description once the video has been asked about, else what its listing said
            Overview = Descriptions.Overview(checks.Get(video.Id)?.Description is { Length: > 0 } whole ? whole : video.Description),
            Studios = by is null ? [] : [by],
            PremiereDate = published,
            ProductionYear = published?.Year,
            DateCreated = added,
            Tags = [OwnerTags.For(id.Owner)],
            HomePageUrl = YoutubeAddress.Watch(video.Id),
            ProviderIds = new Dictionary<string, string> { [ProviderId] = video.Id },
        };
    }

    /// <summary>One of the plugin's own folders, with its picture.</summary>
    private ChannelItemInfo Own(ItemId id, string name) => Folder(id, name, Branding.PictureOf(id) is { } picture ? branding.Picture(picture) : null);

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
