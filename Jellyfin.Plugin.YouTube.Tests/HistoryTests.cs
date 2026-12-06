using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class HistoryTests : IDisposable
{
    private const string Listed = "aaaaaaaaaaa", Other = "bbbbbbbbbbb", Result = "ddddddddddd", Live = "liveliveliv";
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-history-" + Guid.NewGuid().ToString("N"));
    private readonly FakeYtDlp _ytdlp = new();
    private DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Video Recording(string id, double seconds = 600, DateTimeOffset? published = null)
        => new(id, "Title " + id, seconds, published, null, "https://i.ytimg.com/x.jpg");

    private static ItemId Item(string video, ItemKind kind = ItemKind.Recording) => new(kind, User, video);

    private sealed record Made(History History, HistoryStore Store, UserStore Users, CreatorFeeds Feeds, SearchStore Searches, DownloadStore Downloads, VideoCatalog Catalog);

    private async Task<Made> MadeAsync()
    {
        var folder = new PluginFolder(_root);
        PluginFolder.Save(Path.Combine(folder.Feeds, ServiceTests.Channel + ".json"), new Feed(
            ServiceTests.Channel, "Creator", null, [Recording(Listed), Recording(Other, 20)],
            [new Video(Live, "On air", null, null, "is_live", "https://i.ytimg.com/x.jpg")], _now, _now, null));
        var users = new UserStore(folder);
        await users.UpdateAsync(User, u => u with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        var searches = new SearchStore(folder);
        await searches.UpdateAsync(User, d => d.Record("q", [Recording(Result)], () => new HashSet<string>(), _now), default);
        var feeds = new CreatorFeeds(folder, _ytdlp, NullLogger<CreatorFeeds>.Instance);
        var store = new HistoryStore(folder);
        var downloads = new DownloadStore(folder);
        var catalog = new VideoCatalog(users, feeds, searches, store);
        var history = new History(store, catalog, users, feeds, searches, downloads, () => 30, () => _now);
        return new Made(history, store, users, feeds, searches, downloads, catalog);
    }

    private void Download(DownloadStore downloads, string video)
    {
        var file = Path.Combine(_root, "made.mp4");
        File.WriteAllText(file, "video");
        downloads.Add(video, "t", 720, "avc1", file);
    }

    [Fact]
    public async Task A_video_counts_as_watched_after_half_a_minute_or_half_of_a_short_one()
    {
        var made = await MadeAsync();
        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromSeconds(29));
        await made.History.WatchedAsync(Item(Other), TimeSpan.FromSeconds(9));
        await made.History.WatchedAsync(Item("zzzzzzzzzzz"), TimeSpan.FromSeconds(90));   // not one of this user's
        Assert.Empty(made.History.Videos(User, ItemId.WatchedKey));

        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromSeconds(30));
        _now = _now.AddMinutes(5);
        await made.History.WatchedAsync(Item(Other), TimeSpan.FromSeconds(10));
        var watched = made.History.Videos(User, ItemId.WatchedKey);
        Assert.Equal([Other, Listed], watched.Select(k => k.Video.Id));
        Assert.Equal("Creator", watched[0].Video.Channel);
    }

    [Fact]
    public async Task The_history_keeps_the_latest_and_changes_its_revision_only_when_what_it_holds_does()
    {
        var made = await MadeAsync();
        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromMinutes(1));
        var revision = made.Store.Revision;
        _now = _now.AddHours(1);
        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromMinutes(2));
        Assert.Equal(revision, made.Store.Revision);
        Assert.Equal(_now, made.History.Videos(User, ItemId.WatchedKey).Single().At);
        await made.History.WatchedAsync(Item(Result, ItemKind.SearchResult), TimeSpan.FromMinutes(1));
        Assert.NotEqual(revision, made.Store.Revision);

        // it is there after a restart, the kind of the item included
        var again = new HistoryStore(new PluginFolder(_root));
        Assert.Equal([ItemKind.SearchResult, ItemKind.Recording], again.Get(User).Watched.Select(k => k.Kind));
        Assert.Equal([User], again.Owners());
    }

    [Fact]
    public async Task A_video_no_other_folder_lists_becomes_the_history_folders_own_and_can_still_be_played()
    {
        var made = await MadeAsync();
        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromMinutes(1));
        await made.History.WatchedAsync(Item(Result, ItemKind.SearchResult), TimeSpan.FromMinutes(1));
        Assert.Empty(made.History.Own(User, ItemId.WatchedKey));

        await made.Searches.UpdateAsync(User, _ => SearchData.Empty, default);
        Assert.Equal([Result], made.History.Own(User, ItemId.WatchedKey).Select(k => k.Video.Id));
        Assert.NotNull(made.Catalog.Find(Item(Result, ItemKind.SearchResult)));

        await made.Users.UpdateAsync(User, u => u with { Creators = [] }, default);
        Assert.Equal([Result, Listed], made.History.Own(User, ItemId.WatchedKey).Select(k => k.Video.Id));
        Assert.Equal("Title " + Listed, made.Catalog.Find(Item(Listed))?.Title);
    }

    [Fact]
    public async Task Downloaded_holds_what_is_on_the_server_and_owns_a_video_that_is_in_both()
    {
        var made = await MadeAsync();
        await made.History.WatchedAsync(Item(Listed), TimeSpan.FromMinutes(1));
        await made.History.DownloadedAsync(Item(Listed), Recording(Listed));
        Assert.Empty(made.History.Videos(User, ItemId.DownloadedKey));   // the file is not there

        Download(made.Downloads, Listed);
        Assert.Equal([Listed], made.History.Videos(User, ItemId.DownloadedKey).Select(k => k.Video.Id));
        await made.Users.UpdateAsync(User, u => u with { Creators = [] }, default);
        Assert.Equal([Listed], made.History.Own(User, ItemId.DownloadedKey).Select(k => k.Video.Id));
        Assert.Empty(made.History.Own(User, ItemId.WatchedKey));

        made.Downloads.Delete(Listed);
        await made.History.PruneAsync(User, default);
        Assert.Empty(made.Store.Get(User).Downloaded);
        Assert.Equal([Listed], made.History.Own(User, ItemId.WatchedKey).Select(k => k.Video.Id));
    }

    [Fact]
    public async Task What_was_played_before_starts_the_history_once()
    {
        var made = await MadeAsync();
        await made.History.SeedAsync(User, [(Item(Listed), _now.AddDays(-2)), (Item(Result, ItemKind.SearchResult), _now.AddDays(-1))], default);
        Assert.Equal([Result, Listed], made.History.Videos(User, ItemId.WatchedKey).Select(k => k.Video.Id));
        await made.History.SeedAsync(User, [(Item(Other), _now)], default);
        Assert.Equal(2, made.History.Videos(User, ItemId.WatchedKey).Count);

        var nobody = Guid.NewGuid();
        await made.History.SeedAsync(nobody, [], default);
        Assert.True(made.Store.Exists(nobody));
        Assert.DoesNotContain(nobody, made.Store.Owners());
    }

    [Fact]
    public async Task A_play_that_had_to_download_puts_the_video_under_Downloaded()
    {
        var made = await MadeAsync();
        _ytdlp.Download = (request, _, _) =>
        {
            var file = Path.Combine(request.Folder, "v.mp4");
            File.WriteAllText(file, "video");
            return Task.FromResult(new Downloaded(file, 1280, 720, "avc1"));
        };
        using var streams = new StreamService(_ytdlp, new PlaybackWatcher(null!), () => new StreamSettings(1080, 60, 1.5), new SocketsHttpHandler(),
            NullLogger<StreamService>.Instance);
        var asked = new List<(ItemId Item, string Video)>();
        using var downloader = new Downloader(_ytdlp, made.Downloads, NullLogger<Downloader>.Instance, _ => 100_000_000_000,
            (_, _) => Task.FromResult(FakeStreams.Files(1080)));
        var preparer = new PlayPreparer(streams, downloader, made.Downloads,
            _ => new PlayPreferences(360, true, true, 1080, true, [Codecs.H264]), NullLogger<PlayPreparer>.Instance,
            downloaded: (item, video) => asked.Add((item, video.Id)));

        await preparer.Start(User, Recording(Result), kind: ItemKind.FoundResult).Result;
        Assert.Equal([(Item(Result, ItemKind.FoundResult), Result)], asked);

        // a download that is there already was not asked for by whoever plays it
        var other = Guid.NewGuid();
        await preparer.Start(other, Recording(Result)).Result;
        Assert.Single(asked);
    }

    private sealed class Shelf : IFolderShelf
    {
        public List<string> There { get; } = [];
        public List<ItemId> ListedFolders { get; } = [];

        public IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds) => [];

        public IReadOnlyList<string> Inside(ItemId folder) => There;

        public Task ListAsync(ItemId folder, CancellationToken cancellationToken)
        {
            ListedFolders.Add(folder);
            return Task.CompletedTask;
        }

        public Task CompleteAsync(IReadOnlyCollection<Guid> items, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_video_listed_elsewhere_again_is_handed_over_before_the_history_folder_lets_it_go()
    {
        var made = await MadeAsync();
        var shelf = new Shelf();
        var folder = new ItemId(ItemKind.LibraryFolder, User, ItemId.WatchedKey);
        shelf.There.AddRange([Listed, Result, "zzzzzzzzzzz"]);
        await new FolderViews(made.History, shelf).RefreshAsync(folder, default);
        Assert.Equal(
            [new ItemId(ItemKind.CreatorFolder, User, ServiceTests.Channel), new ItemId(ItemKind.SearchTerm, User, SearchData.KeyOf("q")), folder],
            shelf.ListedFolders);
    }

    [Fact]
    public void A_folder_shows_one_item_for_each_video_and_the_one_it_was_watched_with()
    {
        var recording = Guid.NewGuid();
        var found = Guid.NewGuid();
        var other = Guid.NewGuid();
        Kept Watched(string id, ItemKind kind) => new(Recording(id), kind, _now);
        ShelfItem[] items = [new(recording, ItemKind.Recording, Listed), new(found, ItemKind.FoundResult, Listed), new(other, ItemKind.SearchResult, Other)];
        Assert.Equal([other, found], FolderViews.Pick([Watched(Other, ItemKind.Recording), Watched(Listed, ItemKind.FoundResult), Watched(Result, ItemKind.Recording)], items));
        Assert.Equal([recording], FolderViews.Pick([Watched(Listed, ItemKind.Live)], items));
    }

    [Theory]
    [InlineData(new ItemSortBy[0], new SortOrder[0], true)]
    [InlineData(new[] { ItemSortBy.SortName }, new[] { SortOrder.Ascending }, true)]
    [InlineData(new[] { ItemSortBy.IsFolder, ItemSortBy.SortName }, new[] { SortOrder.Ascending }, true)]
    [InlineData(new[] { ItemSortBy.SortName }, new[] { SortOrder.Descending }, false)]
    [InlineData(new[] { ItemSortBy.DatePlayed, ItemSortBy.SortName }, new[] { SortOrder.Ascending }, false)]
    [InlineData(new[] { ItemSortBy.PremiereDate }, new[] { SortOrder.Ascending }, false)]
    public void Only_the_order_nobody_chose_is_replaced(ItemSortBy[] by, SortOrder[] order, bool usual)
        => Assert.Equal(usual, SortDefaults.IsUsual(by, order));

    [Fact]
    public void Plain_by_name_on_a_web_list_page_was_picked_in_its_sort_menu()
    {
        Assert.False(SortDefaults.IsUsual([ItemSortBy.SortName], [SortOrder.Ascending], webList: true));
        Assert.True(SortDefaults.IsUsual([ItemSortBy.IsFolder, ItemSortBy.SortName], [SortOrder.Ascending], webList: true));
        Assert.True(SortDefaults.IsUsual([], [], webList: true));
    }

    [Fact]
    public void By_name_stays_when_it_was_chosen_in_Jellyfin_Web()
    {
        var folder = Guid.NewGuid();
        Dictionary<string, string?> Stored(string by, string order)
            => new() { [$"items-{folder:N}-Folder-sortby"] = by, [$"items-{folder:N}-Folder-sortorder"] = order };
        Assert.False(SortDefaults.ChoseName(new Dictionary<string, string?>(), folder));
        Assert.True(SortDefaults.ChoseName(Stored("SortName", "Ascending"), folder));
        Assert.True(SortDefaults.ChoseName(Stored("IsFolder,SortName", "Ascending"), folder));
        Assert.False(SortDefaults.ChoseName(Stored("ProductionYear,PremiereDate,SortName", "Descending"), folder));
    }
}

public sealed class ReleaseDateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static Video At(string id, double? daysAgo)
        => new(id, id, 60, daysAgo is { } days ? Now.AddDays(-days) : null, null, "https://i.ytimg.com/x.jpg");

    private static string[] Newest(Dictionary<string, DateTimeOffset> dates) => [.. dates.OrderByDescending(d => d.Value).Select(d => d.Key)];

    [Fact]
    public void Videos_with_the_same_rounded_date_keep_the_order_of_the_list()
    {
        Video[] list = [At("a", 7), At("b", 7), At("c", 7), At("d", 30)];
        var dates = ReleaseDates.InOrder(list, _ => null, _ => null);
        Assert.Equal(["a", "b", "c", "d"], Newest(dates));
        Assert.Equal(4, dates.Values.Distinct().Count());
        Assert.All(dates.Where(d => d.Key != "d"), d => Assert.True(d.Value - Now.AddDays(-7) < TimeSpan.FromMinutes(1)));
        Assert.Equal(dates, ReleaseDates.InOrder(list, _ => null, id => dates[id]));   // nothing moves the next time
    }

    [Fact]
    public void An_exact_date_is_taken_and_the_rounded_ones_around_it_make_room()
    {
        Video[] list = [At("a", 21), At("b", 21), At("c", 21)];
        var exact = Now.AddDays(-17);
        var dates = ReleaseDates.InOrder(list, id => id == "b" ? exact : null, _ => null);
        Assert.Equal(exact, dates["b"]);
        Assert.Equal(["a", "b", "c"], Newest(dates));

        // and a rounded date that is later than an exact one above it moves below it
        var earlier = Now.AddDays(-25);
        dates = ReleaseDates.InOrder(list, id => id == "a" ? earlier : null, _ => null);
        Assert.Equal(["a", "b", "c"], Newest(dates));
    }

    [Fact]
    public void Videos_known_to_the_day_keep_the_order_of_the_list_within_it()
    {
        var noon = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var dates = ReleaseDates.InOrder([At("a", 10), At("b", 10)], _ => noon, _ => null);
        Assert.Equal(["a", "b"], Newest(dates));
        Assert.Equal(noon, dates["b"]);
    }

    [Fact]
    public void A_video_without_a_date_goes_where_the_list_has_it()
    {
        var dates = ReleaseDates.InOrder([At("a", 1), At("b", null), At("c", 3), At("d", null)], _ => null, _ => null);
        Assert.Equal(["a", "b", "c", "d"], Newest(dates));
        Assert.Empty(ReleaseDates.InOrder([At("a", null)], _ => null, _ => null));
    }
}

public sealed class FolderTypeTests
{
    [Fact]
    public void The_channel_and_its_folders_are_folders_and_nothing_else_changes()
    {
        var channel = Guid.NewGuid();
        var dtos = new[]
        {
            new MediaBrowser.Model.Dto.BaseItemDto { Id = channel, Type = Jellyfin.Data.Enums.BaseItemKind.Channel },
            new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), ChannelId = channel, Type = Jellyfin.Data.Enums.BaseItemKind.ChannelFolderItem },
            new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), ChannelId = channel, Type = Jellyfin.Data.Enums.BaseItemKind.Video },
            new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), Type = Jellyfin.Data.Enums.BaseItemKind.Channel },
            new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), ChannelId = Guid.NewGuid(), Type = Jellyfin.Data.Enums.BaseItemKind.ChannelFolderItem },
        };
        foreach (var dto in dtos) FolderTypeFilter.Apply(dto, channel);
        Assert.Equal(
            [Jellyfin.Data.Enums.BaseItemKind.Folder, Jellyfin.Data.Enums.BaseItemKind.Folder, Jellyfin.Data.Enums.BaseItemKind.Video,
             Jellyfin.Data.Enums.BaseItemKind.Channel, Jellyfin.Data.Enums.BaseItemKind.ChannelFolderItem],
            dtos.Select(d => d.Type));
    }
}
