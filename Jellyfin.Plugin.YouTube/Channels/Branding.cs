using System.Security.Cryptography;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// How the collection looks in Jellyfin: the name it is shown under, and the pictures of it and of the folders that are
/// the plugin's own ("Live now", "All videos", "Recently watched", "Downloaded", "Recent searches"). Those also get a
/// sort title, which puts them, in that order, before the creators' folders.
/// <para>
/// Only the item's name changes. The channel itself stays <see cref="YouTubeChannel.ChannelName"/>: Jellyfin derives
/// the ids of the entry and of everything in it from that, and gives an item its channel's name only while it has none.
/// </para>
/// <para>A picture somebody set in Jellyfin is left as it is: only a missing one, or an earlier one of ours, is set.</para>
/// </summary>
public sealed class Branding(PluginFolder folder, Func<string?> configured, ILibraryManager? library, ILogger<Branding> logger)
{
    private const int LongestName = 80;
    private readonly Dictionary<string, string?> _files = new(StringComparer.Ordinal);

    /// <summary>A name as it is used: trimmed, without control characters, not too long; the default when nothing is left.</summary>
    public static string CleanName(string? name)
    {
        var clean = string.Concat((name ?? string.Empty).Where(c => !char.IsControl(c))).Trim();
        if (clean.Length > LongestName) clean = clean[..LongestName].TrimEnd();
        return clean.Length == 0 ? YouTubeChannel.ChannelName : clean;
    }

    /// <summary>The name the settings ask for.</summary>
    public string Name => CleanName(configured());

    private string Folder => Path.Combine(folder.Root, "images");

    private Guid ChannelId => library!.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));

    /// <summary>
    /// The sort title of one of our own folders: "!" sorts before any creator's name. Null for the others.
    /// </summary>
    public static string? SortTitleOf(ItemId item) => PictureOf(item) switch
    {
        "live" => "!1",
        "all" => "!2",
        "watched" => "!3",
        "downloaded" => "!4",
        "searches" => "!5",
        _ => null,
    };

    /// <summary>Whether a folder's sort title is to be set: it has none, or an earlier one of ours.</summary>
    public static bool Retitles(string? current, string ours)
        => current != ours && (string.IsNullOrEmpty(current) || (current.Length == 2 && current[0] == '!' && char.IsAsciiDigit(current[1])));

    /// <summary>Which of our pictures a folder has; null for creators' and one search's folders, which are left alone.</summary>
    public static string? PictureOf(ItemId item) => item.Kind switch
    {
        ItemKind.LiveFolder => "live",
        ItemKind.AllFolder => "all",
        ItemKind.LibraryFolder when item.Key == ItemId.WatchedKey => "watched",
        ItemKind.LibraryFolder when item.Key == ItemId.DownloadedKey => "downloaded",
        ItemKind.SearchFolder when item.Key == ItemId.RecentKey => "searches",
        _ => null,
    };

    /// <summary>
    /// The file of one of the pictures in the plugin's data folder, written there from the plugin if need be. Its name
    /// holds a mark of what is in it, so that a changed picture is a new file. Null when it cannot be written.
    /// </summary>
    public string? Picture(string name)
    {
        lock (_files)
        {
            if (_files.TryGetValue(name, out var known) && (known is null || File.Exists(known))) return known;
            using var stream = typeof(Branding).Assembly.GetManifestResourceStream($"YouTube.images.{name}.png")
                ?? throw new InvalidOperationException($"the picture {name} is not in the plugin");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            var data = bytes.ToArray();
            var path = Path.Combine(Folder, $"{name}-{Convert.ToHexStringLower(SHA256.HashData(data))[..8]}.png");
            try
            {
                if (!File.Exists(path)) PluginFolder.Write(path, data);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "a picture of the YouTube plugin could not be written");
                return null;
            }

            return _files[name] = path;
        }
    }

    /// <summary>Whether an item's picture is to be replaced by ours at <paramref name="ours"/>.</summary>
    public bool Replaces(string? current, string ours)
        => string.IsNullOrEmpty(current) || (current != ours && Path.GetDirectoryName(current) == Folder);

    /// <summary>
    /// The names of the other plugins' channels. Jellyfin looks a channel up by name as well as by id, so ours must not
    /// be shown under one of these.
    /// </summary>
    public IReadOnlyList<string> Taken()
    {
        if (library is null) return [];
        var ours = ChannelId;
        return library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Channel] })
            .Where(c => c.Id != ours).Select(c => c.Name).ToList();
    }

    /// <summary>Brings the collection's name and the pictures up to date; nothing is written where they already are.</summary>
    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        // never opened by anyone: there is nothing to dress yet
        if (library is null || library.GetItemById(ChannelId) is not { } channel) return;

        var changes = ItemUpdateType.None;
        var name = Name;
        if (channel.Name != name)
        {
            if (Taken().Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogWarning("the YouTube collection cannot be called {Name}: another channel is", name);
            }
            else
            {
                DebugLog.Write("sync", $"the collection is now shown as '{name}' (was '{channel.Name}')");
                channel.Name = name;
                changes |= ItemUpdateType.MetadataEdit;
            }
        }

        await SaveAsync(channel, "collection", changes, cancellationToken).ConfigureAwait(false);

        foreach (var item in library.GetItemList(new InternalItemsQuery { ChannelIds = [channel.Id], ParentId = channel.Id }))
        {
            if (ItemId.Parse(item.ExternalId) is not { } id || PictureOf(id) is not { } picture) continue;
            var sorted = ItemUpdateType.None;
            if (SortTitleOf(id) is { } title && Retitles(item.ForcedSortName, title))
            {
                item.ForcedSortName = title;
                sorted = ItemUpdateType.MetadataEdit;
            }

            await SaveAsync(item, picture, sorted, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SaveAsync(BaseItem item, string picture, ItemUpdateType changes, CancellationToken cancellationToken)
    {
        if (Picture(picture) is { } path && Replaces(item.GetImagePath(ImageType.Primary), path))
        {
            item.SetImagePath(ImageType.Primary, path);
            changes |= ItemUpdateType.ImageUpdate;
        }

        if (changes != ItemUpdateType.None) await item.UpdateToRepositoryAsync(changes, cancellationToken).ConfigureAwait(false);
    }
}
