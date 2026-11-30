namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>
/// How one user's items are kept from the others. Jellyfin protects an item asked for by its id with tags, ratings and
/// channel permissions only, never by asking the channel. So every item carries its owner's tag, and every user's
/// policy blocks the tags of all the other users. Tags are letters and digits only: Jellyfin normalises punctuation
/// differently in its database queries and in its visibility checks.
/// </summary>
public static class OwnerTags
{
    private const string Prefix = "ytowner";

    public static string For(Guid user) => Prefix + user.ToString("N");

    /// <summary>The user's blocked tags with ours brought up to date; tags we do not manage are kept as they are.</summary>
    public static string[] Blocked(IEnumerable<string> current, Guid self, IEnumerable<Guid> users)
        => current.Where(t => !t.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .Concat(users.Where(u => u != self).Select(For).Order(StringComparer.Ordinal))
            .ToArray();
}
