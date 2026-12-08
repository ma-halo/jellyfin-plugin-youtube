using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>
/// A creator an administrator gave to everyone who may use the plugin. A disabled one is kept but not shown.
/// <c>Download</c>: how many of its newest videos are downloaded by themselves; null leaves the server's setting.
/// </summary>
public sealed record GlobalCreator(string ChannelId, string Title, string? Thumbnail, bool Disabled = false, int? Download = null);

/// <summary>
/// The channels for everyone, in <c>global-creators.json</c>. They are not copied into anybody's own list: what a user
/// has is put together when asked for (see <see cref="UserStore.Followed"/>).
/// <para>
/// A damaged file reads as empty and cannot be changed until an administrator restores or deletes it.
/// </para>
/// </summary>
public sealed class GlobalCreators(PluginFolder folder)
{
    private readonly Lock _gate = new();
    private IReadOnlyList<GlobalCreator>? _list;
    private long _revision;

    public string File => Path.Combine(folder.Root, "global-creators.json");

    /// <summary>Changes whenever the list does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public bool Damaged
    {
        get
        {
            All();
            return folder.IsDamaged(File);
        }
    }

    public IReadOnlyList<GlobalCreator> All()
    {
        lock (_gate)
        {
            if (_list is not null) return _list;
            var read = folder.LoadKept<List<GlobalCreator>>(File,
                list => list.All(c => c is { Title: not null } && YoutubeAddress.IsChannelId(c.ChannelId)));
            // what is damaged is read again next time: it may have been deleted meanwhile
            return folder.IsDamaged(File) ? [] : _list = read ?? [];
        }
    }

    /// <summary>Those every user has now.</summary>
    public IReadOnlyList<Creator> Enabled => All().Where(c => !c.Disabled).Select(c => new Creator(c.ChannelId, c.Title, c.Thumbnail)).ToList();

    /// <summary>Changes the list; saved before it is seen. A damaged file is refused.</summary>
    public void Update(Func<IReadOnlyList<GlobalCreator>, IReadOnlyList<GlobalCreator>> change)
    {
        lock (_gate)
        {
            var before = All();
            var next = change(before);
            // a damaged file reads as empty: saving is refused by the folder, whatever the change
            if (!folder.IsDamaged(File) && before.SequenceEqual(next)) return;
            folder.Keep(File, next);
            _list = next;
            Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>After a file was deleted or restored: it is read again.</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _list = null;
            Interlocked.Increment(ref _revision);
        }
    }
}
