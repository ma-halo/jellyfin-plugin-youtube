using System.Collections.Concurrent;
using Jellyfin.Plugin.YouTube.Library;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Which folder's order "play next" follows. A video can be in a creator's folder and in several searches and playlists:
/// it follows the one the user's app listed last, else the folder that keeps the video's item.
/// </summary>
public sealed class PlayNext(SearchStore searches)
{
    private const int Remembered = 10;
    private readonly ConcurrentDictionary<(Guid User, string Device), ItemId[]> _listed = new();

    /// <summary>The folders that have an order to play in: a creator's, a search's, a playlist's.</summary>
    public static bool Orders(ItemId folder) => folder.Kind is ItemKind.CreatorFolder or ItemKind.SearchTerm;

    /// <summary>The recordings; a live stream has no end to go on from.</summary>
    public static bool Follows(ItemId item) => item.Kind is ItemKind.Recording or ItemKind.SearchResult or ItemKind.FoundResult;

    public void Listed(string device, ItemId folder)
    {
        if (Orders(folder))
            _listed.AddOrUpdate((folder.Owner, device), [folder], (_, before) => [folder, .. before.Where(f => f != folder).Take(Remembered - 1)]);
    }

    /// <summary>The folder for one of the user's videos; <paramref name="homes"/> says which folder keeps each.</summary>
    public ItemId? FolderOf(Guid user, string device, string videoId, IReadOnlyDictionary<string, ItemId> homes)
    {
        var home = homes.GetValueOrDefault(videoId);
        var listed = _listed.GetValueOrDefault((user, device))?.FirstOrDefault(f => f.Kind == ItemKind.SearchTerm
            ? searches.Get(user).Of(f.Key)?.Videos.Any(v => v.Id == videoId) == true
            : f == home);
        return listed ?? (home is not null && Orders(home) ? home : null);
    }

    /// <summary>
    /// What is asked for of a folder's videos in their order: those from <paramref name="start"/> on (all of them when
    /// it is not named or not among them), then the page wanted.
    /// </summary>
    public static IReadOnlyList<T> From<T>(IReadOnlyList<T> ordered, Func<T, bool>? start, int? skip, int? limit)
    {
        var rest = start is not null && ordered.Any(start) ? ordered.SkipWhile(i => !start(i)) : ordered;
        rest = rest.Skip(skip ?? 0);
        return (limit is > 0 ? rest.Take(limit.Value) : rest).ToList();
    }
}
