using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class SearchTermTests
{
    [Theory]
    [InlineData("yt cats", "cats")]
    [InlineData("  YT   Café  au\tlait ", "Café au lait")]
    [InlineData("Yt 猫 動画", "猫 動画")]
    [InlineData("yt --exec rm", "--exec rm")]
    [InlineData("yt ca\u0000ts\u001b", "cats")]
    public void A_search_starting_with_yt_is_for_YouTube(string given, string expected) => Assert.Equal(expected, SearchTerms.Prefixed(given));

    [Theory]
    [InlineData(null)]
    [InlineData("cats")]
    [InlineData("yt")]
    [InlineData("yt ")]
    [InlineData("yt c")]
    [InlineData("ytcats")]
    [InlineData("yt:cats")]
    [InlineData("cats yt")]
    public void Other_searches_are_not(string? given) => Assert.Null(SearchTerms.Prefixed(given));

    [Fact]
    public void Very_long_searches_are_refused()
    {
        Assert.NotNull(SearchTerms.Clean(new string('a', 100)));
        Assert.Null(SearchTerms.Clean(new string('a', 101)));
        Assert.Null(SearchTerms.Clean(new string(' ', 5000) + "cats"));
    }

    [Fact]
    public void Yt_dlp_is_given_a_search_and_nothing_else()
    {
        Assert.Equal("ytsearch20:cats and dogs", YoutubeAddress.Search("cats and dogs", 20));
        Assert.Equal("ytsearch50:--exec rm", YoutubeAddress.Search("--exec rm", 1000));
        Assert.Throws<ArgumentException>(() => YoutubeAddress.Search("two\nlines", 20));
        Assert.Throws<ArgumentException>(() => YoutubeAddress.Search("", 20));
    }

    [Fact]
    public void Search_entries_name_their_channel()
    {
        var listing = ListingParser.Parse(JsonDocument.Parse("""
            {"entries": [
              {"id": "aaaaaaaaaaa", "title": "One", "duration": 5, "channel": "Cat TV"},
              {"id": "bbbbbbbbbbb", "title": "Two", "live_status": "is_live", "uploader": "Dogs"},
              {"id": "RDaaaaaaaaaaaaaaaa", "title": "Mix"}
            ]}
            """).RootElement);
        Assert.Equal(["Cat TV", "Dogs"], listing.Videos.Select(v => v.Channel));
    }
}

public class LinkAndDescriptionTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=9Kz-qwby4Ew", "9Kz-qwby4Ew", null)]
    [InlineData("https://youtu.be/9Kz-qwby4Ew", "9Kz-qwby4Ew", null)]
    [InlineData("youtu.be/9Kz-qwby4Ew?si=x&t=5", "9Kz-qwby4Ew", null)]
    [InlineData("https://m.youtube.com/shorts/9Kz-qwby4Ew", "9Kz-qwby4Ew", null)]
    [InlineData("https://www.youtube.com/watch?v=cinZTNT468I&list=PLZh8ybOyWaYByD_R2DdxLkFSZo8lqVSgK", null, "PLZh8ybOyWaYByD_R2DdxLkFSZo8lqVSgK")]
    [InlineData("https://youtube.com/playlist?list=PLZh8ybOyWaYByD_R2DdxLkFSZo8lqVSgK", null, "PLZh8ybOyWaYByD_R2DdxLkFSZo8lqVSgK")]
    // an endless mix and "watch later" are not playlists to keep: the video is what was meant
    [InlineData("https://www.youtube.com/watch?v=9Kz-qwby4Ew&list=RD9Kz-qwby4Ew&start_radio=1", "9Kz-qwby4Ew", null)]
    [InlineData("https://www.youtube.com/watch?v=9Kz-qwby4Ew&list=WL", "9Kz-qwby4Ew", null)]
    public void Pasted_addresses_name_a_video_or_a_playlist(string given, string? video, string? list)
    {
        Assert.Equal(new YoutubeLink(video, list), YoutubeAddress.Link(given));
        Assert.Equal(given, SearchTerms.Prefixed("yt " + given));
    }

    [Theory]
    [InlineData("https://www.youtube.com/@LinusTechTips")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://example.com/watch?v=9Kz-qwby4Ew&x=youtube.com/")]
    [InlineData("file:///etc/passwd?youtube.com/")]
    public void Other_addresses_name_nothing(string given)
    {
        Assert.Null(YoutubeAddress.Link(given));
        Assert.Null(SearchTerms.Prefixed("yt " + given));
    }

    [Fact]
    public void Words_with_an_address_among_them_are_still_words()
        => Assert.Equal("what is youtu.be/x", SearchTerms.Wanted(" what is  youtu.be/x"));

    [Fact]
    public void A_description_keeps_its_lines_as_an_overview()
    {
        Assert.Equal("One  \nTwo  \n  \n---  \nindented", Descriptions.Overview("One\r\nTwo\n---\n      indented\u0007\n\n"));
        Assert.Null(Descriptions.Overview("  \n "));
        Assert.Equal(5000, Descriptions.Clean(new string('a', 9000))!.Length);
    }

    [Fact]
    public void Only_our_own_stand_ins_make_way_for_a_description()
    {
        Assert.True(Descriptions.Replaceable(null, "Creator", null));
        Assert.True(Descriptions.Replaceable("Creator", "Creator", null));
        Assert.True(Descriptions.Replaceable("The start of it ...", "Creator", "The start of it ..."));
        Assert.False(Descriptions.Replaceable("What I wrote", "Creator", "The start of it ..."));
    }

    [Fact]
    public void Descriptions_are_read_from_search_results_and_single_videos()
    {
        var one = ListingParser.Single(JsonDocument.Parse("""
            {"id": "9Kz-qwby4Ew", "title": "Paste", "duration": 1002, "live_status": "not_live", "channel": "LTT", "description": "Line one\nLine two"}
            """).RootElement)!;
        Assert.Equal(("Paste", "LTT", "Line one\nLine two"), (one.Title, one.Channel, one.Description));
        Assert.Null(ListingParser.Single(JsonDocument.Parse("""{"id": "9Kz-qwby4Ew", "live_status": "is_upcoming"}""").RootElement));

        var list = ListingParser.PlaylistOf(JsonDocument.Parse("""
            {"title": "Mine", "entries": [
              {"id": "aaaaaaaaaaa", "title": "One", "duration": 5, "description": "snippet ..."},
              {"id": "bbbbbbbbbbb", "title": "[Private video]"}
            ]}
            """).RootElement);
        Assert.Equal(("Mine", "snippet ..."), (list.Title, Assert.Single(list.Videos).Description));
    }
}

public class SearchProviderTests
{
    private static readonly Guid User = Guid.NewGuid();

    private static SearchProviderQuery Query(
        BaseItemKind[]? include = null, BaseItemKind[]? exclude = null, MediaType[]? media = null, Guid? parent = null, Guid? user = null,
        string term = "yt cats")
        => new()
        {
            SearchTerm = term, UserId = user ?? User, IncludeItemTypes = include ?? [], ExcludeItemTypes = exclude ?? [],
            MediaTypes = media ?? [], ParentId = parent,
        };

    [Fact]
    public void Only_the_question_that_includes_videos_is_answered()
    {
        // what Jellyfin Web asks for its "Videos" row, and what search hints and a plain item search ask
        Assert.Equal("cats", YouTubeSearchProvider.Wanted(Query(
            exclude: [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.TvChannel], media: [MediaType.Video])));
        Assert.Equal("cats", YouTubeSearchProvider.Wanted(Query()));
        Assert.Equal("cats", YouTubeSearchProvider.Wanted(Query(include: [BaseItemKind.Video])));
        // its other rows
        Assert.Null(YouTubeSearchProvider.Wanted(Query(include: [BaseItemKind.Movie, BaseItemKind.Series])));
        Assert.Null(YouTubeSearchProvider.Wanted(Query(include: [BaseItemKind.LiveTvProgram])));
        Assert.Null(YouTubeSearchProvider.Wanted(Query(exclude: [BaseItemKind.Video])));
        Assert.Null(YouTubeSearchProvider.Wanted(Query(media: [MediaType.Audio])));
    }

    [Fact]
    public void Not_inside_a_library_without_a_user_or_without_the_prefix()
    {
        Assert.Null(YouTubeSearchProvider.Wanted(Query(parent: Guid.NewGuid())));
        Assert.Null(YouTubeSearchProvider.Wanted(Query(user: Guid.Empty)));
        Assert.Null(YouTubeSearchProvider.Wanted(Query(term: "cats")));
    }
}

/// <summary>Stands in for Jellyfin: listing a folder makes its items match the store. An item lies in one folder.</summary>
internal sealed class FakeShelf(SearchStore store) : ISearchShelf
{
    private readonly Dictionary<(Guid User, ItemKind Kind, string Video), (Guid Id, string Folder)> _items = [];
    private readonly Dictionary<ItemId, Guid> _folders = [];

    public bool Open { get; set; } = true;

    /// <summary>False once nobody follows the creator whose items were made.</summary>
    public bool Followed { get; set; } = true;
    public HashSet<string> Marked { get; } = [];
    public List<ItemId> Listed { get; } = [];

    public IEnumerable<(ItemKind Kind, string Video)> All(Guid user)
    {
        lock (_items) return _items.Keys.Where(k => k.User == user).Select(k => (k.Kind, k.Video)).ToList();
    }

    /// <summary>The key of the folder a search's item lies in; null when there is none.</summary>
    public string? FolderOf(Guid user, string video)
    {
        lock (_items) return _items.TryGetValue((user, ItemKind.FoundResult, video), out var item) ? item.Folder : null;
    }

    public Guid Make(Guid user, ItemKind kind, string video, string folder = "creator")
    {
        lock (_items)
        {
            var id = _items.TryGetValue((user, kind, video), out var had) ? had.Id : Guid.NewGuid();
            _items[(user, kind, video)] = (id, folder);
            return id;
        }
    }

    public Task<bool> OpenToAsync(Guid user) => Task.FromResult(Open);

    public IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds)
    {
        lock (_items)
            return _items.Where(i => i.Key.User == user && videoIds.Contains(i.Key.Video))
                .Select(i => new ShelfItem(i.Value.Id, i.Key.Kind, i.Key.Video)).ToList();
    }

    public IReadOnlySet<string> Started(Guid user) => Marked;

    public HashSet<string> FavouriteVideos { get; } = [];
    public HashSet<string> FavouriteFolders { get; } = [];

    public (IReadOnlySet<string> Videos, IReadOnlySet<string> Folders) Favourites(Guid user) => (FavouriteVideos, FavouriteFolders);

    public Task ListAsync(ItemId folder, CancellationToken cancellationToken)
    {
        lock (_items)
        {
            Listed.Add(folder);
            var data = store.Get(folder.Owner);
            if (folder.Kind == ItemKind.SearchFolder)
            {
                if (!data.IsEmpty) _folders.TryAdd(folder, Guid.NewGuid());
                foreach (var search in data.Searches) _folders.TryAdd(new ItemId(ItemKind.SearchTerm, folder.Owner, search.Key), Guid.NewGuid());
                foreach (var gone in _folders.Keys.Where(f => f.Owner == folder.Owner && f.Kind == ItemKind.SearchTerm && data.Of(f.Key) is null).ToList())
                    Remove(gone);
            }
            else if (folder.Kind == ItemKind.SearchTerm && _folders.ContainsKey(folder))
            {
                // what a creator's folder has stays there
                var wanted = (data.Of(folder.Key)?.Videos ?? []).Select(v => v.Id)
                    .Where(v => data.Home(v)!.Key == folder.Key && !(Followed && _items.ContainsKey((folder.Owner, ItemKind.Recording, v)))).ToList();
                Drop(k => k.User == folder.Owner && k.Kind == ItemKind.FoundResult && _items[k].Folder == folder.Key && !wanted.Contains(k.Video));
                foreach (var video in wanted) Make(folder.Owner, ItemKind.FoundResult, video, folder.Key);
            }
        }

        return Task.CompletedTask;
    }

    public Task ListRootAsync(CancellationToken cancellationToken)
    {
        lock (_items)
            foreach (var gone in _folders.Keys.Where(f => store.Get(f.Owner).IsEmpty).ToList()) Remove(gone);
        return Task.CompletedTask;
    }

    public Guid? FolderId(ItemId folder)
    {
        lock (_items) return _folders.TryGetValue(folder, out var id) ? id : null;
    }

    private void Remove(ItemId folder)
    {
        _folders.Remove(folder);
        Drop(k => k.User == folder.Owner && k.Kind == ItemKind.FoundResult && _items[k].Folder == folder.Key);
    }

    private void Drop(Func<(Guid User, ItemKind Kind, string Video), bool> which)
    {
        foreach (var key in _items.Keys.Where(which).ToList()) _items.Remove(key);
    }
}

public sealed class SearchServiceTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly PluginFolder _folder = new(Path.Combine(Path.GetTempPath(), "ytplugin-search-" + Guid.NewGuid().ToString("N")));
    private readonly FakeYtDlp _ytdlp = new();
    private readonly SearchStore _store;
    private readonly UserStore _users;
    private readonly CreatorFeeds _feeds;
    private readonly FakeShelf _shelf;
    private SearchSettings _settings = new(true, 20, 30);

    public SearchServiceTests()
    {
        _store = new SearchStore(_folder);
        _users = new UserStore(_folder);
        _feeds = new CreatorFeeds(_folder, _ytdlp, NullLogger<CreatorFeeds>.Instance);
        _shelf = new FakeShelf(_store);
        _ytdlp.Search = (query, _) => Task.FromResult<IReadOnlyList<Video>>([Video(query, 1), Video(query, 2)]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder.Root)) Directory.Delete(_folder.Root, recursive: true);
    }

    private static string Id(string query, int n) => (query + new string('_', 11))[..10] + n;

    private static Video Video(string query, int n) => new(Id(query, n), $"{query} {n}", 60, null, null, "https://i.ytimg.com/x.jpg", "Someone");

    private SearchService Service(int settle = 50, int box = 5000, int lookup = 5000)
        => new(_store, _users, _feeds, _ytdlp, _shelf, () => _settings, NullLogger<SearchService>.Instance, new SearchTimings(
            TimeSpan.FromMilliseconds(settle), TimeSpan.FromMilliseconds(box), TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(lookup), TimeSpan.FromMinutes(5)));

    private Guid Item(ItemKind kind, string video) => _shelf.Items(User, [video]).Single(i => i.Kind == kind).ItemId;

    private static readonly ItemId Recent = new(ItemKind.SearchFolder, User, ItemId.RecentKey);

    private static ItemId Term(string term) => new(ItemKind.SearchTerm, User, SearchData.KeyOf(term));

    [Fact]
    public async Task Results_become_items_in_YouTubes_order_and_asking_again_costs_nothing()
    {
        var service = Service();
        var first = await service.BoxAsync(User, "cats", default);
        Assert.Equal([Item(ItemKind.FoundResult, Id("cats", 1)), Item(ItemKind.FoundResult, Id("cats", 2))], first);

        Assert.Equal([Recent, Term("cats")], _shelf.Listed);
        Assert.Equal(first, await service.BoxAsync(User, "Cats", default));
        Assert.Equal(["cats"], _ytdlp.Searched);
        Assert.Equal(["cats"], _store.Get(User).Searches.Select(s => s.Term));
        Assert.NotNull(_shelf.FolderId(Term("cats")));
        // the page shows what was searched on it, not what was typed into Jellyfin's search box
        Assert.Null(service.View(User).Query);
    }

    [Fact]
    public async Task An_earlier_searchs_items_stay()
    {
        var service = Service();
        var cats = await service.BoxAsync(User, "cats", default);
        await service.BoxAsync(User, "dogs", default);
        Assert.Equal(cats, await service.BoxAsync(User, "cats", default));
        Assert.Equal(4, _shelf.All(User).Count());
    }

    [Fact]
    public async Task Asking_several_times_at_once_searches_once()
    {
        var service = Service();
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.BoxAsync(User, "cats", default)));
        Assert.All(all, found => Assert.Equal(all[0], found));
        Assert.Equal(2, all[0].Count);
        Assert.Single(_ytdlp.Searched);
    }

    [Fact]
    public async Task A_half_typed_search_is_dropped_but_another_one_is_not()
    {
        var service = Service(settle: 300);
        var half = service.BoxAsync(User, "ca", default);
        var other = service.BoxAsync(User, "dogs", default);
        var theirs = service.BoxAsync(Guid.NewGuid(), "c", default);
        await Task.Delay(30);
        var whole = service.BoxAsync(User, "cats", default);

        Assert.Empty(await half);
        Assert.Equal(2, (await whole).Count);
        Assert.Equal(2, (await other).Count);
        Assert.Equal(2, (await theirs).Count);
        Assert.DoesNotContain("ca", _ytdlp.Searched);
    }

    [Fact]
    public async Task One_player_leaving_does_not_take_the_answer_from_another()
    {
        var answer = new TaskCompletionSource<IReadOnlyList<Video>>();
        _ytdlp.Search = (_, _) => answer.Task;
        var service = Service();
        using var leaving = new CancellationTokenSource();
        var gone = service.BoxAsync(User, "cats", leaving.Token);
        var stays = service.BoxAsync(User, "cats", default);
        await Task.Delay(200);
        await leaving.CancelAsync();
        Assert.Empty(await gone);
        answer.SetResult([Video("cats", 1)]);
        Assert.Single(await stays);
        Assert.Single(_ytdlp.Searched);
    }

    [Fact]
    public async Task A_search_that_takes_too_long_gives_nothing()
    {
        var stopped = new TaskCompletionSource();
        _ytdlp.Search = async (_, token) =>
        {
            token.Register(() => stopped.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        Assert.Empty(await Service(box: 200, lookup: 600).BoxAsync(User, "cats", default));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));   // yt-dlp does not run for ever
        Assert.Empty(_shelf.All(User));
    }

    [Fact]
    public async Task A_failed_search_gives_nothing_and_is_tried_again()
    {
        var service = Service();
        _ytdlp.Search = (_, _) => Task.FromException<IReadOnlyList<Video>>(new ToolError("yt-dlp: no answer"));
        Assert.Empty(await service.BoxAsync(User, "cats", default));
        _ytdlp.Search = (_, _) => Task.FromResult<IReadOnlyList<Video>>([Video("cats", 1)]);
        Assert.Single(await service.BoxAsync(User, "cats", default));
    }

    [Fact]
    public async Task Nothing_goes_to_YouTube_without_the_channel_or_with_search_off()
    {
        var service = Service();
        _shelf.Open = false;
        Assert.Empty(await service.BoxAsync(User, "cats", default));
        Assert.Equal(403, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "cats", default))).Status);
        _shelf.Open = true;
        _settings = _settings with { Enabled = false };
        Assert.Empty(await service.BoxAsync(User, "cats", default));
        Assert.Equal(409, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "cats", default))).Status);
        Assert.Empty(_ytdlp.Searched);
    }

    [Fact]
    public async Task A_followed_creators_item_is_used_while_the_creator_still_lists_it()
    {
        var followed = Video("cats", 1);
        _ytdlp.Listing = url => new Listing(ServiceTests.Channel, "Creator", null,
            url.EndsWith("/videos", StringComparison.Ordinal) ? [followed] : []);
        await _users.UpdateAsync(User, d => d with { Creators = [new Creator(ServiceTests.Channel, "Creator", null)] }, default);
        await _feeds.GetAsync(ServiceTests.Channel, 30, default);
        var theirs = _shelf.Make(User, ItemKind.Recording, followed.Id);
        var service = Service();

        var found = await service.BoxAsync(User, "cats", default);
        Assert.Equal(theirs, found[0]);
        // the term's folder has both; only the one no creator lists is an item of its own
        Assert.Equal([followed.Id, Id("cats", 2)], _store.Get(User).Searches[0].Videos.Select(v => v.Id));
        Assert.DoesNotContain((ItemKind.FoundResult, followed.Id), _shelf.All(User));

        // unfollowed: that item is about to go, so the search gets its own
        await _users.UpdateAsync(User, d => d with { Creators = [] }, default);
        _shelf.Followed = false;
        found = await service.BoxAsync(User, "cats", default);
        Assert.Equal(Item(ItemKind.FoundResult, followed.Id), found[0]);
    }

    [Fact]
    public async Task Each_term_has_its_folder_and_searching_it_again_brings_it_up_to_date()
    {
        var service = Service();
        var cats = await service.SaveAsync(User, "  Cats ", default);
        var dogs = await service.SaveAsync(User, "dogs", default);
        Assert.NotNull(cats.FolderId);
        Assert.NotEqual(cats, dogs);

        var view = service.View(User);
        Assert.Equal(("dogs", 2, dogs.FolderId!.Value.ToString("N")), (view.Query, view.Searches, view.FolderId));
        Assert.Equal([Id("dogs", 1), Id("dogs", 2)], view.Results.Select(r => r.VideoId));
        Assert.All(view.Results, r => Assert.NotNull(r.ItemId));

        // the folder is named as first typed; the lookup of a term is kept, so this asks nothing again
        Assert.Equal(cats, await service.SaveAsync(User, "cats", default));
        Assert.Equal(["Cats", "dogs"], _store.Get(User).Searches.Select(s => s.Term));
        Assert.Equal(["Cats", "dogs"], _ytdlp.Searched);
        // a search in Jellyfin's box finds the same items
        Assert.Equal(view.Results.Select(r => Guid.Parse(r.ItemId!)), await service.BoxAsync(User, "dogs", default));
    }

    [Fact]
    public async Task A_video_of_two_searches_lies_in_the_older_and_moves_when_that_one_is_deleted()
    {
        var shared = Video("cats", 1);
        _ytdlp.Search = (query, _) => Task.FromResult<IReadOnlyList<Video>>([shared, Video(query, 2)]);
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        await service.SaveAsync(User, "kittens", default);
        var item = Item(ItemKind.FoundResult, shared.Id);
        Assert.Equal(SearchData.KeyOf("cats"), _shelf.FolderOf(User, shared.Id));

        _shelf.Listed.Clear();
        Assert.True(await service.ForgetAsync(User, SearchData.KeyOf("cats"), listed: true, default));

        // the newer folder takes it before the older one goes, so it is the same item
        Assert.Equal([Term("kittens"), Recent], _shelf.Listed.Where(f => f.Kind != ItemKind.LibraryFolder));
        Assert.Equal(item, Item(ItemKind.FoundResult, shared.Id));
        Assert.Equal(SearchData.KeyOf("kittens"), _shelf.FolderOf(User, shared.Id));
        Assert.Null(_shelf.FolderOf(User, Id("cats", 2)));
        Assert.Null(_shelf.FolderId(Term("cats")));
        Assert.Equal(["kittens"], _store.Get(User).Searches.Select(s => s.Term));
    }

    [Fact]
    public async Task Deleting_the_last_search_takes_Recent_searches_with_it()
    {
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        Assert.NotNull(service.RecentFolder(User));
        Assert.False(await service.ForgetAsync(User, SearchData.KeyOf("dogs"), listed: true, default));

        Assert.True(await service.ForgetAsync(User, SearchData.KeyOf("cats"), listed: true, default));
        Assert.Empty(_shelf.All(User));
        Assert.Null(_shelf.FolderId(Recent));
        Assert.Null(service.RecentFolder(User));
        Assert.Null(service.View(User).Query);
        Assert.Empty(_store.Owners());
    }

    [Fact]
    public async Task When_Jellyfin_deletes_a_folder_it_is_not_listed_away_under_it()
    {
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        await service.SaveAsync(User, "dogs", default);
        _shelf.Listed.Clear();
        Assert.True(await service.ForgetAsync(User, SearchData.KeyOf("cats"), listed: false, default));
        Assert.DoesNotContain(Recent, _shelf.Listed);
        Assert.NotNull(_shelf.FolderId(Term("cats")));
        Assert.Equal(["dogs"], _store.Get(User).Searches.Select(s => s.Term));
    }

    [Fact]
    public async Task A_search_on_the_page_that_fails_keeps_the_results_there()
    {
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        _ytdlp.Search = (_, _) => Task.FromResult<IReadOnlyList<Video>>([]);
        Assert.Equal(404, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "nothing", default))).Status);
        _ytdlp.Search = (_, _) => Task.FromException<IReadOnlyList<Video>>(new ToolError("yt-dlp: no answer"));
        Assert.Equal(502, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "broken", default))).Status);
        Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, " ", default))).Status);
        Assert.Equal("cats", service.View(User).Query);
        Assert.Equal(2, service.View(User).Results.Count);
        Assert.Single(_store.Get(User).Searches);
    }

    [Fact]
    public async Task Clearing_removes_every_search()
    {
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        await service.BoxAsync(User, "dogs", default);
        await service.ClearAsync(User, default);
        Assert.Empty(_shelf.All(User));
        Assert.True(_store.Get(User).IsEmpty);
        Assert.Empty(_store.Owners());
    }

    [Fact]
    public async Task Deleting_all_but_favourites_keeps_favourite_videos_and_folders()
    {
        var service = Service();
        await service.SaveAsync(User, "cats", default);
        await service.SaveAsync(User, "dogs", default);
        await service.SaveAsync(User, "owls", default);
        _shelf.FavouriteVideos.Add(Id("cats", 2));
        _shelf.FavouriteFolders.Add(SearchData.KeyOf("dogs"));

        await service.ClearAsync(User, default, keepFavourites: true);

        var data = _store.Get(User);
        Assert.Equal(["dogs", "cats"], data.Searches.Select(s => s.Term));
        Assert.Equal([Id("cats", 2)], data.Of(SearchData.KeyOf("cats"))!.Videos.Select(v => v.Id));
        Assert.Equal(2, data.Of(SearchData.KeyOf("dogs"))!.Videos.Count);
        Assert.Equal([Id("cats", 2), Id("dogs", 1), Id("dogs", 2)], _shelf.All(User).Select(i => i.Video).Order(StringComparer.Ordinal));
        Assert.Null(_shelf.FolderId(Term("owls")));
        Assert.Null(data.Query);   // the page showed "owls", which is gone

        _shelf.FavouriteVideos.Clear();
        _shelf.FavouriteFolders.Clear();
        await service.ClearAsync(User, default, keepFavourites: true);
        Assert.Empty(_shelf.All(User));
        Assert.Null(_shelf.FolderId(Recent));
    }

    [Fact]
    public async Task Searches_survive_a_restart_and_the_revision_follows_the_lists()
    {
        var before = _store.Revision;
        await _store.UpdateAsync(User, d => d.Record("cats", [Video("cats", 1)], None, DateTimeOffset.UtcNow), default);
        var changed = _store.Revision;
        Assert.NotEqual(before, changed);
        await _store.UpdateAsync(User, d => d with { Query = "again" }, default);
        Assert.Equal(changed, _store.Revision);

        var again = new SearchStore(_folder);
        Assert.Equal([User], again.Owners());
        Assert.Equal("cats 1", again.Get(User).Find(Id("cats", 1))?.Title);
        Assert.Equal("cats", again.Get(User).Searches.Single().Term);
    }

    private static IReadOnlySet<string> None() => new HashSet<string>();

    [Fact]
    public void A_term_typed_on_takes_the_place_of_the_one_just_searched()
    {
        var now = DateTimeOffset.UtcNow;
        var data = SearchData.Empty.Record("ca", [Video("ca", 1)], None, now, typed: true);
        data = data.Record("Cats", [Video("cats", 1)], None, now.AddSeconds(2), typed: true);
        Assert.Equal(["Cats"], data.Searches.Select(s => s.Term));

        // later, or searched on purpose, both stay
        Assert.Equal(2, data.Record("cats and dogs", [], None, now.AddMinutes(5), typed: true).Searches.Count);
        Assert.Equal(2, data.Record("cats and dogs", [], None, now.AddSeconds(3)).Searches.Count);
        // and so does one the user has already started watching something of
        Assert.Equal(2, data.Record("cats and dogs", [], () => new HashSet<string> { Id("cats", 1) }, now.AddSeconds(3), typed: true).Searches.Count);
    }

    [Fact]
    public void Old_searches_and_results_go_unless_started_or_marked()
    {
        var now = DateTimeOffset.UtcNow;
        var data = Enumerable.Range(0, SearchData.Newest).Aggregate(
            SearchData.Empty, (d, n) => d.Record($"term {n:000}", [Video($"v{n:000}", 1)], None, now.AddMinutes(n)));
        IReadOnlySet<string> Started() => new HashSet<string> { Id("v000", 1) };

        var more = data.Record("one more", [], Started, now.AddHours(1)).Record("and another", [], Started, now.AddHours(2));
        Assert.Equal(SearchData.Newest + 1, more.Searches.Count);
        Assert.NotNull(more.Of(SearchData.KeyOf("term 000")));
        Assert.Null(more.Of(SearchData.KeyOf("term 001")));

        // searched again, a term keeps what was started although YouTube no longer turns it up
        var again = more.Record("TERM 000", [Video("new", 1)], Started, now.AddHours(3));
        Assert.Equal([Id("new", 1), Id("v000", 1)], again.Searches[0].Videos.Select(v => v.Id));
        Assert.Equal(("term 000", now), (again.Searches[0].Term, again.Searches[0].Made));
    }

    [Fact]
    public void What_earlier_versions_stored_becomes_folders()
    {
        var file = Path.Combine(_folder.UserFolder(User), "search.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var video = """{"Id":"aaaaaaaaaaa","Title":"One","Duration":5,"LiveStatus":null,"Thumbnail":"https://i.ytimg.com/x.jpg"}""";
        File.WriteAllText(file, $$"""
            {"Query":"cats","Saved":[{{video}}],"Found":[{"Video":{{video.Replace("aaaaaaaaaaa", "bbbbbbbbbbb")}},"At":"2026-01-02T03:04:05+00:00"}]}
            """);

        var data = new SearchStore(_folder).Get(User);
        Assert.Equal(["cats", SearchData.Earlier], data.Searches.Select(s => s.Term));
        Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb"], data.Videos.Select(v => v.Id));
        Assert.Equal(("cats", null, null), (data.Query, data.Saved, data.Found));
    }

    private const string List = "PLZh8ybOyWaYByD_R2DdxLkFSZo8lqVSgK";

    [Fact]
    public async Task A_pasted_playlist_gets_a_folder_of_its_name_in_its_order()
    {
        _ytdlp.Playlist = _ => new Playlist("Best of: NewRetroWave", [Video("zebra", 1), Video("apple", 2)]);
        var service = Service();
        var opened = await service.SaveAsync(User, "https://youtube.com/playlist?list=" + List, default);

        var search = Assert.Single(_store.Get(User).Searches);
        Assert.Equal(("Best of: NewRetroWave", true), (search.Term, search.IsPlaylist));
        Assert.Equal([Id("zebra", 1), Id("apple", 2)], search.Videos.Select(v => v.Id));
        Assert.Equal((_shelf.FolderId(new ItemId(ItemKind.SearchTerm, User, search.Key)), null), (opened.FolderId, opened.ItemId));
        Assert.Equal("Best of: NewRetroWave", service.View(User).Query);

        // the address of one of its videos with the list is the same playlist, under the name it has now
        _ytdlp.Playlist = _ => new Playlist("Renamed", [Video("apple", 2)]);
        var other = Service();
        await other.SaveAsync(User, $"https://www.youtube.com/watch?v=cinZTNT468I&list={List}", default);
        Assert.Equal([("Renamed", search.Key)], _store.Get(User).Searches.Select(s => (s.Term, s.Key)));
        Assert.Equal([List, List], _ytdlp.Asked);
        Assert.Empty(_ytdlp.Searched);
        Assert.True(new SearchStore(_folder).Get(User).Searches.Single().IsPlaylist);

        // words that happen to be the playlist's name are a search of their own
        await other.SaveAsync(User, "renamed", default);
        Assert.Equal(2, _store.Get(User).Searches.Count);
    }

    [Fact]
    public async Task A_pasted_video_is_gone_to_and_kept_with_the_other_pasted_ones()
    {
        _ytdlp.One = id => new Video(id, "Thermal paste", 1002, null, "not_live", "https://i.ytimg.com/x.jpg", "Linus Tech Tips", "All about paste");
        var service = Service();
        var first = await service.SaveAsync(User, "https://www.youtube.com/watch?v=9Kz-qwby4Ew", default);
        Assert.Equal((null, Item(ItemKind.FoundResult, "9Kz-qwby4Ew")), (first.FolderId, first.ItemId!.Value));

        // the short form of one the user has: nothing is asked again
        Assert.Equal(first, await service.SaveAsync(User, "https://youtu.be/9Kz-qwby4Ew?si=abc", default));
        Assert.Equal(["9Kz-qwby4Ew"], _ytdlp.Asked);

        await service.SaveAsync(User, "https://youtu.be/aqz-KE-bp_Q", default);
        var links = Assert.Single(_store.Get(User).Searches);
        Assert.Equal((SearchData.LinksName, false), (links.Term, links.IsPlaylist));
        Assert.Equal(["aqz-KE-bp_Q", "9Kz-qwby4Ew"], links.Videos.Select(v => v.Id));
        Assert.Equal("All about paste", links.Videos[1].Description);
    }

    [Fact]
    public async Task Addresses_that_lead_nowhere_are_refused()
    {
        var service = Service();
        Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "https://www.youtube.com/@LinusTechTips", default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "https://youtu.be/9Kz-qwby4Ew", default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<Refusal>(() => service.SaveAsync(User, "https://youtube.com/playlist?list=" + List, default))).Status);
        Assert.Empty(await service.BoxAsync(User, "https://www.youtube.com/@LinusTechTips", default));
        Assert.Empty(_ytdlp.Searched);
        Assert.Empty(_store.Owners());
    }

    [Fact]
    public async Task Jellyfins_search_box_takes_addresses_too()
    {
        _ytdlp.Playlist = _ => new Playlist("Mixed", [Video("cats", 1), Video("dogs", 2)]);
        var found = await Service(settle: 3000, box: 2000).BoxAsync(User, "https://youtube.com/playlist?list=" + List, default);
        Assert.Equal([Item(ItemKind.FoundResult, Id("cats", 1)), Item(ItemKind.FoundResult, Id("dogs", 2))], found);
        Assert.Null(_store.Get(User).Query);
    }

    [Fact]
    public void A_playlists_page_is_cut_after_putting_it_in_order()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        var shuffled = new[] { ids[3], ids[0], ids[4], ids[2], ids[1] };
        Assert.Equal(ids, FolderFilter.InOrder(shuffled, i => i, ids, null, null));
        Assert.Equal([ids[2], ids[3]], FolderFilter.InOrder(shuffled, i => i, ids, 2, 2));
    }

    [Fact]
    public void The_new_item_ids_come_back_as_they_were()
    {
        var salt = new ItemSalt(Enumerable.Repeat((byte)7, 32).ToArray());
        foreach (var id in new[] { Recent, Term("Café au lait: a: b"), new ItemId(ItemKind.FoundResult, User, "aqz-KE-bp_Q") })
        {
            Assert.Equal(id, ItemId.Parse(id.External(salt.For(User))));
            Assert.Equal(id.Kind == ItemKind.FoundResult, id.IsVideo);
        }
    }
}
