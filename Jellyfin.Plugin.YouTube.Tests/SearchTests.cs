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

/// <summary>Stands in for Jellyfin: listing a folder makes its items match the store.</summary>
internal sealed class FakeShelf(SearchStore store) : ISearchShelf
{
    private readonly Dictionary<(Guid User, ItemKind Kind, string Video), Guid> _items = [];

    public bool Open { get; set; } = true;
    public HashSet<string> Marked { get; } = [];
    public List<string> Listed { get; } = [];

    public IEnumerable<(ItemKind Kind, string Video)> All(Guid user)
    {
        lock (_items) return _items.Keys.Where(k => k.User == user).Select(k => (k.Kind, k.Video)).ToList();
    }

    public Guid Make(Guid user, ItemKind kind, string video)
    {
        lock (_items) return _items.TryGetValue((user, kind, video), out var id) ? id : _items[(user, kind, video)] = Guid.NewGuid();
    }

    public Task<bool> OpenToAsync(Guid user) => Task.FromResult(Open);

    public IReadOnlyList<ShelfItem> Items(Guid user, IReadOnlyCollection<string> videoIds)
    {
        lock (_items)
            return _items.Where(i => i.Key.User == user && videoIds.Contains(i.Key.Video))
                .Select(i => new ShelfItem(i.Value, i.Key.Kind, i.Key.Video)).ToList();
    }

    public IReadOnlySet<string> Started(Guid user) => Marked;

    public Task ListAsync(Guid user, string folderKey, CancellationToken cancellationToken)
    {
        lock (_items) Listed.Add(folderKey);
        var data = store.Get(user);
        var saved = folderKey == ItemId.SavedKey;
        var kind = saved ? ItemKind.SearchResult : ItemKind.FoundResult;
        var wanted = (saved ? data.Saved : data.Found.Select(s => s.Video)).Select(v => v.Id).ToList();
        Drop(k => k.User == user && k.Kind == kind && !wanted.Contains(k.Video));
        foreach (var video in wanted) Make(user, kind, video);
        return Task.CompletedTask;
    }

    public Task ListRootAsync(CancellationToken cancellationToken)
    {
        lock (_items) Listed.Add("root");
        Drop(k => (k.Kind == ItemKind.SearchResult && store.Get(k.User).Saved.Count == 0)
            || (k.Kind == ItemKind.FoundResult && store.Get(k.User).Found.Count == 0));
        return Task.CompletedTask;
    }

    private void Drop(Func<(Guid User, ItemKind Kind, string Video), bool> which)
    {
        lock (_items)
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

    [Fact]
    public async Task Results_become_items_in_YouTubes_order_and_asking_again_costs_nothing()
    {
        var service = Service();
        var first = await service.BoxAsync(User, "cats", default);
        Assert.Equal([Item(ItemKind.FoundResult, Id("cats", 1)), Item(ItemKind.FoundResult, Id("cats", 2))], first);

        Assert.Equal(first, await service.BoxAsync(User, "Cats", default));
        Assert.Equal(["cats"], _ytdlp.Searched);
        Assert.Equal([ItemId.FoundKey], _shelf.Listed);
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
        await _users.UpdateAsync(User, d => d with { Creators = [new Creator(ServiceTests.Channel, "Creator", null, false)] }, default);
        await _feeds.GetAsync(ServiceTests.Channel, 30, default);
        var theirs = _shelf.Make(User, ItemKind.Recording, followed.Id);
        var service = Service();

        var found = await service.BoxAsync(User, "cats", default);
        Assert.Equal(theirs, found[0]);
        Assert.Equal([Id("cats", 2)], _store.Get(User).Found.Select(s => s.Video.Id));

        // unfollowed: that item is about to go, so the search gets its own
        await _users.UpdateAsync(User, d => d with { Creators = [] }, default);
        found = await service.BoxAsync(User, "cats", default);
        Assert.Equal(Item(ItemKind.FoundResult, followed.Id), found[0]);
    }

    [Fact]
    public async Task A_search_on_the_page_replaces_the_one_before()
    {
        var service = Service();
        await service.SaveAsync(User, "  cats ", default);
        await service.SaveAsync(User, "dogs", default);

        var view = service.View(User);
        Assert.Equal("dogs", view.Query);
        Assert.Equal([Id("dogs", 1), Id("dogs", 2)], view.Results.Select(r => r.VideoId));
        Assert.All(view.Results, r => Assert.NotNull(r.ItemId));
        Assert.Equal(2, _shelf.All(User).Count());
        // a search in Jellyfin finds the saved item instead of making a second one
        Assert.Equal(view.Results.Select(r => Guid.Parse(r.ItemId!)), await service.BoxAsync(User, "dogs", default));
        Assert.Empty(_store.Get(User).Found);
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
    }

    [Fact]
    public async Task Clearing_removes_both_kinds_of_results()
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
    public async Task Results_survive_a_restart_and_the_revision_follows_the_lists()
    {
        var before = _store.Revision;
        await _store.UpdateAsync(User, d => d with { Saved = [Video("cats", 1)] }, default);
        var changed = _store.Revision;
        Assert.NotEqual(before, changed);
        await _store.UpdateAsync(User, d => d with { Query = "again" }, default);
        Assert.Equal(changed, _store.Revision);

        var again = new SearchStore(_folder);
        Assert.Equal([User], again.Owners());
        Assert.Equal("cats 1", again.Get(User).Find(Id("cats", 1))?.Title);
    }

    [Fact]
    public void Old_finds_go_unless_started_or_marked()
    {
        var now = DateTimeOffset.UtcNow;
        var old = Enumerable.Range(0, SearchData.Newest).Select(n => new Seen(Video($"v{n:000}", 0), now.AddMinutes(-n - 1))).ToList();
        var asked = 0;
        IReadOnlySet<string> Started()
        {
            asked++;
            return new HashSet<string> { old[^1].Video.Id };
        }

        // a find seen again moves to the front, and nothing has to go
        var same = SearchData.Keep(old, [old[50].Video], Started, now);
        Assert.Equal(SearchData.Newest, same.Count);
        Assert.Equal(old[50].Video.Id, same[0].Video.Id);
        Assert.Equal(0, asked);

        var more = SearchData.Keep(old, [Video("new1", 1), Video("new2", 1)], Started, now);
        Assert.Equal(SearchData.Newest + 1, more.Count);
        Assert.Contains(more, s => s.Video.Id == old[^1].Video.Id);
        Assert.DoesNotContain(more, s => s.Video.Id == old[^2].Video.Id);
    }

    [Fact]
    public void The_new_item_ids_come_back_as_they_were()
    {
        var salt = new ItemSalt(Enumerable.Repeat((byte)7, 32).ToArray());
        foreach (var kind in new[] { ItemKind.SearchFolder, ItemKind.SearchResult, ItemKind.FoundResult })
        {
            var id = new ItemId(kind, User, kind == ItemKind.SearchFolder ? ItemId.SavedKey : "aqz-KE-bp_Q");
            Assert.Equal(id, ItemId.Parse(id.External(salt.For(User))));
            Assert.Equal(kind != ItemKind.SearchFolder, id.IsVideo);
        }
    }
}
