using Jellyfin.Data.Events;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Users;
using Jellyfin.Plugin.YouTube.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>
/// Keeps the YouTube channel on the list of channels each user may open, following the Access setting of the plugin.
/// Jellyfin shows a channel to a user who has "Enable access to all channels", or has that channel ticked; most users
/// have neither. For a user without all channels, the YouTube channel is ticked while the plugin lets them in, and
/// unticked while it does not. Users with all channels are left alone, and so is every other channel.
/// </summary>
public sealed class ChannelAccess(
    IUserManager users, ILibraryManager library, UserAccess access, Func<bool> manage, ILogger<ChannelAccess> logger) : IHostedService, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Plugin? _plugin;

    /// <summary>
    /// The channels the user is to have, given those they have now: <c>null</c> when nothing is to change. Pure.
    /// </summary>
    public static Guid[]? Wanted(bool allowed, bool allChannels, IReadOnlyCollection<Guid> enabled, Guid channel)
    {
        if (allChannels || channel == Guid.Empty) return null;
        var has = enabled.Contains(channel);
        if (allowed == has) return null;
        return allowed ? [.. enabled, channel] : enabled.Where(c => c != channel).ToArray();
    }

    /// <summary>Brings every user's channel list in line with the plugin's Access setting.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (!manage()) return;
        foreach (var user in users.GetUsers().ToList()) await ReconcileUserAsync(user.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same for one user, whose account has just been made or changed.</summary>
    public async Task ReconcileUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (!manage() || users.GetUserById(userId) is not { } user) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var channel = library.GetNewItemId("Channel " + YouTubeChannel.ChannelName, typeof(Channel));
            var policy = users.GetUserDto(user).Policy;
            if (policy is null) return;
            var enabled = policy.EnabledChannels ?? [];
            if (Wanted(access.Allowed(userId), policy.EnableAllChannels, enabled, channel) is not { } wanted) return;
            policy.EnabledChannels = wanted;
            await users.UpdatePolicyAsync(userId, policy).ConfigureAwait(false);
            logger.LogInformation("YouTube channel {Change} for {User}", wanted.Contains(channel) ? "made available" : "taken away", user.Username);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "YouTube: could not update the channel access of user {User}", userId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        users.OnUserUpdated += OnUserUpdated;
        _plugin = Plugin.Instance;
        if (_plugin is not null) _plugin.ConfigurationChanged += OnSettingsChanged;
        _ = Task.Run(() => ReconcileAsync(CancellationToken.None), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unhook();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Unhook();
        _gate.Dispose();
    }

    private void Unhook()
    {
        users.OnUserUpdated -= OnUserUpdated;
        if (_plugin is not null) _plugin.ConfigurationChanged -= OnSettingsChanged;
    }

    // a user whose account an administrator just made or changed; our own change finds nothing more to do
    private void OnUserUpdated(object? sender, GenericEventArgs<Jellyfin.Database.Implementations.Entities.User> e)
        => _ = Task.Run(() => ReconcileUserAsync(e.Argument.Id), CancellationToken.None);

    private void OnSettingsChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
        => _ = Task.Run(() => ReconcileAsync(), CancellationToken.None);
}
