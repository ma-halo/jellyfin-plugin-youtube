using Jellyfin.Plugin.YouTube.Library;

namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>
/// Who may use the plugin at all: see the YouTube channel, open the user's own YouTube settings, follow creators and
/// search. An administrator lets <see cref="All"/> users in, or only the <see cref="Selected"/> ones, whom they mark in
/// the Users table of the plugin's settings page. What a user followed stays stored while they are kept out.
/// </summary>
public sealed class UserAccess(UserStore users, Func<string> mode)
{
    public const string All = "All";
    public const string Selected = "Selected";

    /// <summary>Whether every user may use the plugin. Anything but "Selected" means everybody.</summary>
    public bool Everyone => !string.Equals(mode(), Selected, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the user may use the plugin. Nobody without an account may.</summary>
    public bool Allowed(Guid user) => user != Guid.Empty && (Everyone || users.Get(user).Preferences?.AccessGranted == true);

    /// <summary>
    /// Of these accounts, those who have folders because of the channels for everyone, though they may have chosen
    /// nothing themselves. While that file is damaged, those who may have had them.
    /// </summary>
    public IReadOnlyList<Guid> GlobalAudience(IEnumerable<Guid> accounts)
        => users.Global.Enabled.Count > 0 || users.Global.Damaged ? accounts.Where(Allowed).ToList() : [];
}
