using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class WebClientTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-web-" + Guid.NewGuid().ToString("N"));
    private string _mode = UserAccess.All;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static InstalledPlugin Plugin(Guid id, string version, PluginStatus status) => new(id, new Version(version), status);

    [Fact]
    public void A_plugin_is_missing_inactive_unregistered_or_ok()
    {
        var web = new WebPlugins();
        Assert.Equal(["missing", "missing"], web.Check([]).Select(r => r.State));

        InstalledPlugin[] installed =
        [
            Plugin(WebPlugins.FileTransformation, "3.0.3.0", PluginStatus.Active),
            Plugin(WebPlugins.JavaScriptInjector, "4.1.0.0", PluginStatus.Disabled),
        ];
        var found = web.Check(installed);
        Assert.Equal(["unregistered", "inactive"], found.Select(r => r.State));
        Assert.Equal("Disabled", found[1].Status);

        web.AccountRegistered = true;
        web.HintRegistered = true;
        // a script taken earlier does not make a plugin that is now switched off active
        Assert.Equal(["ok", "inactive"], web.Check(installed).Select(r => r.State));
    }

    [Fact]
    public void Of_several_versions_the_one_that_runs_counts()
    {
        var web = new WebPlugins { HintRegistered = true };
        var injector = web.Check(
        [
            Plugin(WebPlugins.JavaScriptInjector, "5.0.0.0", PluginStatus.Superseded),
            Plugin(WebPlugins.JavaScriptInjector, "4.1.0.0", PluginStatus.Active),
        ])[1];
        Assert.Equal(("ok", "4.1.0.0"), (injector.State, injector.Version));
    }

    [Fact]
    public void The_hint_script_is_in_the_plugin_and_fits_what_JavaScript_Injector_accepts()
    {
        var script = WebInjection.HintScript();
        Assert.Contains("YouTube/me/page", script);
        Assert.InRange(script.Length, 1, 500_000);
    }

    [Fact]
    public async Task Only_a_user_who_is_let_in_and_follows_nobody_is_told_where_to_follow()
    {
        var folder = new PluginFolder(_root);
        var users = new UserStore(folder);
        var access = new UserAccess(users, () => _mode);
        Assert.True(MyYouTubeController.FollowsNobody(users, access, User));

        _mode = UserAccess.Selected;
        Assert.False(MyYouTubeController.FollowsNobody(users, access, User));
        _mode = UserAccess.All;

        await users.UpdateAsync(User, u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        Assert.False(MyYouTubeController.FollowsNobody(users, access, User));
    }

    [Fact]
    public void A_damaged_list_of_creators_is_not_taken_for_an_empty_one()
    {
        var folder = new PluginFolder(_root);
        var file = Path.Combine(folder.UserFolder(User), "creators.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ not json");
        var users = new UserStore(folder);
        Assert.False(MyYouTubeController.FollowsNobody(users, new UserAccess(users, () => _mode), User));
    }

    [Fact]
    public async Task All_videos_shows_every_followed_creators_videos_and_lists_none_of_them_itself()
    {
        const string second = "UCbbbbbbbbbbbbbbbbbbbbbb";
        var folder = new PluginFolder(_root);
        Video Recording(string id) => new(id, "Title " + id, 600, null, null, "https://i.ytimg.com/x.jpg");
        PluginFolder.Save(Path.Combine(folder.Feeds, ServiceTests.Channel + ".json"), new Feed(
            ServiceTests.Channel, "First", null, [Recording("aaaaaaaaaaa"), Recording("bbbbbbbbbbb"), Recording("ccccccccccc")],
            [new Video("liveliveliv", "On air", null, null, "is_live", "https://i.ytimg.com/x.jpg")], default, default, null));
        PluginFolder.Save(Path.Combine(folder.Feeds, second + ".json"), new Feed(
            second, "Second", null, [Recording("ddddddddddd"), Recording("aaaaaaaaaaa")], [], default, default, null));
        var users = new UserStore(folder);
        await users.UpdateAsync(User, u => u with { Creators = [new Creator(ServiceTests.Channel, "First", null), new Creator(second, "Second", null)] }, default);
        var searches = new SearchStore(folder);
        var feeds = new CreatorFeeds(folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance);
        var store = new HistoryStore(folder);
        var catalog = new VideoCatalog(users, feeds, searches, store);
        // two recordings per creator, as the folders list
        var history = new History(store, catalog, users, feeds, searches, new DownloadStore(folder), () => 2);

        var all = history.Videos(User, ItemId.AllKey);
        Assert.Equal(["liveliveliv", "aaaaaaaaaaa", "bbbbbbbbbbb", "ddddddddddd"], all.Select(k => k.Video.Id));
        Assert.Equal(ItemKind.Live, all[0].Kind);
        Assert.Empty(history.Own(User, ItemId.AllKey));
        Assert.All(all, k => Assert.True(history.Homes(User).ContainsKey(k.Video.Id)));
    }

    [Fact]
    public async Task Without_Live_now_no_folder_holds_or_shows_a_live_stream()
    {
        var folder = new PluginFolder(_root);
        PluginFolder.Save(Path.Combine(folder.Feeds, ServiceTests.Channel + ".json"), new Feed(
            ServiceTests.Channel, "Creator", null, [new Video("aaaaaaaaaaa", "Recording", 600, null, null, "https://i.ytimg.com/x.jpg")],
            [new Video("liveliveliv", "On air", null, null, "is_live", "https://i.ytimg.com/x.jpg")], default, default, null));
        var users = new UserStore(folder);
        await users.UpdateAsync(User, u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        var searches = new SearchStore(folder);
        var feeds = new CreatorFeeds(folder, new FakeYtDlp(), NullLogger<CreatorFeeds>.Instance);
        var store = new HistoryStore(folder);
        var live = false;
        var history = new History(store, new VideoCatalog(users, feeds, searches, store), users, feeds, searches, new DownloadStore(folder), () => 30, live: () => live);

        Assert.Equal(["aaaaaaaaaaa"], history.Videos(User, ItemId.AllKey).Select(k => k.Video.Id));
        Assert.DoesNotContain("liveliveliv", history.Homes(User).Keys);
        live = true;
        Assert.Equal(["liveliveliv", "aaaaaaaaaaa"], history.Videos(User, ItemId.AllKey).Select(k => k.Video.Id));
        Assert.True(new PluginConfiguration().ShowLiveNow);
        Assert.Contains(nameof(PluginConfiguration.ShowLiveNow), SettingsFiles.Groups["creators"]);
    }

    [Fact]
    public void The_plugins_own_download_folder_is_made_and_made_again()
    {
        var folder = new PluginFolder(_root);
        var downloads = new DownloadStore(folder);
        downloads.MakeOwn();
        Assert.True(Directory.Exists(folder.Downloads));
        Directory.Delete(folder.Downloads);
        downloads.MakeOwn();
        Assert.True(Directory.Exists(folder.Downloads));
        // a folder somebody chose is theirs to make
        var chosen = Path.Combine(_root, "elsewhere");
        new DownloadStore(folder, configured: () => chosen).MakeOwn();
        Assert.False(Directory.Exists(chosen));
    }

    [Fact]
    public void The_folder_of_all_videos_is_a_folder_with_an_id_of_its_own()
    {
        var id = new ItemId(ItemKind.AllFolder, User, ItemId.AllKey);
        var external = id.External("salt");
        Assert.Equal(id, ItemId.Parse(external));
        Assert.False(id.IsVideo);
        Assert.NotEqual(new ItemId(ItemKind.LiveFolder, User, ItemId.AllKey).External("salt"), external);
    }
}
