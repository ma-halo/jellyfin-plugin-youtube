using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class PlayNextTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private const string Shared = "aaaaaaaaaaa", OnlyCreator = "bbbbbbbbbbb", OnlySearch = "ccccccccccc";
    private static readonly ItemId Creator = new(ItemKind.CreatorFolder, User, ServiceTests.Channel);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-next-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static Video Video(string id) => new(id, id, 60, null, null, "t");

    [Fact]
    public async Task The_next_follows_the_folder_listed_last_that_has_the_video_else_the_one_that_keeps_it()
    {
        var searches = new SearchStore(new PluginFolder(_root));
        await searches.UpdateAsync(User, d => d.Record("list", [Video(Shared), Video(OnlySearch)], () => new HashSet<string>(), DateTimeOffset.UtcNow, source: "list:PL1"), default);
        var playlist = new ItemId(ItemKind.SearchTerm, User, searches.Get(User).Searches[0].Key);
        var homes = new Dictionary<string, ItemId> { [Shared] = Creator, [OnlyCreator] = Creator, [OnlySearch] = playlist };
        var next = new PlayNext(searches);

        Assert.Equal(Creator, next.FolderOf(User, "tv", Shared, homes));
        next.Listed("tv", playlist);
        Assert.Equal(playlist, next.FolderOf(User, "tv", Shared, homes));
        Assert.Equal(Creator, next.FolderOf(User, "phone", Shared, homes));   // another device looked at nothing
        Assert.Equal(Creator, next.FolderOf(User, "tv", OnlyCreator, homes));   // not in the playlist

        next.Listed("tv", Creator);
        Assert.Equal(Creator, next.FolderOf(User, "tv", Shared, homes));
        Assert.Equal(playlist, next.FolderOf(User, "tv", OnlySearch, homes));   // opened before, and the only one that has it

        // "All videos" has no order to follow
        next.Listed("tv", new ItemId(ItemKind.AllFolder, User, ItemId.AllKey));
        Assert.Equal(Creator, next.FolderOf(User, "tv", Shared, homes));
        Assert.Null(next.FolderOf(User, "tv", "ddddddddddd", homes));
    }

    [Fact]
    public void The_queue_starts_at_the_video_being_played()
    {
        int[] ordered = [5, 4, 3, 2, 1];
        Assert.Equal([3, 2, 1], PlayNext.From(ordered, i => i == 3, null, null));
        Assert.Equal([3, 2], PlayNext.From(ordered, i => i == 3, null, 2));
        Assert.Equal([2, 1], PlayNext.From(ordered, i => i == 3, 1, 100));
        Assert.Equal(ordered, PlayNext.From(ordered, i => i == 9, null, null));
        Assert.Equal(ordered, PlayNext.From(ordered, null, null, null));
    }
}
