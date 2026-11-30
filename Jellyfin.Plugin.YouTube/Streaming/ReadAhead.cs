namespace Jellyfin.Plugin.YouTube.Streaming;

/// <summary>
/// Keeps downloading close to where the player is. Jellyfin only throttles local files: its ffmpeg would fetch the
/// whole rest of a remote video in seconds. After a start or a jump, <paramref name="burstSeconds"/> of video go out at
/// once; after that, <paramref name="speed"/> seconds of video per second, and nothing more while the player is paused.
/// One per track of an HLS playback, or one per playback of a file. Pure: the caller tells the time.
/// </summary>
public sealed class ReadAhead(double burstSeconds, double speed)
{
    private long? _last;
    private double? _front;
    private double _from, _earned;
    private TimeSpan _at;

    /// <summary>A segment was asked for. One that does not follow the last is a jump, and starts over from there.</summary>
    public void Request(long number, double start, TimeSpan now)
    {
        lock (this)
        {
            if (_last is not { } last || number < last || number > last + 2)
            {
                _from = start;
                _earned = 0;
                _at = now;
            }

            _last = number;
        }
    }

    /// <summary>
    /// The part of a file beginning at <paramref name="start"/> was asked for. ffmpeg reads a file's picture and sound
    /// from places a few seconds apart, back and forth: only a move well outside that is a jump.
    /// </summary>
    public void RequestAt(double start, TimeSpan now)
    {
        lock (this)
        {
            if (_front is not { } front || start < front - 20 || start > front + 30)
            {
                _from = start;
                _earned = 0;
                _at = now;
                _front = start;
            }
            else
            {
                _front = Math.Max(front, start);
            }
        }
    }

    /// <summary>Whether the segment beginning at <paramref name="start"/> may go out yet.</summary>
    public bool MayServe(double start, TimeSpan now, bool paused)
    {
        lock (this)
        {
            if (!paused && now > _at) _earned += (now - _at).TotalSeconds * speed;
            _at = now;
            return start <= _from + burstSeconds + _earned;
        }
    }
}
