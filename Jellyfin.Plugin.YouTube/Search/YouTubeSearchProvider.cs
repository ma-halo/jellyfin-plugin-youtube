using System.Runtime.CompilerServices;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyfin.Plugin.YouTube.Search;

/// <summary>
/// "yt cats" in Jellyfin's search box. Jellyfin finds this class and creates it: nothing registers it. As an
/// "external" provider its results, when it has any, are shown instead of the library's matches for the same words.
/// </summary>
public sealed class YouTubeSearchProvider(SearchService search) : IExternalSearchProvider
{
    public string Name => YouTubeChannel.ChannelName;

    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public int Priority => 50;

    public bool CanSearch(SearchProviderQuery query)
    {
        var answered = Wanted(query) is not null && search.Enabled;
        // only searches meant for YouTube are logged, never anyone's ordinary ones
        if (DebugLog.On && SearchTerms.Prefixed(query.SearchTerm) is { } asked)
        {
            DebugLog.Write("search", $"Jellyfin's search asks for '{asked}' ({(query.UserId is { } user ? DebugLog.User(user) : "no user")}; include [{string.Join(",", query.IncludeItemTypes)}], "
                + $"exclude [{string.Join(",", query.ExcludeItemTypes)}], media [{string.Join(",", query.MediaTypes)}], inside a folder={query.ParentId is { } parent && parent != Guid.Empty}): "
                + (answered ? "answering" : search.Enabled ? "not a question for videos, left alone" : "search is switched off"));
        }

        return answered;
    }

    /// <summary>
    /// What to search YouTube for; null when this is not a search for it. Players ask once per kind of result, and only
    /// the question that includes plain videos is answered.
    /// </summary>
    public static string? Wanted(SearchProviderQuery query)
    {
        if (query.UserId is not { } user || user == Guid.Empty || (query.ParentId is { } parent && parent != Guid.Empty)) return null;
        var videos = query.IncludeItemTypes.Length > 0
            ? query.IncludeItemTypes.Contains(BaseItemKind.Video)
            : !query.ExcludeItemTypes.Contains(BaseItemKind.Video);
        if (!videos || (query.MediaTypes.Length > 0 && !query.MediaTypes.Contains(MediaType.Video))) return null;
        return SearchTerms.Prefixed(query.SearchTerm);
    }

    public async IAsyncEnumerable<SearchResult> SearchAsync(SearchProviderQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Wanted(query) is not { } wanted) yield break;
        var found = await search.BoxAsync(query.UserId!.Value, wanted, cancellationToken).ConfigureAwait(false);
        for (var rank = 0; rank < found.Count; rank++)
        {
            yield return new SearchResult(found[rank], 100 - rank);
        }
    }

    async Task<IReadOnlyList<SearchResult>> ISearchProvider.SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        var results = new List<SearchResult>();
        await foreach (var result in SearchAsync(query, cancellationToken).ConfigureAwait(false)) results.Add(result);
        return results;
    }
}
