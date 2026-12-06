using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class BrandingTests : IDisposable
{
    private static readonly Guid User = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-branding-" + Guid.NewGuid().ToString("N"));
    private string? _name;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private Branding Made() => new(new PluginFolder(_root), () => _name, null, NullLogger<Branding>.Instance);

    [Theory]
    [InlineData(null, "YouTube")]
    [InlineData("   ", "YouTube")]
    [InlineData("  Videos\n", "Videos")]
    public void A_name_is_cleaned_and_a_blank_one_is_the_usual_one(string? given, string used)
    {
        _name = given;
        Assert.Equal(used, Made().Name);
    }

    [Fact]
    public void A_long_name_is_cut()
        => Assert.Equal(80, Branding.CleanName(new string('a', 200)).Length);

    [Fact]
    public void The_name_is_a_setting_of_its_own_group_and_does_not_rename_the_channel_itself()
    {
        Assert.Equal([nameof(PluginConfiguration.CollectionName)], SettingsFiles.Groups["display"]);
        Assert.Equal("YouTube", new PluginConfiguration().CollectionName);
        // Jellyfin derives every item id from this
        Assert.Equal("YouTube", YouTubeChannel.ChannelName);
    }

    [Theory]
    [InlineData(ItemKind.LiveFolder, "all", "live")]
    [InlineData(ItemKind.AllFolder, "all", "all")]
    [InlineData(ItemKind.LibraryFolder, ItemId.WatchedKey, "watched")]
    [InlineData(ItemKind.LibraryFolder, ItemId.DownloadedKey, "downloaded")]
    [InlineData(ItemKind.CreatorFolder, "UCx", null)]
    [InlineData(ItemKind.SearchFolder, ItemId.RecentKey, "searches")]
    [InlineData(ItemKind.SearchTerm, "0123456789abcdef", null)]
    public void The_plugins_own_folders_have_a_picture(ItemKind kind, string key, string? picture)
        => Assert.Equal(picture, Branding.PictureOf(new ItemId(kind, User, key)));

    [Fact]
    public void The_plugins_folders_sort_before_the_creators_in_their_own_order()
    {
        var titles = new[]
        {
            new ItemId(ItemKind.LiveFolder, User, ItemId.AllKey), new ItemId(ItemKind.AllFolder, User, ItemId.AllKey),
            new ItemId(ItemKind.LibraryFolder, User, ItemId.WatchedKey), new ItemId(ItemKind.LibraryFolder, User, ItemId.DownloadedKey),
            new ItemId(ItemKind.SearchFolder, User, ItemId.RecentKey),
        }.Select(f => Branding.SortTitleOf(f)!).ToList();
        Assert.Equal(titles.Order(StringComparer.Ordinal), titles);
        Assert.All(titles, t => Assert.True(string.CompareOrdinal(t, "0 a creator") < 0));
        Assert.Null(Branding.SortTitleOf(new ItemId(ItemKind.CreatorFolder, User, "UCx")));
        // a sort title somebody gave a folder is theirs
        Assert.True(Branding.Retitles(null, "!1"));
        Assert.True(Branding.Retitles("!4", "!1"));
        Assert.False(Branding.Retitles("!1", "!1"));
        Assert.False(Branding.Retitles("zzz", "!1"));
    }

    [Fact]
    public void Every_picture_is_written_from_the_plugin_as_a_png()
    {
        var branding = Made();
        foreach (var name in new[] { "collection", "live", "all", "watched", "downloaded", "searches" })
        {
            var path = branding.Picture(name)!;
            Assert.Equal([0x89, 0x50, 0x4E, 0x47], File.ReadAllBytes(path)[..4]);
            Assert.Equal(path, branding.Picture(name));
        }
    }

    [Fact]
    public void Only_a_missing_picture_or_an_earlier_one_of_ours_is_replaced()
    {
        var branding = Made();
        var ours = branding.Picture("live")!;
        Assert.True(branding.Replaces(null, ours));
        Assert.True(branding.Replaces(Path.Combine(Path.GetDirectoryName(ours)!, "live-00000000.png"), ours));
        Assert.False(branding.Replaces(ours, ours));
        // one somebody uploaded in Jellyfin
        Assert.False(branding.Replaces("/config/metadata/library/ab/poster.jpg", ours));
    }
}
