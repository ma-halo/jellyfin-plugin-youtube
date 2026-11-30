using System.Buffers.Binary;

namespace Jellyfin.Plugin.YouTube.Youtube;

/// <summary>One fragment of a source file: where it is, and when it plays (in the file's own units).</summary>
public sealed record SourceFragment(long Offset, int Size, uint Duration, uint Sap);

/// <summary>The start of one of YouTube's files: its description and its index of fragments. Nothing else is needed to lay it out.</summary>
public sealed record Mp4Source(byte[] Ftyp, byte[] Moov, uint Timescale, ulong EarliestTime, IReadOnlyList<SourceFragment> Fragments, long Length);

/// <summary>A fragment's place in the file we present. <c>Track</c> is 1 for the picture, 2 for the sound.</summary>
public sealed record VirtualFragment(uint Track, long SourceOffset, int Size, long Offset, double Start, uint Sequence);

/// <summary>
/// YouTube keeps the picture and the sound of anything above 360p in two files, which no player can be handed as one
/// stream. Both are fragmented MP4 with an index, and their fragments hold no absolute positions, so they can be
/// presented as one ordinary MP4: a new header, then both files' fragments in the order they play, with only the track
/// and sequence numbers rewritten. Any byte range of it maps to ranges of the two files, so a player can seek anywhere
/// and nothing is re-packaged. It is indexed twice, because players look in different places: <c>sidx</c> boxes at the
/// start (ffmpeg, Chromium) and an <c>mfra</c> box at the end (mediabunny, as in the WebGPU player). Pure.
/// </summary>
public sealed class VirtualMp4
{
    private VirtualMp4(byte[] header, IReadOnlyList<VirtualFragment> fragments, byte[] tail)
    {
        Header = header;
        Fragments = fragments;
        Tail = tail;
        FragmentsEnd = fragments[^1].Offset + fragments[^1].Size;
        Length = FragmentsEnd + tail.Length;
    }

    public byte[] Header { get; }

    /// <summary>In file order.</summary>
    public IReadOnlyList<VirtualFragment> Fragments { get; }

    /// <summary>The index at the end of the file (<c>mfra</c>), from <see cref="FragmentsEnd"/> on.</summary>
    public byte[] Tail { get; }

    public long FragmentsEnd { get; }

    public long Length { get; }

    /// <summary>The fragment holding <paramref name="position"/> (0 for a position in the header).</summary>
    public int FragmentAt(long position)
    {
        int low = 0, high = Fragments.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Fragments[middle].Offset <= position) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    // ── reading ──────────────────────────────────────────────────────────────

    private readonly record struct Box(string Type, int Start, int Size, int HeaderSize)
    {
        public int End => Start + Size;
    }

    private static FormatException Unsupported(string why) => new("this MP4 cannot be presented as one file: " + why);

    private static uint U32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d[at..]);

    private static ulong U64(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt64BigEndian(d[at..]);

    private static void Put32(Span<byte> d, int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(d[at..], value);

    private static List<Box> Children(ReadOnlySpan<byte> data, int from, int to)
    {
        var boxes = new List<Box>();
        for (var at = from; at + 8 <= to;)
        {
            var size = U32(data, at);
            if (size < 8 || size > to - at) throw Unsupported("a box is damaged");
            boxes.Add(new Box(Name(data, at), at, (int)size, 8));
            at += (int)size;
        }

        return boxes;
    }

    private static string Name(ReadOnlySpan<byte> data, int at) => System.Text.Encoding.Latin1.GetString(data.Slice(at + 4, 4));

    private static Box Child(ReadOnlySpan<byte> data, Box parent, string type)
        => Children(data, parent.Start + parent.HeaderSize, parent.End).FirstOrDefault(b => b.Type == type) is { Size: > 0 } found
            ? found
            : throw Unsupported($"it has no {type} box");

    /// <summary>
    /// Reads the head of a file. Null with <paramref name="needed"/> set when <paramref name="head"/> stops before the
    /// end of the index. Throws <see cref="FormatException"/> for a file that cannot be used.
    /// </summary>
    public static Mp4Source? Read(ReadOnlySpan<byte> head, long length, out long needed)
    {
        needed = 0;
        byte[]? ftyp = null, moov = null;
        for (long at = 0; ;)
        {
            if (at + 8 > head.Length)
            {
                needed = at + 65536;
                return needed <= length ? null : throw Unsupported("it has no index");
            }

            var size = U32(head, (int)at);
            var type = Name(head, (int)at);
            if (size < 8) throw Unsupported("a box is damaged");
            if (type is "moof" or "mdat") throw Unsupported("it has no index before its media");
            if (at + size > head.Length)
            {
                needed = at + size;
                return needed <= length ? null : throw Unsupported("a box runs past the end");
            }

            var box = head.Slice((int)at, (int)size);
            if (type == "ftyp") ftyp = box.ToArray();
            else if (type == "moov") moov = box.ToArray();
            else if (type == "sidx")
            {
                if (ftyp is null || moov is null) throw Unsupported("its description comes after its index");
                return Index(ftyp, moov, box, at + size, length);
            }

            at += size;
        }
    }

    private static Mp4Source Index(byte[] ftyp, byte[] moov, ReadOnlySpan<byte> sidx, long end, long length)
    {
        var version = sidx[8];
        if (version > 1 || sidx.Length < (version == 0 ? 32 : 40)) throw Unsupported("its index is of an unknown form");
        var timescale = U32(sidx, 16);
        var earliest = version == 0 ? U32(sidx, 20) : U64(sidx, 20);
        var first = version == 0 ? U32(sidx, 24) : U64(sidx, 28);
        var at = version == 0 ? 28 : 36;
        var count = BinaryPrimitives.ReadUInt16BigEndian(sidx[(at + 2)..]);
        at += 4;
        if (timescale == 0 || count == 0 || sidx.Length != at + (count * 12)) throw Unsupported("its index is damaged");

        var fragments = new SourceFragment[count];
        var offset = end + (long)first;
        for (var i = 0; i < count; i++, at += 12)
        {
            var size = U32(sidx, at);
            if (size >> 31 != 0) throw Unsupported("its index points at further indexes");
            if (size == 0 || size > 100_000_000) throw Unsupported("a fragment has an impossible size");
            fragments[i] = new SourceFragment(offset, (int)size, U32(sidx, at + 4), U32(sidx, at + 8));
            offset += size;
        }

        return offset == length
            ? new Mp4Source(ftyp, moov, timescale, earliest, fragments, length)
            : throw Unsupported("its index does not cover the whole file");
    }

    // ── building ─────────────────────────────────────────────────────────────

    public static VirtualMp4 Build(Mp4Source video, Mp4Source audio)
    {
        var moov = Moov(video.Moov, audio.Moov);

        var all = Timed(1, video).Concat(Timed(2, audio)).OrderBy(f => f.Start).ThenBy(f => f.Track).ToList();
        // the picture's first fragment leads: its index (written last) then points at it directly, see below
        var lead = all.FindIndex(f => f.Track == 1);
        var first = all[lead];
        all.RemoveAt(lead);
        all.Insert(0, first);

        var videoIndex = IndexSize(video);
        var audioIndex = IndexSize(audio);
        var headerLength = video.Ftyp.Length + moov.Length + audioIndex + videoIndex;
        var fragments = new List<VirtualFragment>(all.Count);
        long offset = headerLength;
        foreach (var f in all)
        {
            fragments.Add(new VirtualFragment(f.Track, f.Source.Offset, f.Source.Size, offset, f.Start, (uint)fragments.Count + 1));
            offset += f.Source.Size;
        }

        var tail = EndIndex([(1, video, MediaScale(video.Moov)), (2, audio, MediaScale(audio.Moov))], fragments);
        var length = offset + tail.Length;

        // ffmpeg (and so Chromium) trusts the index, and does not walk the whole file, only if the index right before
        // the first fragment starts at it (distance 0) and reaches the very end: so the sound's index comes first, and
        // both count the end index in (ffmpeg then never has to go and read it)
        var header = new byte[headerLength];
        video.Ftyp.CopyTo(header, 0);
        moov.CopyTo(header, video.Ftyp.Length);
        var at = video.Ftyp.Length + moov.Length;
        WriteIndex(header.AsSpan(at, audioIndex), 2, audio, fragments, at + audioIndex, length);
        at += audioIndex;
        WriteIndex(header.AsSpan(at, videoIndex), 1, video, fragments, at + videoIndex, length);
        return new VirtualMp4(header, fragments, tail);
    }

    private static uint MediaScale(byte[] moov)
    {
        var root = new Box("moov", 0, moov.Length, 8);
        var mdhd = Child(moov, Child(moov, Child(moov, root, "trak"), "mdia"), "mdhd").Start;
        return U32(moov, mdhd + (moov[mdhd + 8] == 1 ? 28 : 20));
    }

    /// <summary>For each track, when each fragment begins (in the track's time units) and where it is.</summary>
    private static byte[] EndIndex(IReadOnlyList<(uint Track, Mp4Source Source, uint Scale)> tracks, List<VirtualFragment> all)
    {
        const int Entry = 19;
        var tables = tracks.Select(t =>
        {
            var mine = all.Where(f => f.Track == t.Track).ToList();
            var body = new byte[16 + (mine.Count * Entry)];
            body[0] = 1;   // 64-bit times and positions
            Put32(body, 4, t.Track);
            Put32(body, 12, (uint)mine.Count);
            var time = t.Source.EarliestTime;
            for (var i = 0; i < mine.Count; i++)
            {
                var entry = body.AsSpan(16 + (i * Entry), Entry);
                BinaryPrimitives.WriteUInt64BigEndian(entry, (ulong)((UInt128)time * t.Scale / t.Source.Timescale));
                BinaryPrimitives.WriteUInt64BigEndian(entry[8..], (ulong)mine[i].Offset);
                entry[16] = entry[17] = entry[18] = 1;   // its first run's first sample
                time += t.Source.Fragments[i].Duration;
            }

            return Wrap("tfra", body);
        }).ToList();
        // the last four bytes say how far back the index begins
        var size = 8 + tables.Sum(t => t.Length) + 16;
        var last = new byte[8];
        Put32(last, 4, (uint)size);
        return Wrap("mfra", [.. tables, Wrap("mfro", last)]);
    }

    private static IEnumerable<(uint Track, double Start, SourceFragment Source)> Timed(uint track, Mp4Source source)
    {
        var time = source.EarliestTime;
        foreach (var fragment in source.Fragments)
        {
            yield return (track, (double)time / source.Timescale, fragment);
            time += fragment.Duration;
        }
    }

    private static bool Wide(Mp4Source source) => source.EarliestTime > uint.MaxValue;

    private static int IndexSize(Mp4Source source) => (Wide(source) ? 40 : 32) + (source.Fragments.Count * 12);

    private static void WriteIndex(Span<byte> box, uint track, Mp4Source source, List<VirtualFragment> all, long boxEnd, long length)
    {
        var mine = all.Where(f => f.Track == track).ToList();
        Put32(box, 0, (uint)box.Length);
        "sidx"u8.CopyTo(box[4..]);
        box[8] = (byte)(Wide(source) ? 1 : 0);
        Put32(box, 12, track);
        Put32(box, 16, source.Timescale);
        int at;
        if (Wide(source))
        {
            BinaryPrimitives.WriteUInt64BigEndian(box[20..], source.EarliestTime);
            BinaryPrimitives.WriteUInt64BigEndian(box[28..], (ulong)(mine[0].Offset - boxEnd));
            at = 36;
        }
        else
        {
            Put32(box, 20, (uint)source.EarliestTime);
            Put32(box, 24, checked((uint)(mine[0].Offset - boxEnd)));
            at = 28;
        }

        BinaryPrimitives.WriteUInt16BigEndian(box[(at + 2)..], checked((ushort)mine.Count));
        at += 4;
        for (var i = 0; i < mine.Count; i++, at += 12)
        {
            // an entry spans up to the next fragment of the same track, over any of the other's in between
            var span = (i + 1 < mine.Count ? mine[i + 1].Offset : length) - mine[i].Offset;
            if (span > int.MaxValue) throw Unsupported("its fragments are too far apart");
            Put32(box, at, (uint)span);
            Put32(box, at + 4, source.Fragments[i].Duration);
            Put32(box, at + 8, source.Fragments[i].Sap);
        }
    }

    private static byte[] Wrap(string type, params byte[][] content)
    {
        var box = new byte[8 + content.Sum(c => c.Length)];
        Put32(box, 0, (uint)box.Length);
        System.Text.Encoding.Latin1.GetBytes(type, box.AsSpan(4, 4));
        var at = 8;
        foreach (var part in content)
        {
            part.CopyTo(box, at);
            at += part.Length;
        }

        return box;
    }

    private static byte[] Copy(byte[] data, Box box) => data.AsSpan(box.Start, box.Size).ToArray();

    /// <summary>The picture's description, with the sound's track added to it as track 2.</summary>
    private static byte[] Moov(byte[] video, byte[] audio)
    {
        var v = new Box("moov", 0, video.Length, 8);
        var a = new Box("moov", 0, audio.Length, 8);
        if (Children(video, 8, video.Length).Count(b => b.Type == "trak") != 1 || Children(audio, 8, audio.Length).Count(b => b.Type == "trak") != 1)
            throw Unsupported("a file holds more than one track");

        var mvhd = Copy(video, Child(video, v, "mvhd"));
        var movieScale = U32(mvhd, mvhd[8] == 1 ? 28 : 20);
        var audioMvhd = Child(audio, a, "mvhd");
        var audioScale = U32(audio, audioMvhd.Start + (audio[audioMvhd.Start + 8] == 1 ? 28 : 20));
        if (movieScale == 0 || audioScale == 0) throw Unsupported("a file has no time scale");
        Put32(mvhd, mvhd.Length - 4, 3);   // the next free track number

        var videoTrack = Track(Copy(video, Child(video, v, "trak")), 1, movieScale, movieScale);
        var audioTrack = Track(Copy(audio, Child(audio, a, "trak")), 2, audioScale, movieScale);

        var videoExtends = Child(video, v, "mvex");
        var kept = Children(video, videoExtends.Start + 8, videoExtends.End).Where(b => b.Type != "trex").Select(b => Copy(video, b));
        var defaults = new[] { (video, Child(video, videoExtends, "trex"), 1u), (audio, Child(audio, Child(audio, a, "mvex"), "trex"), 2u) }
            .Select(t =>
            {
                var box = Copy(t.Item1, t.Item2);
                Put32(box, 12, t.Item3);
                return box;
            });
        var mvex = Wrap("mvex", [.. kept, .. defaults]);
        return Wrap("moov", mvhd, videoTrack, audioTrack, mvex);
    }

    /// <summary>A track renumbered, its lengths restated in the movie's time units.</summary>
    private static byte[] Track(byte[] trak, uint number, uint from, uint to)
    {
        var root = new Box("trak", 0, trak.Length, 8);
        var tkhd = Child(trak, root, "tkhd").Start;
        var wide = trak[tkhd + 8] == 1;
        Put32(trak, tkhd + (wide ? 28 : 20), number);
        Rescale(trak, tkhd + (wide ? 36 : 28), wide, from, to);
        var edits = Children(trak, 8, trak.Length).FirstOrDefault(b => b.Type == "edts");
        if (edits.Size > 0 && from != to)
        {
            var list = Child(trak, edits, "elst").Start;
            var long64 = trak[list + 8] == 1;
            var count = U32(trak, list + 12);
            for (var i = 0; i < count; i++) Rescale(trak, list + 16 + (i * (long64 ? 20 : 12)), long64, from, to);
        }

        return trak;
    }

    private static void Rescale(byte[] data, int at, bool wide, uint from, uint to)
    {
        if (wide) BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(at), (ulong)((UInt128)U64(data, at) * to / from));
        else Put32(data, at, (uint)Math.Min(uint.MaxValue, (ulong)U32(data, at) * to / from));
    }

    // ── fragments ────────────────────────────────────────────────────────────

    /// <summary>Rewrites a fragment, as fetched, for its place in the presented file.</summary>
    public static void Patch(byte[] fragment, uint sequence, uint track)
    {
        var boxes = Children(fragment, 0, fragment.Length);
        if (boxes.Count == 0 || !boxes.Any(b => b.Type == "moof")) throw Unsupported("a fragment is not where the index says");
        foreach (var moof in boxes.Where(b => b.Type == "moof"))
        {
            foreach (var child in Children(fragment, moof.Start + 8, moof.End))
            {
                if (child.Type == "mfhd") Put32(fragment, child.Start + 12, sequence);
                if (child.Type != "traf") continue;
                var header = Child(fragment, child, "tfhd").Start;
                if ((fragment[header + 11] & 1) != 0) throw Unsupported("a fragment holds a position in its own file");
                Put32(fragment, header + 12, track);
            }
        }
    }
}
