using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YouTube.Diagnostics;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Access;

/// <summary>Keeps every user's policy blocking every other user's items; see <see cref="OwnerTags"/>.</summary>
public sealed class UserScoping(IUserManager users, ILogger<UserScoping> logger)
{
    private readonly SemaphoreSlim _writing = new(1, 1);

    public async Task SyncAsync(CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = users.GetUsers().ToList();
            var ids = all.Select(u => u.Id).ToList();
            foreach (var user in all)
            {
                var policy = users.GetUserDto(user).Policy;
                var blocked = OwnerTags.Blocked(policy.BlockedTags ?? [], user.Id, ids);
                if (new HashSet<string>(policy.BlockedTags ?? [], StringComparer.Ordinal).SetEquals(blocked)) continue;
                policy.BlockedTags = blocked;
                await users.UpdatePolicyAsync(user.Id, policy).ConfigureAwait(false);
                logger.LogInformation("YouTube updated the blocked tags of user {User}", user.Username);
                DebugLog.Write("access", $"updated the blocked tags of {user.Username}: {blocked.Length} owner tag(s) and others");
            }
        }
        finally
        {
            _writing.Release();
        }
    }
}

/// <summary>A new user must be kept out of the others' items before it can browse.</summary>
public sealed class UserCreatedSync(UserScoping scoping) : IEventConsumer<UserCreatedEventArgs>
{
    public Task OnEvent(UserCreatedEventArgs eventArgs) => scoping.SyncAsync(CancellationToken.None);
}
