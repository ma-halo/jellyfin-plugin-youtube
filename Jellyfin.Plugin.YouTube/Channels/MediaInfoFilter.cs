using System.Globalization;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Fills in "Media Info" for our recordings. A channel item has an empty placeholder for a media source; when one item
/// is asked for, the placeholder is given what the check of the video found. It stays a placeholder with the same id, so
/// players behave as before: what is played is still decided at play time.
/// </summary>
public sealed class MediaInfoFilter(
    ILibraryManager library, CheckStore checks, DownloadStore downloads, Func<Guid, PlayPreferences> preferences) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "UserLibrary", ActionName: "GetItem" or "GetItemLegacy" }
            || done.Result is not ObjectResult { Value: BaseItemDto { MediaSources: [{ Type: MediaSourceType.Placeholder } source] } dto }
            || library.GetItemById(dto.Id) is not { } item
            || ItemId.Parse(item.ExternalId) is not { Kind: ItemKind.Recording or ItemKind.SearchResult or ItemKind.FoundResult } id)
        {
            return;
        }

        var check = checks.Get(id.Key);
        var local = (LocalVideo?)null;
        var expected = PlayForecast.For(check, preferences(id.Owner), quality => local = downloads.Find(id.Key, quality));
        Describe(source, expected, check, local);
    }

    /// <summary>
    /// Subtitles are numbered from here, however many streams the picture and the sound make: what an app picks on the
    /// item's page is the same track when the video plays.
    /// </summary>
    public const int FirstSubtitleIndex = 2;

    public static void Describe(MediaSourceInfo source, Expected expected, VideoCheck? check, LocalVideo? local)
    {
        source.Name = check?.Files is null || expected.How == Playing.Downloaded
            ? expected.Words
            : string.Create(CultureInfo.InvariantCulture, $"{expected.Words} · checked {check.At:yyyy-MM-dd}");
        var streams = new List<MediaStream>();
        if (expected.How == Playing.Downloaded && local is not null)
        {
            source.Container = "mp4";
            source.Size = local.Size;
            streams.Add(new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = Codecs.Family(local.Codec) ?? local.Codec, Title = $"{local.Quality}p on this server" });
            // every download has sound, AAC where YouTube has it
            streams.Add(Sound(check?.Sound));
        }
        else if (expected.Picture is { } picture)
        {
            var sound = check?.Sound;
            if (expected.How == Playing.Streams)
            {
                source.Container = "mp4";
                source.Size = picture.Size + sound?.Size;
            }

            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Video,
                Index = 0,
                Codec = picture.Codec,
                Width = picture.Width,
                Height = picture.Height,
                AverageFrameRate = (float?)picture.Fps,
                RealFrameRate = (float?)picture.Fps,
                BitRate = picture.Kbps * 1000,
                Title = Offer(check),
            });
            if (sound is not null) streams.Add(Sound(sound));
        }

        // so that the item's page offers them; the player is given the same ones, with addresses, when it plays
        streams.AddRange((check?.Subtitles ?? []).Select((s, i) => new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = FirstSubtitleIndex + i,
            Codec = "subrip",
            Language = s.Language,
            Title = s.Label,
            IsExternal = true,
            SupportsExternalStream = true,
        }));
        source.MediaStreams = streams;
        // Jellyfin Web shows no choice of tracks on an item page whose only source is a placeholder, as every channel
        // item's is; a source that lists subtitles is given out as an ordinary one (the player is told what plays anyway)
        if (streams.Any(s => s.Type == MediaStreamType.Subtitle)) source.Type = MediaSourceType.Default;
    }

    private static MediaStream Sound(OfferedSound? sound) => new()
    {
        Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Channels = sound?.Channels, SampleRate = sound?.SampleRate, BitRate = sound?.Kbps * 1000,
    };

    /// <summary>"YouTube has H264 up to 1080p, AV1 up to 2160p; 2160p at best"</summary>
    private static string? Offer(VideoCheck? check)
    {
        if (check?.Files is not { Count: > 0 } files) return null;
        var kinds = files.GroupBy(f => f.Codec).OrderBy(g => g.Key == Codecs.H264 ? 0 : 1)
            .Select(g => $"{g.Key.ToUpperInvariant()} up to {g.Max(f => f.Quality)}p");
        var best = check.BestQuality is { } quality ? $"; {quality}p at best" : string.Empty;
        return $"MP4 files: {string.Join(", ", kinds)}{best}";
    }
}
