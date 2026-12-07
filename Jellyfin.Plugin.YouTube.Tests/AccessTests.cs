using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class AccessTests : IDisposable
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-access-" + Guid.NewGuid().ToString("N")));
    private readonly UserStore _users;
    private string _mode = UserAccess.All;

    public AccessTests() => _users = new UserStore(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private UserAccess Access() => new(_users, () => _mode);

    private Task Grant(Guid user, bool granted) => _users.UpdateAsync(user, data => data with
    {
        Preferences = (data.Preferences ?? UserPreferences.Default) with { AccessGranted = granted } is var p && p == UserPreferences.Default ? null : p,
    }, default);

    [Fact]
    public void Everybody_is_let_in_by_default_but_nobody_without_an_account()
    {
        var access = Access();
        Assert.True(access.Everyone);
        Assert.True(access.Allowed(Alice));
        Assert.True(access.Allowed(Bob));
        Assert.False(access.Allowed(Guid.Empty));
    }

    [Theory]
    [InlineData("Selected")]
    [InlineData("selected")]
    public async Task Selected_users_only_are_those_marked(string mode)
    {
        _mode = mode;
        var access = Access();
        Assert.False(access.Everyone);
        Assert.False(access.Allowed(Alice));

        await Grant(Alice, true);
        Assert.True(access.Allowed(Alice));
        Assert.False(access.Allowed(Bob));

        await Grant(Alice, false);
        Assert.False(access.Allowed(Alice));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Everyone")]
    [InlineData(null)]
    public void Anything_but_Selected_lets_everybody_in(string? mode)
    {
        _mode = mode!;
        Assert.True(Access().Allowed(Alice));
    }

    [Fact]
    public async Task A_grant_survives_a_restart_and_leaves_the_other_settings_alone()
    {
        await _users.UpdateAsync(Alice, data => data with { Preferences = new UserPreferences(SearchBlocked: true, MinQuality: 480) }, default);
        await Grant(Alice, true);

        var preferences = new UserStore(_folder).Get(Alice).Preferences!;
        Assert.True(preferences.AccessGranted);
        Assert.True(preferences.SearchBlocked);
        Assert.Equal(480, preferences.MinQuality);
    }

    [Fact]
    public async Task A_user_with_nothing_set_keeps_no_preferences_file()
    {
        await Grant(Alice, true);
        await Grant(Alice, false);
        Assert.Null(new UserStore(_folder).Get(Alice).Preferences);
    }

    [Fact]
    public void Damaged_preferences_let_nobody_in_while_only_selected_users_are()
    {
        _mode = UserAccess.Selected;
        var file = Path.Combine(_folder.UserFolder(Alice), "preferences.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ not json");
        Assert.False(new UserAccess(new UserStore(_folder), () => _mode).Allowed(Alice));
    }

    [Fact]
    public void The_setting_is_kept_in_a_group_of_its_own_and_a_damaged_group_lets_selected_users_in_only()
    {
        Assert.Equal([nameof(PluginConfiguration.UserAccess), nameof(PluginConfiguration.ManageChannelAccess)], SettingsFiles.Groups["access"]);
        Assert.Equal(UserAccess.All, new PluginConfiguration().UserAccess);

        var settings = new PluginConfiguration();
        SettingsFiles.Cautious(settings, "access");
        Assert.Equal(UserAccess.Selected, settings.UserAccess);
    }

    [Fact]
    public async Task Search_is_refused_to_a_user_who_is_not_let_in()
    {
        _mode = UserAccess.Selected;
        var searches = new SearchStore(_folder);
        var ytdlp = new FakeYtDlp();
        ytdlp.Search = (_, _) => throw new InvalidOperationException("YouTube must not be asked");
        var service = new SearchService(
            searches, _users, new CreatorFeeds(_folder, ytdlp, NullLogger<CreatorFeeds>.Instance), ytdlp, new FakeShelf(searches),
            () => new SearchSettings(true, 20, 30), NullLogger<SearchService>.Instance, access: Access());

        Assert.False(service.Allowed(Alice));
        Assert.Empty(await service.BoxAsync(Alice, "cats", default));

        await Grant(Alice, true);
        Assert.True(service.Allowed(Alice));
        await _users.UpdateAsync(Alice, data => data with { Preferences = data.Preferences! with { SearchBlocked = true } }, default);
        Assert.False(service.Allowed(Alice));   // let in, but still blocked from searching
    }
}
