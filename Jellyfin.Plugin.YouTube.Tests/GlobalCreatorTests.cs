using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

/// <summary>The channels an administrator gives to everyone.</summary>
public sealed class GlobalCreatorTests : IDisposable
{
    private const string Channel = ServiceTests.Channel, Other = "UC-9-kyTW8ZkZNDHQJ6FgpwQ";
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-global-" + Guid.NewGuid().ToString("N"));
    private readonly PluginFolder _folder;
    private readonly UserStore _users;
    private readonly FakeYtDlp _ytdlp = new();
    private readonly CreatorFeeds _feeds;
    private readonly MyLibrary _library;
    private int _changes;

    public GlobalCreatorTests()
    {
        _folder = new PluginFolder(_root);
        _users = new UserStore(_folder);
        _feeds = new CreatorFeeds(_folder, _ytdlp, NullLogger<CreatorFeeds>.Instance);
        _library = new MyLibrary(_users, _feeds, _ytdlp, () => 1, () => _changes++);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static GlobalCreator Global(string id, string title = "Shared") => new(id, title, null);

    private DamagedFiles Damage() => new(_folder, _users, new SearchStore(_folder), new ProxyStore(_folder), new CookieStore(_folder),
        new DownloadStore(_folder), () => null, () => { });

    [Fact]
    public async Task Everyone_has_the_channel_without_it_being_in_their_own_list()
    {
        var revision = _users.Revision;
        await _library.AddForEveryoneAsync("@Creator", default);

        Assert.Equal(Channel, _users.Followed(User).Single().ChannelId);
        Assert.Empty(_users.Get(User).Creators);
        Assert.Equal([Channel], _users.ChannelIds(new HashSet<Guid>()));
        Assert.NotEqual(revision, _users.Revision);   // Jellyfin is to list again
        Assert.Equal(1, _changes);
        // and it is still there after a restart
        Assert.Equal(Channel, new UserStore(new PluginFolder(_root)).Followed(User).Single().ChannelId);
    }

    [Fact]
    public async Task It_takes_nothing_of_a_users_limit_and_is_had_once_when_they_follow_it_too()
    {
        _users.Global.Update(_ => [Global(Other)]);
        await _library.AddAsync(User, "@Creator", default);   // the limit is one
        Assert.Equal([Channel, Other], _users.Followed(User).Select(c => c.ChannelId));

        await _library.AddForEveryoneAsync("@Creator", default);
        Assert.Equal([Channel, Other], _users.Followed(User).Select(c => c.ChannelId));
        _library.RemoveForEveryone(Channel);
        Assert.Equal(Channel, _users.Get(User).Creators.Single().ChannelId);
    }

    [Fact]
    public async Task A_disabled_channel_stays_in_the_list_and_is_nobodys()
    {
        await _library.AddForEveryoneAsync("@Creator", default);
        _library.DisableForEveryone(Channel, true);
        Assert.Empty(_users.Followed(User));
        Assert.Empty(_users.ChannelIds());
        Assert.True(_users.Global.All().Single().Disabled);
        // adding it again does not switch it back on unasked
        Assert.Equal(409, (await Assert.ThrowsAsync<Refusal>(() => _library.AddForEveryoneAsync("@Creator", default))).Status);

        _library.DisableForEveryone(Channel, false);
        Assert.Single(_users.Followed(User));
        Assert.Equal(404, Assert.Throws<Refusal>(() => _library.DisableForEveryone(Other, true)).Status);
        Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => _library.AddForEveryoneAsync("https://youtu.be/9Kz-qwby4Ew", default))).Status);
    }

    [Fact]
    public async Task Its_videos_are_read_and_play_for_a_user_who_follows_nobody()
    {
        var video = new Video("aaaaaaaaaaa", "One", 60, null, null, "https://i.ytimg.com/x.jpg");
        _ytdlp.Listing = url => new Listing(Channel, "Creator", null, url.EndsWith("/videos", StringComparison.Ordinal) ? [video] : []);
        await _library.AddForEveryoneAsync("@Creator", default);
        var checks = new CreatorChecks(_users, _feeds, () => new HashSet<Guid>(), () => new PluginConfiguration(), () => true, () => { });
        await checks.FirstReadAsync(default);

        var item = new ItemId(ItemKind.Recording, User, video.Id);
        var catalog = new VideoCatalog(_users, _feeds, new SearchStore(_folder));
        Assert.Equal("One", catalog.Find(item)?.Title);
        _library.DisableForEveryone(Channel, true);
        Assert.Null(catalog.Find(item));
    }

    [Fact]
    public async Task Folders_are_made_for_those_who_are_let_in_only_while_there_is_a_channel()
    {
        var kept = Guid.NewGuid();
        var mode = UserAccess.Selected;
        var access = new UserAccess(_users, () => mode);
        await _users.UpdateAsync(User, d => d with { Preferences = new UserPreferences(AccessGranted: true) }, default);
        Assert.Empty(access.GlobalAudience([User, kept]));

        _users.Global.Update(_ => [Global(Channel)]);
        Assert.Equal([User], access.GlobalAudience([User, kept]));
        mode = UserAccess.All;
        Assert.Equal([User, kept], access.GlobalAudience([User, kept]));
    }

    [Fact]
    public async Task A_damaged_file_is_listed_left_alone_and_restored()
    {
        _users.Global.Update(_ => [Global(Channel)]);
        File.WriteAllText(_users.Global.File, "cut");
        _users.Reload();

        Assert.True(_users.Global.Damaged);
        Assert.Empty(_users.Followed(User));
        Assert.Equal(409, (await Assert.ThrowsAsync<Refusal>(() => _library.AddForEveryoneAsync("@Creator", default))).Status);
        Assert.Equal(409, Assert.Throws<Refusal>(() => _library.RemoveForEveryone(Channel)).Status);
        Assert.Equal("cut", File.ReadAllText(_users.Global.File));

        var damaged = Damage();
        var one = Assert.Single(damaged.All(_ => null));
        Assert.Equal("channels", one.Kind);
        Assert.True(damaged.Restore(one.File));
        Assert.Equal(Channel, _users.Followed(User).Single().ChannelId);
    }
}
