using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// Our folders list the latest release first until the viewer chooses otherwise. Each app picks the order itself, so
/// this is done in two places:
/// <list type="bullet">
/// <item>Jellyfin Web keeps a user's choice for each folder on the server: where there is none, "Release date,
/// descending" is stored, which its sort menu then shows.</item>
/// <item>Other apps send their own usual order, by name. A request for that is answered by release date instead, unless
/// the user chose "by name" in Jellyfin Web. So is Jellyfin Web's own usual order, which it asks for while it has not
/// read the stored default yet, and when a whole folder is played.</item>
/// </list>
/// Jellyfin Web lists a folder again before it has saved a new choice, so a list page asking for plain "by name" has to
/// be believed: that is not what it asks for unless the user picked it.
/// </summary>
public sealed class SortDefaults(IDisplayPreferencesManager preferences)
{
    // where Jellyfin Web keeps its settings, and the value of its "Release date" choice
    private const string WebSettings = "usersettings", WebClient = "emby";
    private const string ByRelease = "ProductionYear,PremiereDate,SortName";

    public static readonly ItemSortBy[] SortBy = [ItemSortBy.ProductionYear, ItemSortBy.PremiereDate, ItemSortBy.SortName];

    public static readonly SortOrder[] SortOrders = [SortOrder.Descending, SortOrder.Descending, SortOrder.Descending];

    /// <summary>"Recently watched" shows what was played last first: Jellyfin Web's "Date played".</summary>
    private const string ByPlayed = "DatePlayed,SortName";

    public static readonly ItemSortBy[] PlayedSortBy = [ItemSortBy.DatePlayed, ItemSortBy.SortName];

    public static readonly SortOrder[] PlayedSortOrders = [SortOrder.Descending, SortOrder.Descending];

    // noted once a folder has been given "Date played", so that a later choice of "Release date" stays
    private static string PlayedKey(Guid folder) => $"ytplugin-{folder:N}-byplayed";

    private static readonly Guid WebSettingsId = WebSettings.GetMD5();

    private static string ByKey(Guid folder) => $"items-{folder:N}-Folder-sortby";

    private static string OrderKey(Guid folder) => $"items-{folder:N}-Folder-sortorder";

    /// <summary>
    /// An order apps use when nobody chose one: none at all, or by name from A. On a list page of Jellyfin Web that is
    /// "folders, then name": its plain "Name" is a choice.
    /// </summary>
    public static bool IsUsual(IReadOnlyList<ItemSortBy> sortBy, IReadOnlyList<SortOrder> sortOrder, bool webList = false)
    {
        var fields = sortBy.Where(f => f is not (ItemSortBy.IsFolder or ItemSortBy.Default)).ToList();
        if (fields.Count == 0) return true;
        return fields[0] == ItemSortBy.SortName && fields.Skip(1).All(f => f == ItemSortBy.ProductionYear)
            && !sortOrder.Contains(SortOrder.Descending) && (!webList || sortBy.Contains(ItemSortBy.IsFolder));
    }

    /// <summary>Whether the user picked "by name, ascending" for the folder in Jellyfin Web.</summary>
    public static bool ChoseName(IReadOnlyDictionary<string, string?> stored, Guid folder)
        => stored.GetValueOrDefault(ByKey(folder))?.Split(',').FirstOrDefault(f => f != nameof(ItemSortBy.IsFolder)) == nameof(ItemSortBy.SortName)
            && stored.GetValueOrDefault(OrderKey(folder)) != nameof(SortOrder.Descending);

    /// <summary>Whether a request for one of our folders is answered by release date.</summary>
    public bool Replaces(Guid user, Guid folder, IReadOnlyList<ItemSortBy> sortBy, IReadOnlyList<SortOrder> sortOrder, bool webList)
        => IsUsual(sortBy, sortOrder, webList) && (sortBy.Count == 0 || !ChoseName(Stored(user), folder));

    private static string ImageKey(Guid folder) => $"items-{folder:N}-Folder-imageType";

    // Jellyfin Web's "Logo" view: wide cards, so that a video's picture is shown whole
    private const string Wide = "logo";

    /// <summary>
    /// Stores Jellyfin Web's defaults for each of these folders where the user has made no choice: the wide view, and,
    /// except for those named in <paramref name="ownOrder"/> (a playlist keeps its order), release date, newest first.
    /// Those in <paramref name="byPlayed"/> get the date played instead, also once in place of the release date an
    /// earlier version stored for them. The number of folders something was stored for.
    /// </summary>
    public int Offer(Guid user, IReadOnlyCollection<Guid> folders, IReadOnlySet<Guid>? ownOrder = null, IReadOnlySet<Guid>? byPlayed = null)
    {
        var stored = Stored(user);
        var added = 0;
        foreach (var folder in folders)
        {
            var changed = false;
            if (string.IsNullOrEmpty(stored.GetValueOrDefault(ImageKey(folder))))
            {
                stored[ImageKey(folder)] = Wide;
                changed = true;
            }

            var current = stored.GetValueOrDefault(ByKey(folder));
            if (byPlayed?.Contains(folder) == true)
            {
                if (stored.GetValueOrDefault(PlayedKey(folder)) is null)
                {
                    if (string.IsNullOrEmpty(current) || (current == ByRelease && stored.GetValueOrDefault(OrderKey(folder)) == nameof(SortOrder.Descending)))
                    {
                        stored[ByKey(folder)] = ByPlayed;
                        stored[OrderKey(folder)] = nameof(SortOrder.Descending);
                    }

                    stored[PlayedKey(folder)] = "1";
                    changed = true;
                }
            }
            else if (ownOrder?.Contains(folder) != true && string.IsNullOrEmpty(current))
            {
                stored[ByKey(folder)] = ByRelease;
                stored[OrderKey(folder)] = nameof(SortOrder.Descending);
                changed = true;
            }

            if (changed) added++;
        }

        // the whole set is stored at once
        if (added > 0) preferences.SetCustomItemDisplayPreferences(user, WebSettingsId, WebClient, stored);
        return added;
    }

    private Dictionary<string, string?> Stored(Guid user) => preferences.ListCustomItemDisplayPreferences(user, WebSettingsId, WebClient);
}
