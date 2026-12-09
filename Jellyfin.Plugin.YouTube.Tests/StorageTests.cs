using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class StorageTests : IDisposable
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private static readonly Creator One = new(ServiceTests.Channel, "Creator", null);
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-storage-" + Guid.NewGuid().ToString("N")));
    private int _changes;

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private ProxyStore Proxies() => new(_folder);

    private CookieStore Cookies() => new(_folder);

    private static ProxyForm Proxy(string name) => new(name, "http", name + ".example", 8080, null, null, true);

    private void Damage(string path, string with = "{ not json")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, with);
    }

    private sealed class Live(SettingsFiles files, PluginConfiguration settings) : IDamagedSettings
    {
        public IReadOnlyList<DamagedFile> Damaged => files.Damaged;

        public DateTimeOffset? CopyOf(string path) => files.CopyOf(path);

        public bool Restore(string path) => files.Restore(path, settings);

        public void Reset(string path) => files.Reset(path, settings);
    }

    private DamagedFiles Damaged(
        UserStore users, SearchStore searches, IDamagedSettings? settings = null, ProxyStore? proxies = null) => new(
        _folder, users, searches, proxies ?? Proxies(), Cookies(), new DownloadStore(_folder), () => settings, () => _changes++);

    [Fact]
    public void Each_proxy_and_cookie_set_has_a_file_and_keeps_its_place()
    {
        var proxies = Proxies();
        var (a, b, c) = (proxies.Add(Proxy("a")), proxies.Add(Proxy("b")), proxies.Add(Proxy("c")));
        Assert.Equal(3, Directory.GetFiles(_folder.Proxies, "*.json").Length);
        proxies.Reorder([c.Id, a.Id, b.Id]);
        Assert.Equal(["c", "a", "b"], Proxies().All().Select(p => p.Name));
        Assert.True(proxies.Remove(a.Id));
        Assert.Equal(["c", "b"], Proxies().All().Select(p => p.Name));
        Assert.Equal("d", proxies.Add(Proxy("d")).Name);
        Assert.Equal(["c", "b", "d"], Proxies().All().Select(p => p.Name));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public void A_damaged_proxy_costs_only_itself_and_still_forbids_going_direct(string content)
    {
        var proxies = Proxies();
        var good = proxies.Add(Proxy("good"));
        var bad = Path.Combine(_folder.Proxies, Guid.NewGuid().ToString("N") + ".json");
        Damage(bad, content);

        var read = Proxies();
        Assert.Equal(good.Id, Assert.Single(read.All()).Id);
        Assert.Equal(bad, Assert.Single(read.Broken).Path);
        read.Worked(good.Id);
        Assert.Equal(content, File.ReadAllText(bad));   // left as it is

        // with only the damaged one left, nothing may go without a proxy
        read.Remove(good.Id);
        Assert.True(read.Configured);
        var failover = new Failover(read, Cookies(), new FakeCheck());
        Assert.StartsWith(Failover.NoProxy, Assert.Throws<ToolError>(() => failover.Pick()).Message);

        File.Delete(bad);
        Assert.False(read.Configured);
        Assert.Null(failover.Pick().Proxy);
    }

    [Fact]
    public void A_damaged_cookie_file_is_left_out()
    {
        var cookies = Cookies();
        var good = cookies.Add("good", Sample.SignedIn());
        Damage(Path.Combine(_folder.Cookies, Guid.NewGuid().ToString("N") + ".json"));
        var read = Cookies();
        Assert.Equal(good.Id, read.Pick()!.Id);
        Assert.Single(read.Broken);
    }

    [Fact]
    public async Task A_users_damaged_file_leaves_the_rest_of_them_and_everyone_else_working()
    {
        var users = new UserStore(_folder);
        await users.UpdateAsync(Alice, u => u with { Creators = [One], Preferences = new UserPreferences(MinQuality: 480) }, default);
        await users.UpdateAsync(Bob, u => u with { Creators = [One] }, default);
        var file = Path.Combine(_folder.UserFolder(Alice), "creators.json");
        Damage(file);

        var read = new UserStore(_folder);
        Assert.Equal(UserParts.Creators, read.Damaged(Alice));
        Assert.Empty(read.Get(Alice).Creators);
        Assert.Equal(480, read.Get(Alice).Preferences!.MinQuality);
        Assert.Single(read.Get(Bob).Creators);
        Assert.Contains(Alice, read.All().Keys);
        Assert.Equal(409, (await Assert.ThrowsAsync<Refusal>(() => read.UpdateAsync(Alice, u => u with { Creators = [One] }, default))).Status);
        await read.UpdateAsync(Alice, u => u with { Preferences = new UserPreferences(MinQuality: 720) }, default);
        Assert.Equal("{ not json", File.ReadAllText(file));

        File.Delete(file);
        Assert.Equal(UserParts.None, read.Damaged(Alice));
        await read.UpdateAsync(Alice, u => u with { Creators = [One] }, default);
        Assert.Single(new UserStore(_folder).Get(Alice).Creators);
    }

    [Fact]
    public void Damaged_preferences_do_not_let_a_user_search()
    {
        Damage(Path.Combine(_folder.UserFolder(Alice), "preferences.json"));
        Assert.True(new UserStore(_folder).Get(Alice).Preferences!.SearchBlocked);
    }

    [Fact]
    public async Task A_damaged_search_file_is_kept()
    {
        var file = Path.Combine(_folder.UserFolder(Alice), "search.json");
        Damage(file, """{"Query":"cats","Saved":[null],"Found":[]}""");
        var searches = new SearchStore(_folder);
        Assert.True(searches.Damaged(Alice));
        Assert.Contains(Alice, searches.Owners());
        Assert.True(searches.Get(Alice).IsEmpty);
        await Assert.ThrowsAsync<Refusal>(() => searches.UpdateAsync(Alice, _ => SearchData.Empty, default));
        Assert.Contains("cats", File.ReadAllText(file));
    }

    [Fact]
    public void Damaged_caches_are_simply_made_anew()
    {
        var check = Path.Combine(_folder.Checks, "aaaaaaaaaaa.json");
        var feed = Path.Combine(_folder.Feeds, ServiceTests.Channel + ".json");
        Damage(check);
        Damage(feed, "{}");
        Assert.Null(new CheckStore(_folder).Get("aaaaaaaaaaa"));
        Assert.Null(new CreatorFeeds(_folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance).Peek(ServiceTests.Channel));
        Assert.False(File.Exists(check) || File.Exists(feed));
        Assert.Empty(_folder.Damaged);
    }

    [Fact]
    public void Damaged_files_are_listed_with_what_they_cost_and_only_they_can_be_deleted()
    {
        var users = new UserStore(_folder);
        var searches = new SearchStore(_folder);
        var proxy = Proxies().Add(Proxy("good"));
        Damage(Path.Combine(_folder.Proxies, "0123456789abcdef0123456789abcdef.json"));
        Damage(Path.Combine(_folder.UserFolder(Alice), "creators.json"));
        Damage(Path.Combine(_folder.Downloads, "aaaaaaaaaaa.720.json"));
        var video = Path.Combine(_folder.Downloads, "aaaaaaaaaaa.720.mp4");
        File.WriteAllText(video, "video");
        var damaged = Damaged(users, searches);

        var all = damaged.All(id => id == Alice ? "alice" : null);
        Assert.Equal(["download", "proxy", "user"], all.Select(d => d.Kind));
        Assert.Equal("alice's followed creators", all[2].Name);
        Assert.Contains("without one", all[1].Effect);

        Assert.False(damaged.Delete("proxies/" + proxy.Id + ".json"));
        Assert.False(damaged.Delete("../secret"));
        Assert.True(File.Exists(Path.Combine(_folder.Proxies, proxy.Id + ".json")));
        foreach (var one in all) Assert.True(damaged.Delete(one.File));
        Assert.False(File.Exists(video));
        Assert.Empty(damaged.All(_ => null));
        Assert.Equal(3, _changes);
    }

    [Fact]
    public void The_layout_of_before_is_split_into_a_file_for_each_thing()
    {
        var (first, second, cookie) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        PluginFolder.Save(_folder.OldProxies, new object[]
        {
            new ProxyEntry(second, "second in name", "http", "b.example", 80, "u", "p", true, Health.Unknown),
            new ProxyEntry(first, "first in name", "socks5", "a.example", 1080, null, null, false, Health.Unknown),
        });
        var info = CookieText.Describe(CookieText.Parse(Sample.SignedIn()), DateTimeOffset.UtcNow);
        PluginFolder.Save(_folder.OldCookies, new object[]
        {
            new { Id = cookie, Name = "Main", Enabled = true, Health = Health.Unknown, Info = info, Version = 3, ChangedAt = DateTimeOffset.UtcNow },
        });
        PluginFolder.Write(Path.Combine(_folder.Cookies, cookie + ".txt"), System.Text.Encoding.UTF8.GetBytes(CookieText.Write(CookieText.Parse(Sample.SignedIn("kept")))));
        // with the Google sign-in this file once held, which is not taken over
        PluginFolder.Save(Path.Combine(_folder.Users, Alice.ToString("N") + ".json"),
            new { Creators = new[] { One }, Google = new { RefreshToken = "refresh" }, Preferences = new UserPreferences(SearchBlocked: true) });
        PluginFolder.Save(Path.Combine(_folder.OldSearches, Alice.ToString("N") + ".json"),
            new { Query = "cats", Saved = new[] { new Video("aaaaaaaaaaa", "t", 5, null, null, "https://i.ytimg.com/x.jpg") }, Found = Array.Empty<Seen>() });

        OldLayout.Move(_folder);
        OldLayout.Move(_folder);   // again: nothing left to do

        Assert.Equal([second, first], Proxies().All().Select(p => p.Id));
        Assert.Equal(("u", "p"), (Proxies().Get(second)!.Username, Proxies().Get(second)!.Password));
        var set = Assert.Single(Cookies().All());
        Assert.Equal((cookie, 3), (set.Id, set.Version));
        Assert.Contains("kept", set.Text);
        var user = new UserStore(_folder).Get(Alice);
        Assert.Equal((ServiceTests.Channel, true), (user.Creators.Single().ChannelId, user.Preferences!.SearchBlocked));
        Assert.False(File.Exists(Path.Combine(_folder.UserFolder(Alice), "google.json")));
        Assert.Equal("cats", new SearchStore(_folder).Get(Alice).Query);
        Assert.False(File.Exists(_folder.OldProxies) || File.Exists(_folder.OldCookies) || Directory.Exists(_folder.OldSearches));
        Assert.Empty(Directory.GetFiles(_folder.Users, "*.json"));
        Assert.Empty(Directory.GetFiles(_folder.Cookies, "*.txt"));
        Assert.Empty(_folder.Damaged);
    }

    [Fact]
    public void What_Google_sign_in_left_behind_is_deleted()
    {
        var files = new[]
        {
            Path.Combine(_folder.UserFolder(Alice), "google.json"), Path.Combine(_folder.UserFolder(Alice), "google.json.copy"),
            Path.Combine(_folder.Settings, "google.json"), Path.Combine(_folder.Settings, "google.json.copy"),
        };
        foreach (var file in files) PluginFolder.Write(file, "refresh-token"u8.ToArray());
        PluginFolder.Save(Path.Combine(_folder.UserFolder(Alice), "creators.json"), new[] { One });
        OldLayout.Move(_folder);
        Assert.All(files, file => Assert.False(File.Exists(file), file));
        Assert.True(File.Exists(Path.Combine(_folder.UserFolder(Alice), "creators.json")));
    }

    [Fact]
    public void An_old_file_that_cannot_be_read_stays_and_counts_as_damaged()
    {
        Damage(_folder.OldProxies);
        var user = Path.Combine(_folder.Users, Alice.ToString("N") + ".json");
        Damage(user);
        OldLayout.Move(_folder);
        Assert.True(File.Exists(_folder.OldProxies) && File.Exists(user));
        Assert.True(Proxies().Configured);   // never direct
        var users = new UserStore(_folder);
        Assert.Equal(UserParts.Preferences | UserParts.Creators, users.Damaged(Alice));
        Assert.Contains(Alice, users.All().Keys);
        Assert.Equal(["proxy", "user"], Damaged(users, new SearchStore(_folder)).All(_ => "alice").Select(d => d.Kind));
    }

    // ── spare copies ────────────────────────────────────────────────────

    [Fact]
    public async Task Every_save_leaves_a_copy_and_deleting_removes_both()
    {
        var users = new UserStore(_folder);
        await users.UpdateAsync(Alice, u => u with { Creators = [One], Preferences = new UserPreferences(MinQuality: 480) }, default);
        var file = Path.Combine(_folder.UserFolder(Alice), "preferences.json");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(file + ".copy"));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file + ".copy"));
        await users.UpdateAsync(Alice, u => u with { Preferences = null }, default);
        Assert.False(File.Exists(file) || File.Exists(file + ".copy"));   // nothing stays behind

        var proxies = Proxies();
        var proxy = proxies.Add(Proxy("a"));
        proxies.Change(proxy.Id, new ProxyForm(null, null, null, null, "u", "new password", null));
        var stored = Path.Combine(_folder.Proxies, proxy.Id + ".json");
        Assert.Contains("new password", File.ReadAllText(stored + ".copy"));
        proxies.Remove(proxy.Id);
        Assert.Empty(Directory.GetFiles(_folder.Proxies));
    }

    [Fact]
    public void A_file_that_was_there_before_gets_its_copy_when_read()
    {
        PluginFolder.Save(Path.Combine(_folder.UserFolder(Alice), "creators.json"), new[] { One });
        new UserStore(_folder).Get(Alice);
        Assert.True(File.Exists(Path.Combine(_folder.UserFolder(Alice), "creators.json.copy")));
    }

    [Fact]
    public async Task A_damaged_file_is_restored_from_its_copy_with_nothing_lost()
    {
        var users = new UserStore(_folder);
        var searches = new SearchStore(_folder);
        var proxies = Proxies();
        await users.UpdateAsync(Alice, u => u with { Creators = [One] }, default);
        await searches.UpdateAsync(Alice, d => d with { Query = "cats" }, default);
        var proxy = proxies.Add(Proxy("a"));
        var files = new[]
        {
            Path.Combine(_folder.UserFolder(Alice), "creators.json"), Path.Combine(_folder.UserFolder(Alice), "search.json"),
            Path.Combine(_folder.Proxies, proxy.Id + ".json"),
        };
        foreach (var file in files) Damage(file);
        var (freshUsers, freshSearches, freshProxies) = (new UserStore(_folder), new SearchStore(_folder), Proxies());
        var damaged = Damaged(freshUsers, freshSearches, proxies: freshProxies);

        var all = damaged.All(_ => "alice");
        Assert.Equal(3, all.Count(d => d.CopyFrom is not null));
        Assert.Empty(freshProxies.All());
        foreach (var one in all) Assert.True(damaged.Restore(one.File));
        Assert.Empty(damaged.All(_ => null));
        Assert.Equal(ServiceTests.Channel, freshUsers.Get(Alice).Creators.Single().ChannelId);
        Assert.Equal("cats", freshSearches.Get(Alice).Query);
        Assert.Equal("a", freshProxies.All().Single().Name);
        Assert.False(damaged.Restore("proxies/" + proxy.Id + ".json"));   // sound again
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{}")]
    public void A_copy_that_would_not_do_is_not_offered(string content)
    {
        var proxy = Proxies().Add(Proxy("a"));
        var file = Path.Combine(_folder.Proxies, proxy.Id + ".json");
        Damage(file, content);
        Damage(file + ".copy", content);
        var damaged = Damaged(new UserStore(_folder), new SearchStore(_folder));
        var one = Assert.Single(damaged.All(_ => null));
        Assert.Null(one.CopyFrom);
        Assert.False(damaged.Restore(one.File));
        Assert.Equal(content, File.ReadAllText(file));
        Assert.True(damaged.Delete(one.File));
        Assert.False(File.Exists(file + ".copy"));
    }

    [Fact]
    public void Damaged_settings_come_back_from_their_copy()
    {
        var first = new SettingsFiles(_folder).Load(Before, NoOldFile);
        first.SearchResults = 7;
        new SettingsFiles(_folder).Save(first);
        Damage(Group("search"));
        var files = new SettingsFiles(_folder);
        var settings = files.Load(Before, NoOldFile);
        Assert.False(settings.EnableSearch);
        var damaged = Damaged(new UserStore(_folder), new SearchStore(_folder), new Live(files, settings));
        var one = Assert.Single(damaged.All(_ => null));
        Assert.NotNull(one.CopyFrom);
        Assert.True(damaged.Restore(one.File));
        Assert.Equal((true, 7), (settings.EnableSearch, settings.SearchResults));
        Assert.Empty(damaged.All(_ => null));
    }

    // ── the secret ──────────────────────────────────────────────────────

    private byte[]? Secret() => new PluginFolder(_folder.Root).Secret();

    [Fact]
    public void The_secret_is_kept_twice_and_either_file_restores_the_other()
    {
        var secret = Secret()!;
        Assert.Equal(32, secret.Length);
        Assert.Equal(64, new FileInfo(_folder.SecretCopy).Length);

        foreach (var broken in new Action[]
        {
            () => File.WriteAllBytes(_folder.SecretFile, []),
            () => File.WriteAllBytes(_folder.SecretFile, new byte[32]),   // the right length, the wrong content
            () => File.Delete(_folder.SecretFile),
            () => File.WriteAllText(_folder.SecretCopy, "rubbish"),
            () => File.Delete(_folder.SecretCopy),   // as an installation from before the copy
        })
        {
            broken();
            Assert.Equal(secret, Secret());
            Assert.Equal(secret, File.ReadAllBytes(_folder.SecretFile));
            Assert.Equal(64, new FileInfo(_folder.SecretCopy).Length);
        }
    }

    [Fact]
    public void With_both_damaged_no_new_secret_is_made_unasked()
    {
        var old = Secret()!;
        File.WriteAllText(_folder.SecretFile, "cut");
        File.WriteAllText(_folder.SecretCopy, "off");
        var folder = new PluginFolder(_folder.Root);
        Assert.Null(folder.Secret());
        Assert.Null(folder.Secret());
        Assert.Equal("cut", File.ReadAllText(_folder.SecretFile));
        var salt = new Jellyfin.Plugin.YouTube.Channels.ItemSalt(folder.Secret);
        Assert.False(salt.Known);

        var damaged = new DamagedFiles(folder, new UserStore(folder), new SearchStore(folder), new ProxyStore(folder), new CookieStore(folder),
            new DownloadStore(folder), () => null, () => _changes++);
        var one = Assert.Single(damaged.All(_ => null));
        Assert.Equal(("secret", "secret", (DateTimeOffset?)null), (one.Kind, one.File, one.CopyFrom));
        Assert.False(damaged.Restore(one.File));

        // a backup put back by hand is taken up
        File.WriteAllBytes(_folder.SecretFile, old);
        Assert.True(salt.Known);
        Assert.Equal(old, folder.Secret());
        Assert.Empty(damaged.All(_ => null));
    }

    [Fact]
    public void Deleting_a_damaged_secret_makes_a_new_one()
    {
        var old = Secret()!;
        File.WriteAllText(_folder.SecretFile, "cut");
        File.Delete(_folder.SecretCopy);
        var damaged = Damaged(new UserStore(_folder), new SearchStore(_folder));
        Assert.True(damaged.Delete(Assert.Single(damaged.All(_ => null)).File));
        Assert.NotEqual(old, _folder.Secret());
        Assert.Empty(damaged.All(_ => null));
    }

    // ── settings ────────────────────────────────────────────────────────

    private string Before => Path.Combine(_folder.Root, "old.xml");

    private static PluginConfiguration? NoOldFile(string path) => null;

    private string Group(string name) => Path.Combine(_folder.Settings, name + ".json");

    [Fact]
    public void Every_setting_is_in_exactly_one_file()
    {
        var stored = SettingsFiles.Groups.Values.SelectMany(g => g).Order(StringComparer.Ordinal);
        var declared = typeof(PluginConfiguration).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal);
        Assert.Equal(declared, stored);
    }

    [Fact]
    public void Settings_are_taken_from_the_old_file_and_saved_group_by_group()
    {
        Damage(Before, "<xml/>");
        var settings = new SettingsFiles(_folder).Load(Before, _ => new PluginConfiguration { MaxHeight = 720, SubtitleLanguages = "de", DownloadKeepDays = 0 });
        Assert.False(File.Exists(Before));
        Assert.Equal(SettingsFiles.Groups.Count, Directory.GetFiles(_folder.Settings, "*.json").Length);
        Assert.Equal((720, "de", 0), (settings.MaxHeight, settings.SubtitleLanguages, settings.DownloadKeepDays));

        settings.SearchResults = 7;
        new SettingsFiles(_folder).Save(settings);
        var again = new SettingsFiles(_folder).Load(Before, NoOldFile);
        Assert.Equal((720, 7, "de"), (again.MaxHeight, again.SearchResults, again.SubtitleLanguages));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"EnableSearch":"yes please"}""")]
    [InlineData("[]")]
    public void A_damaged_group_costs_only_itself_takes_cautious_values_and_is_not_written(string content)
    {
        var files = new SettingsFiles(_folder);
        var first = files.Load(Before, NoOldFile);
        first.MaxHeight = 2160;
        files.Save(first);
        Damage(Group("search"), content);

        var fresh = new SettingsFiles(_folder);
        var settings = fresh.Load(Before, NoOldFile);
        Assert.Equal((2160, false), (settings.MaxHeight, settings.EnableSearch));
        Assert.Equal(Group("search"), Assert.Single(fresh.Damaged).Path);
        settings.EnableSearch = true;
        settings.MaxHeight = 480;
        fresh.Save(settings);
        Assert.Equal((480, false), (settings.MaxHeight, settings.EnableSearch));
        Assert.Equal(content, File.ReadAllText(Group("search")));

        fresh.Reset(Group("search"), settings);
        Assert.Equal((480, true), (settings.MaxHeight, settings.EnableSearch));
        Assert.Empty(fresh.Damaged);
        Assert.True(new SettingsFiles(_folder).Load(Before, NoOldFile).EnableSearch);
    }

    [Fact]
    public void Damaged_download_settings_remove_nothing()
    {
        new SettingsFiles(_folder).Load(Before, NoOldFile);
        Damage(Group("downloads"));
        var settings = new SettingsFiles(_folder).Load(Before, NoOldFile);
        Assert.Equal((0, false), (settings.DownloadKeepDays, settings.AllowDownloads));
    }

    [Fact]
    public void An_unreadable_old_settings_file_is_kept_until_deleted()
    {
        Damage(Before, "<broken");
        var files = new SettingsFiles(_folder);
        var settings = files.Load(Before, NoOldFile);
        Assert.False(settings.EnableSearch);
        files.Save(settings);
        Assert.True(File.Exists(Before));
        Assert.False(Directory.Exists(_folder.Settings));
        files.Reset(Before, settings);
        Assert.True(settings.EnableSearch && !File.Exists(Before));
        Assert.Equal(SettingsFiles.Groups.Count, Directory.GetFiles(_folder.Settings, "*.json").Length);
    }

    [Fact]
    public void A_setting_by_its_earlier_name_is_taken_up_by_its_new_one()
    {
        // the largest quality of automatic downloads is now the preferred resolution of all that ask for none
        var settings = new PluginConfiguration();
        var before = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{ "AutoDownloadMaxHeight": 1080, "DownloadMaxHeight": 2160 }""")!;
        Assert.True(SettingsFiles.TryTake(settings, "downloads", before));
        Assert.Equal((1080, 2160), (settings.DownloadPreferredHeight, settings.DownloadMaxHeight));

        // the new name wins where both are there
        var both = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{ "AutoDownloadMaxHeight": 1080, "DownloadPreferredHeight": 480 }""")!;
        Assert.True(SettingsFiles.TryTake(settings, "downloads", both));
        Assert.Equal(480, settings.DownloadPreferredHeight);
    }

    [Fact]
    public async Task Whether_a_user_may_choose_the_quality_of_a_download_is_kept_and_is_off_for_everybody_at_first()
    {
        var users = new UserStore(_folder);
        Assert.False(users.Get(Alice).Preferences?.ChooseQuality == true);
        await users.UpdateAsync(Alice, d => d with { Preferences = (d.Preferences ?? UserPreferences.Default) with { ChooseQuality = true } }, default);
        Assert.True(new UserStore(_folder).Get(Alice).Preferences?.ChooseQuality);
        Assert.False(new UserStore(_folder).Get(Bob).Preferences?.ChooseQuality == true);
        // as before it was there: an old file has no such value
        Assert.False(JsonSerializer.Deserialize<UserPreferences>("""{ "SearchBlocked": true }""")!.ChooseQuality);
    }
}
