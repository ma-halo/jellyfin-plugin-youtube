using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class ViewAndFollowTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-follow-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Preferences : IDisplayPreferencesManager
    {
        public Dictionary<string, string?> Stored { get; set; } = [];

        public int Saves { get; private set; }

        public Dictionary<string, string?> ListCustomItemDisplayPreferences(Guid userId, Guid itemId, string client) => new(Stored);

        public void SetCustomItemDisplayPreferences(Guid userId, Guid itemId, string client, Dictionary<string, string?> customPreferences)
        {
            Saves++;
            Stored = customPreferences;
        }

        public DisplayPreferences GetDisplayPreferences(Guid userId, Guid itemId, string client) => throw new NotSupportedException();

        public ItemDisplayPreferences GetItemDisplayPreferences(Guid userId, Guid itemId, string client) => throw new NotSupportedException();

        public IList<ItemDisplayPreferences> ListItemDisplayPreferences(Guid userId, string client) => throw new NotSupportedException();

        public void UpdateDisplayPreferences(DisplayPreferences displayPreferences) => throw new NotSupportedException();

        public void UpdateItemDisplayPreferences(ItemDisplayPreferences itemDisplayPreferences) => throw new NotSupportedException();
    }

    [Fact]
    public void A_folder_is_wide_and_newest_first_until_the_user_chooses_otherwise()
    {
        var preferences = new Preferences();
        var (folder, playlist) = (Guid.NewGuid(), Guid.NewGuid());
        var sorting = new SortDefaults(preferences);
        string? Of(Guid id, string what) => preferences.Stored.GetValueOrDefault($"items-{id:N}-Folder-{what}");

        Assert.Equal(2, sorting.Offer(User, [folder, playlist], new HashSet<Guid> { playlist }));
        Assert.Equal(("logo", "ProductionYear,PremiereDate,SortName", "Descending"), (Of(folder, "imageType"), Of(folder, "sortby"), Of(folder, "sortorder")));
        // a playlist keeps its own order
        Assert.Equal(("logo", null), (Of(playlist, "imageType"), Of(playlist, "sortby")));

        preferences.Stored[$"items-{folder:N}-Folder-imageType"] = "primary";
        preferences.Stored[$"items-{folder:N}-Folder-sortby"] = "SortName";
        Assert.Equal(0, sorting.Offer(User, [folder, playlist], new HashSet<Guid> { playlist }));
        Assert.Equal(("primary", "SortName"), (Of(folder, "imageType"), Of(folder, "sortby")));
        Assert.Equal(1, preferences.Saves);
    }

    [Fact]
    public void Recently_watched_is_by_date_played_also_where_release_date_was_stored_before()
    {
        var folder = Guid.NewGuid();
        var preferences = new Preferences
        {
            Stored = new()
            {
                [$"items-{folder:N}-Folder-sortby"] = "ProductionYear,PremiereDate,SortName",
                [$"items-{folder:N}-Folder-sortorder"] = "Descending",
            },
        };
        var sorting = new SortDefaults(preferences);
        var watched = new HashSet<Guid> { folder };
        (string?, string?) Order() => (preferences.Stored.GetValueOrDefault($"items-{folder:N}-Folder-sortby"),
            preferences.Stored.GetValueOrDefault($"items-{folder:N}-Folder-sortorder"));

        sorting.Offer(User, [folder], byPlayed: watched);
        Assert.Equal(("DatePlayed,SortName", "Descending"), Order());

        // chosen afterwards, it stays
        preferences.Stored[$"items-{folder:N}-Folder-sortby"] = "ProductionYear,PremiereDate,SortName";
        Assert.Equal(0, sorting.Offer(User, [folder], byPlayed: watched));
        Assert.Equal(("ProductionYear,PremiereDate,SortName", "Descending"), Order());

        // and so does a choice made before: only our own earlier default is replaced
        var other = Guid.NewGuid();
        preferences.Stored[$"items-{other:N}-Folder-sortby"] = "SortName";
        sorting.Offer(User, [other], byPlayed: new HashSet<Guid> { other });
        Assert.Equal("SortName", preferences.Stored[$"items-{other:N}-Folder-sortby"]);
    }

    private (ChannelFollowing Following, UserStore Users, FakeYtDlp YtDlp) Made()
    {
        var folder = new PluginFolder(_root);
        var users = new UserStore(folder);
        var ytdlp = new FakeYtDlp();
        var feeds = new CreatorFeeds(folder, ytdlp, NullLogger<CreatorFeeds>.Instance);
        return (new ChannelFollowing(users, feeds, new MyLibrary(users, feeds, ytdlp, () => 5, () => { }), ytdlp), users, ytdlp);
    }

    private static Video Made(string? channelId, string? name = "Creator")
        => new("aaaaaaaaaaa", "t", 5, null, null, "https://i.ytimg.com/x.jpg", name, null, channelId);

    [Fact]
    public async Task A_videos_channel_is_followed_by_its_id()
    {
        var (following, users, _) = Made();
        var video = Made(ServiceTests.Channel);
        Assert.False(following.Follows(User, video));
        await following.FollowAsync(User, video, default);
        Assert.True(following.Follows(User, video));
        Assert.Equal(ServiceTests.Channel, users.Get(User).Creators.Single().ChannelId);
        // another channel of the same name is another channel
        Assert.False(following.Follows(User, Made("UCbbbbbbbbbbbbbbbbbbbbbb")));
    }

    [Fact]
    public async Task Without_an_id_YouTube_is_asked_whose_the_video_is()
    {
        var (following, users, ytdlp) = Made();
        ytdlp.One = _ => Made(ServiceTests.Channel);
        await following.FollowAsync(User, Made(null), default);
        Assert.Equal(["aaaaaaaaaaa"], ytdlp.Asked);
        Assert.Single(users.Get(User).Creators);
        // and by name it is then known as followed
        Assert.True(following.Follows(User, Made(null)));

        ytdlp.One = _ => null;
        Assert.Equal(404, (await Assert.ThrowsAsync<Refusal>(() => following.FollowAsync(User, Made(null, "Other"), default))).Status);
    }

    [Fact]
    public void Search_results_and_single_videos_name_their_channels_id()
    {
        var found = ListingParser.Parse(JsonDocument.Parse($$"""
            {"entries": [{"id": "aaaaaaaaaaa", "title": "One", "duration": 5, "channel_id": "{{ServiceTests.Channel}}"},
                         {"id": "bbbbbbbbbbb", "title": "Two", "duration": 5, "channel_id": "not one"}]}
            """).RootElement);
        Assert.Equal([ServiceTests.Channel, null], found.Videos.Select(v => v.ChannelId));
    }

    private MyLibrary Library(FakeYtDlp ytdlp, UserStore users)
        => new(users, new CreatorFeeds(new PluginFolder(_root), ytdlp, NullLogger<CreatorFeeds>.Instance), ytdlp, () => 5, () => { });

    [Fact]
    public async Task A_handle_that_names_a_channel_follows_it_and_one_that_names_none_is_searched_for()
    {
        var users = new UserStore(new PluginFolder(_root));
        var ytdlp = new FakeYtDlp
        {
            Listing = url => url.Contains("/@nobody", StringComparison.Ordinal)
                ? throw new YtDlp.ToolError("yt-dlp: Unable to download API page: HTTP Error 404: Not Found")
                : new Listing(ServiceTests.Channel, "Creator", null, []),
            Channels = query => [new ChannelHit(ServiceTests.Channel, query, "@x", null, 5, null)],
        };
        var mine = Library(ytdlp, users);

        var (added, channels) = await mine.FindAsync(User, " @Creator ", true, default);
        Assert.Equal(("Creator", 0), (added, channels.Count));
        Assert.Single(users.Get(User).Creators);
        Assert.Empty(ytdlp.ChannelsSearched);

        (added, channels) = await mine.FindAsync(User, "@nobody", true, default);
        Assert.Null(added);
        Assert.Equal("nobody", Assert.Single(channels).Title);

        // words, also with an "@" in front, are only searched for
        await mine.FindAsync(User, "@gamers nexus", true, default);
        await mine.FindAsync(User, "linus", true, default);
        Assert.Equal(["nobody", "gamers nexus", "linus"], ytdlp.ChannelsSearched);

        // without search a handle still follows, and nothing else goes to YouTube
        Assert.Equal(403, (await Assert.ThrowsAsync<Refusal>(() => mine.FindAsync(User, "linus", false, default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<Refusal>(() => mine.FindAsync(User, "@nobody", false, default))).Status);
        Assert.Equal(3, ytdlp.ChannelsSearched.Count);
    }

    [Fact]
    public async Task A_channels_address_follows_it_and_a_wrong_one_is_not_searched_for()
    {
        var users = new UserStore(new PluginFolder(_root));
        var ytdlp = new FakeYtDlp { Listing = _ => new Listing(ServiceTests.Channel, "Creator", null, []) };
        var (added, _) = await Library(ytdlp, users).FindAsync(User, "https://www.youtube.com/@Creator/videos", false, default);
        Assert.Equal("Creator", added);
        Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => Library(ytdlp, users).FindAsync(User, "https://youtu.be/9Kz-qwby4Ew", true, default))).Status);
        Assert.Empty(ytdlp.ChannelsSearched);
    }

    [Fact]
    public async Task A_handle_YouTube_does_not_answer_about_is_not_taken_for_a_wrong_one()
    {
        var users = new UserStore(new PluginFolder(_root));
        var ytdlp = new FakeYtDlp { Listing = _ => throw new YtDlp.ToolError("yt-dlp: Sign in to confirm you're not a bot") };
        var refused = await Assert.ThrowsAsync<Refusal>(() => Library(ytdlp, users).FindAsync(User, "@Creator", true, default));
        Assert.Equal(422, refused.Status);
        Assert.Empty(ytdlp.ChannelsSearched);
    }

    [Fact]
    public void Found_channels_are_read_with_their_pictures_and_subscribers()
    {
        var found = ListingParser.Channels(JsonDocument.Parse($$"""
            {"entries": [
              {"id": "{{ServiceTests.Channel}}", "channel_id": "{{ServiceTests.Channel}}", "title": "Gamers Nexus", "uploader_id": "@GamersNexus",
               "channel_follower_count": 2760000, "description": "PC hardware", "thumbnails": [{"url": "//yt3.ggpht.com/small"}, {"url": "//yt3.ggpht.com/large"}]},
              {"id": "aaaaaaaaaaa", "title": "A video"}
            ]}
            """).RootElement);
        var hit = Assert.Single(found);
        Assert.Equal(("Gamers Nexus", "@GamersNexus", "https://yt3.ggpht.com/large", 2760000L), (hit.Title, hit.Handle, hit.Thumbnail, hit.Followers));
        Assert.Equal("https://www.youtube.com/results?search_query=gamers%20nexus&sp=EgIQAg%3D%3D", YoutubeAddress.ChannelSearch("gamers nexus"));
    }

}
