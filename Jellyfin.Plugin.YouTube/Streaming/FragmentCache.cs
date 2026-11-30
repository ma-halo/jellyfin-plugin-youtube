namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>
/// The last few fragments of files fetched from YouTube, so that a part asked for again (ffmpeg goes back and forth
/// between picture and sound; players re-ask after a pause) is not downloaded twice. Whoever asks for the same one at
/// once shares one download.
/// </summary>
public sealed class FragmentCache(long capacity)
{
    private sealed record Entry((string Video, long Length, int Index) Key, Task<byte[]> Data, int Size);

    private readonly Dictionary<(string, long, int), LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recent = new();
    private long _held;

    public Task<byte[]> GetAsync((string Video, long Length, int Index) key, int size, Func<Task<byte[]>> load)
    {
        Task<byte[]> data;
        lock (_entries)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                return node.Value.Data;
            }

            data = Task.Run(load);
            _entries[key] = _recent.AddFirst(new Entry(key, data, size));
            _held += size;
            while (_held > capacity && _recent.Count > 1) Drop(_recent.Last!);
        }

        // a failed download is tried afresh next time
        _ = data.ContinueWith(
            failed =>
            {
                _ = failed.Exception;
                lock (_entries)
                {
                    if (_entries.TryGetValue(key, out var node) && node.Value.Data == failed) Drop(node);
                }
            },
            CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
        return data;
    }

    private void Drop(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _entries.Remove(node.Value.Key);
        _held -= node.Value.Size;
    }
}
