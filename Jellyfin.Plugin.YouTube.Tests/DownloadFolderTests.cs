using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public sealed class DownloadFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ytplugin-folder-" + Guid.NewGuid().ToString("N"));
    private string? _chosen;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private DownloadStore Store() => new(new PluginFolder(Path.Combine(_root, "plugin")), configured: () => _chosen);

    private static string Make(string folder, string name = "made.mp4")
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, "video");
        return file;
    }

    [Fact]
    public void Videos_are_kept_in_the_folder_chosen_and_the_old_ones_are_not_seen_there()
    {
        var store = Store();
        Assert.Equal(Path.Combine(_root, "plugin", "downloads"), store.Folder);
        store.Add("aaaaaaaaaaa", "t", 720, "avc1", Make(Path.Combine(_root, "staging")));
        Assert.Single(store.All());

        _chosen = Path.Combine(_root, "chosen", "videos");
        Assert.Equal(_chosen, store.Folder);
        Assert.Empty(store.All());
        Assert.Null(store.Find("aaaaaaaaaaa", 0));
        var revision = store.Revision;
        var added = store.Add("bbbbbbbbbbb", "t", 720, "avc1", Make(Path.Combine(_root, "staging")));
        Assert.Equal(Path.Combine(_chosen, "bbbbbbbbbbb.720.mp4"), store.FileOf(added));
        Assert.True(File.Exists(store.FileOf(added)));
        Assert.NotEqual(revision, store.Revision);

        _chosen = null;   // back to the plugin's own: what is there is seen again
        Assert.Equal(["aaaaaaaaaaa"], store.All().Select(v => v.VideoId));
    }

    [Fact]
    public void Other_files_in_the_folder_are_neither_read_nor_reported_nor_deleted()
    {
        _chosen = Path.Combine(_root, "shared");
        Directory.CreateDirectory(_chosen);
        File.WriteAllText(Path.Combine(_chosen, "settings.json"), "{ not ours");
        File.WriteAllText(Path.Combine(_chosen, "holiday.mp4"), "mine");
        var folder = new PluginFolder(Path.Combine(_root, "plugin"));
        var store = new DownloadStore(folder, configured: () => _chosen);
        store.Add("aaaaaaaaaaa", "t", 720, "avc1", Make(Path.Combine(_root, "staging")));
        Assert.Single(store.All());
        Assert.Empty(folder.Damaged);

        Assert.Equal(1, store.Prune(TimeSpan.FromSeconds(-1)));
        store.ClearTemporary();
        Assert.True(File.Exists(Path.Combine(_chosen, "settings.json")) && File.Exists(Path.Combine(_chosen, "holiday.mp4")));
        Assert.False(File.Exists(Path.Combine(_chosen, "aaaaaaaaaaa.720.mp4")));
    }

    [Fact]
    public void A_folder_that_cannot_be_written_is_reported_and_a_good_one_is_made()
    {
        var store = Store();
        _chosen = Path.Combine(_root, "new", "folder");
        Assert.Null(store.Problem());
        Assert.True(Directory.Exists(_chosen));
        Assert.Empty(Directory.GetFiles(_chosen));   // the test file is gone

        var file = Make(_root, "a-file");
        _chosen = Path.Combine(file, "inside");
        Assert.Contains("cannot be written", store.Problem());
        _chosen = "relative/path";
        Assert.Equal(Path.Combine(_root, "plugin", "downloads"), store.Folder);   // not a folder anybody means
    }

    [Fact]
    public void A_download_is_made_in_a_folder_of_its_own_that_is_cleared_at_start()
    {
        _chosen = Path.Combine(_root, "videos");
        var store = Store();
        var work = store.NewTemporary();
        Assert.StartsWith(Path.Combine(_chosen, ".youtube-plugin-partial"), work);
        File.WriteAllText(Path.Combine(work, "half.part"), "x");
        store.ClearTemporary();
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public void Subtitles_checked_in_advance_are_listed_on_the_items_page_in_the_numbers_the_player_gets()
    {
        var check = new VideoCheck("aaaaaaaaaaa", DateTimeOffset.UtcNow, 720, [], null, null,
            Subtitles: [new OfferedSubtitle("u-en", "eng", "English"), new OfferedSubtitle("u-de", "deu", "German")]);
        var source = new MediaSourceInfo { Type = MediaSourceType.Placeholder };
        MediaInfoFilter.Describe(source, new Expected(Playing.Unknown, "Not known yet"), check, null);
        var subtitles = source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        Assert.Equal([2, 3], subtitles.Select(s => s.Index));
        Assert.Equal(["eng", "deu"], subtitles.Select(s => s.Language));
        Assert.All(subtitles, s => Assert.True(s.IsExternal && s.SupportsExternalStream));
        Assert.Equal(MediaSourceType.Default, source.Type);   // else Jellyfin Web does not show the choice

        var none = new MediaSourceInfo { Type = MediaSourceType.Placeholder };
        MediaInfoFilter.Describe(none, new Expected(Playing.Unknown, "Not known yet"), check with { Subtitles = null }, null);
        Assert.DoesNotContain(none.MediaStreams, s => s.Type == MediaStreamType.Subtitle);
        Assert.Equal(MediaSourceType.Placeholder, none.Type);
    }

    [Fact]
    public void A_check_made_before_subtitles_were_kept_is_asked_once_more_unless_it_failed()
    {
        var old = new VideoCheck("aaaaaaaaaaa", DateTimeOffset.UtcNow, 720, [], null, null);
        Assert.True(old.NeedsSubtitles);
        Assert.False((old with { Subtitles = [] }).NeedsSubtitles);   // looked and found none
        Assert.False((old with { Failures = 1 }).NeedsSubtitles);
        Assert.False((old with { Files = null }).NeedsSubtitles);
    }

    [Theory]
    [InlineData("Cats & \"the\" Dogs", "Cats & the Dogs.mp4")]
    [InlineData("a/b", "ab.mp4")]
    [InlineData("", "video.mp4")]
    public void The_file_is_named_after_the_video(string title, string expected) => Assert.Equal(expected, DownloadFilter.FileName(title));
}
