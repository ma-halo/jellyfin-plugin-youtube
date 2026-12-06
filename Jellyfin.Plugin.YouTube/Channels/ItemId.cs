using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.YouTube.Channels;

public enum ItemKind
{
    LiveFolder,
    CreatorFolder,
    Recording,
    Live,
    SearchFolder,

    /// <summary>A result saved on the page by an earlier version; such items are no longer made.</summary>
    SearchResult,

    /// <summary>A search result.</summary>
    FoundResult,

    /// <summary>"Recently watched" and "Downloaded".</summary>
    LibraryFolder,

    /// <summary>"All videos": those of every creator the user follows.</summary>
    AllFolder,

    /// <summary>One search's folder under "Recent searches"; the key is of its term.</summary>
    SearchTerm,
}

/// <summary>
/// The external ids of our items. Each names its owner, so two users never share a database item, even for the same
/// video: Jellyfin deletes from a folder whatever the asking user can see there and the new listing lacks. An id has
/// one place (a creator's folder, Live now while live, or the folder of the first search that has it), so listing one
/// folder never takes an item out of another. Jellyfin keeps watch progress under this id.
/// </summary>
public sealed record ItemId(ItemKind Kind, Guid Owner, string Key)
{
    /// <summary>The key of "Recent searches".</summary>
    public const string RecentKey = "recent";

    /// <summary>The keys of the history folders.</summary>
    public const string WatchedKey = "watched", DownloadedKey = "downloaded";

    /// <summary>The key of the folder of all followed creators' videos.</summary>
    public const string AllKey = "all";

    private static readonly string[] Prefixes = ["ytlf", "ytcf", "ytv", "ytl", "ytsf", "ytsr", "ytfr", "ytmf", "ytaf", "ytst"];

    /// <summary>Something to play, not a folder.</summary>
    public bool IsVideo => Kind is ItemKind.Recording or ItemKind.Live or ItemKind.SearchResult or ItemKind.FoundResult;

    public string External(string salt) => $"{Prefixes[(int)Kind]}:{Owner:N}:{salt}:{Key}";

    public static ItemId? Parse(string? value)
    {
        var parts = value?.Split(':');
        if (parts is not [var prefix, var owner, { Length: > 0 }, { Length: > 0 } key]) return null;
        var kind = Array.IndexOf(Prefixes, prefix);
        return kind >= 0 && Guid.TryParseExact(owner, "N", out var user) ? new ItemId((ItemKind)kind, user, key) : null;
    }
}

/// <summary>
/// Makes item ids unguessable: Jellyfin derives them from the external id, and a user id and a video id are easy to
/// find out.
/// </summary>
public sealed class ItemSalt(Func<byte[]?> secret)
{
    public ItemSalt(byte[] secret)
        : this(() => secret)
    {
    }

    /// <summary>False while the server's secret cannot be read: no item id can then be made or checked.</summary>
    public bool Known => secret() is not null;

    /// <summary>A user's own salt: seeing one's own ids tells nothing about another user's.</summary>
    public string For(Guid owner)
    {
        var key = secret() ?? throw new InvalidOperationException("the YouTube plugin's secret is damaged: see the plugin's settings page");
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("item|" + owner.ToString("N"))))[..32];
    }
}
