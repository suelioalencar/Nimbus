using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Nimbus.Launcher;

// Compact storage for UniversalFileIndex. Plain C# (no WPF, no P/Invoke) so the unit tests can compile it directly.
//
// Layout of one drive (IndexSegment):
//  - Entries   : IndexEntry (24 bytes) in fixed-size chunks (no huge array, no copy while growing).
//  - Names     : every file/folder name lives once, in its original case, in a pooled array. Names that are all Latin-1 (and at
//                most 255 chars) go to a byte pool (1 byte per char), the rest to a char pool. Each name is stored as
//                [length][chars...], and an entry only keeps a 32-bit reference (bit 31 = char pool, chunk number + offset).
//                There is no lowercase copy: it is made on the fly, only for entries that pass the letter-mask prefilter.
//  - Folders   : (parent folder, name reference) records; the full path is rebuilt on demand (for a result, or for a query
//                that looks at the path) and cached per worker, since the entries of one folder are contiguous.
// Builders hand their chunk arrays to the segment they publish (shared, with a count), so a snapshot costs a handful of
// references instead of a copy of everything.

[StructLayout(LayoutKind.Sequential)]
internal struct IndexEntry
{
    public const uint DirMask = 0x00FF_FFFFu;
    public const uint FlagDir = 1u << 24;
    public const uint FlagNoise = 1u << 25;

    /// <summary>Reference to the name in the segment's pools (see <see cref="IndexSegment.GetName"/>).</summary>
    public uint NameRef;
    public uint Mask;
    /// <summary>Last write time, Unix seconds (0 = unknown), clamped to the uint range (year 2106).</summary>
    public uint ModifiedUnix;
    /// <summary>Folder index in the low 24 bits, FlagDir and FlagNoise above.</summary>
    public uint DirFlags;
    public long SizeBytes;

    public readonly int DirIdx => (int)(DirFlags & DirMask);
    public readonly bool IsDir => (DirFlags & FlagDir) != 0;
    public readonly bool IsNoise => (DirFlags & FlagNoise) != 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DirRec
{
    /// <summary>Index of the parent folder (always lower than this one), or -1 for the drive root.</summary>
    public int Parent;
    public uint NameRef;
}

internal readonly struct RawFsItem
{
    public readonly string Name;
    public readonly bool IsDir;
    public readonly bool IsNoise;
    public readonly long SizeBytes;
    public readonly long ModifiedUnix;

    public RawFsItem(string name, bool isDir, bool isNoise, long sizeBytes, long modifiedUnix)
    {
        Name = name;
        IsDir = isDir;
        IsNoise = isNoise;
        SizeBytes = sizeBytes;
        ModifiedUnix = modifiedUnix;
    }
}

internal readonly struct SegHit
{
    public readonly int SegIdx;
    public readonly int EntryIdx;
    public readonly int Rank;
    public readonly int NameLen;
    public readonly long ModifiedUnix;

    public SegHit(int segIdx, int entryIdx, int rank, int nameLen, long modifiedUnix)
    {
        SegIdx = segIdx;
        EntryIdx = entryIdx;
        Rank = rank;
        NameLen = nameLen;
        ModifiedUnix = modifiedUnix;
    }
}

internal sealed class WorstFirstSegHitComparer : IComparer<SegHit>
{
    public static readonly WorstFirstSegHitComparer Instance = new();

    public int Compare(SegHit a, SegHit b) => CompareBetter(b, a);

    public static int CompareBetter(SegHit a, SegHit b)
    {
        int c = a.Rank.CompareTo(b.Rank);
        if (c != 0) return c;
        c = b.ModifiedUnix.CompareTo(a.ModifiedUnix);
        if (c != 0) return c;
        c = a.NameLen.CompareTo(b.NameLen);
        if (c != 0) return c;
        c = a.SegIdx.CompareTo(b.SegIdx);
        return c != 0 ? c : a.EntryIdx.CompareTo(b.EntryIdx);
    }
}

internal static class NamePools
{
    public const int NarrowShift = 21;               // 2 MB byte chunks, up to 1024 of them
    public const int NarrowChunk = 1 << NarrowShift;
    public const int MaxNarrowChunks = 1 << (31 - NarrowShift);
    public const int WideShift = 20;                 // 1M-char chunks (2 MB), up to 2048 of them
    public const int WideChunk = 1 << WideShift;
    public const int MaxWideChunks = 1 << (31 - WideShift);
    public const uint WideBit = 0x8000_0000u;
    public const int MaxNarrowNameLength = 255;
    public const int MaxNameLength = ushort.MaxValue;
}

/// <summary>One drive's index. Immutable once built (a progress snapshot shares arrays the builder is still appending to,
/// but only ever reads below its own counts).</summary>
internal sealed class IndexSegment
{
    public const int EntryChunkShift = 16;
    public const int EntryChunkSize = 1 << EntryChunkShift;
    private const int EntryChunkMaskBits = EntryChunkSize - 1;

    public readonly string DriveRoot;
    public readonly IndexEntry[][] EntryChunks;
    public readonly int EntryCount;
    public readonly DirRec[] Dirs;
    public readonly int DirCount;
    public readonly byte[][] Narrow;
    public readonly char[][] Wide;

    public IndexSegment(
        string driveRoot,
        IndexEntry[][] entryChunks,
        int entryCount,
        DirRec[] dirs,
        int dirCount,
        byte[][] narrow,
        char[][] wide)
    {
        DriveRoot = driveRoot;
        EntryChunks = entryChunks;
        EntryCount = entryCount;
        Dirs = dirs;
        DirCount = dirCount;
        Narrow = narrow;
        Wide = wide;
    }

    public ref readonly IndexEntry EntryAt(int index) => ref EntryChunks[index >> EntryChunkShift][index & EntryChunkMaskBits];

    /// <summary>Bytes held by the arrays of this segment (what the GC keeps alive for it).</summary>
    public long ApproxBytes
    {
        get
        {
            long b = 0;
            foreach (var c in EntryChunks) b += (long)c.Length * 24;
            foreach (var c in Narrow) b += c.Length;
            foreach (var c in Wide) b += (long)c.Length * 2;
            return b + (long)Dirs.Length * 8;
        }
    }

    // --- names ---

    // Latin-1 to UTF-16. Names are short, so a plain loop beats the call into the encoding.
    private static void Widen(ReadOnlySpan<byte> src, Span<char> dest)
    {
        if (src.Length > 48) { Encoding.Latin1.GetChars(src, dest); return; }
        dest = dest.Slice(0, src.Length);
        for (int k = 0; k < src.Length; k++) dest[k] = (char)src[k];
    }

    public int NameLength(uint r)
    {
        if ((r & NamePools.WideBit) != 0)
        {
            uint w = r & ~NamePools.WideBit;
            return Wide[(int)(w >> NamePools.WideShift)][(int)(w & (NamePools.WideChunk - 1))];
        }
        return Narrow[(int)(r >> NamePools.NarrowShift)][(int)(r & (NamePools.NarrowChunk - 1))];
    }

    /// <summary>The name, original case. A char-pool name is returned in place; a byte-pool name is widened into
    /// <paramref name="narrowBuf"/> (at least 256 chars), so the result is valid until that buffer is reused.</summary>
    public ReadOnlySpan<char> GetName(uint r, Span<char> narrowBuf)
    {
        if ((r & NamePools.WideBit) != 0)
        {
            uint w = r & ~NamePools.WideBit;
            var chunk = Wide[(int)(w >> NamePools.WideShift)];
            int i = (int)(w & (NamePools.WideChunk - 1));
            return chunk.AsSpan(i + 1, chunk[i]);
        }
        else
        {
            var chunk = Narrow[(int)(r >> NamePools.NarrowShift)];
            int i = (int)(r & (NamePools.NarrowChunk - 1));
            int len = chunk[i];
            Widen(chunk.AsSpan(i + 1, len), narrowBuf);
            return narrowBuf.Slice(0, len);
        }
    }

    /// <summary>Copies the name into <paramref name="dest"/> (large enough: see <see cref="NameLength"/>); returns its length.</summary>
    public int CopyName(uint r, Span<char> dest)
    {
        if ((r & NamePools.WideBit) != 0)
        {
            uint w = r & ~NamePools.WideBit;
            var chunk = Wide[(int)(w >> NamePools.WideShift)];
            int i = (int)(w & (NamePools.WideChunk - 1));
            int len = chunk[i];
            chunk.AsSpan(i + 1, len).CopyTo(dest);
            return len;
        }
        else
        {
            var chunk = Narrow[(int)(r >> NamePools.NarrowShift)];
            int i = (int)(r & (NamePools.NarrowChunk - 1));
            int len = chunk[i];
            Widen(chunk.AsSpan(i + 1, len), dest);
            return len;
        }
    }

    public string GetNameString(uint r)
    {
        Span<char> buf = stackalloc char[NamePools.MaxNarrowNameLength + 1];
        return new string(GetName(r, buf));
    }

    // --- folders ---

    /// <summary>Writes the folder's full path into <paramref name="buf"/> (grown when needed); returns its length.</summary>
    public int WriteDirPath(int dirIdx, ref char[] buf)
    {
        int depth = 0;
        long cap = 0;
        for (int d = dirIdx; d >= 0 && d < DirCount; )
        {
            depth++;
            cap += NameLength(Dirs[d].NameRef) + 1;
            int p = Dirs[d].Parent;
            if (p >= d) break;      // never for a valid index; guards against a loop
            d = p;
        }
        if (depth == 0) return 0;

        Span<int> chain = depth <= 128 ? stackalloc int[128] : new int[depth];
        int n = 0;
        for (int d = dirIdx; n < depth; n++)
        {
            chain[n] = d;
            d = Dirs[d].Parent;
        }

        if (buf == null || buf.Length < cap) buf = new char[Math.Max((int)cap, 512)];
        int pos = 0;
        for (int k = depth - 1; k >= 0; k--)
        {
            if (pos > 0 && buf[pos - 1] != '\\') buf[pos++] = '\\';
            pos += CopyName(Dirs[chain[k]].NameRef, buf.AsSpan(pos));
        }
        return pos;
    }

    public string GetDirPath(int dirIdx)
    {
        char[] buf = null;
        int n = WriteDirPath(dirIdx, ref buf);
        return n == 0 ? string.Empty : new string(buf, 0, n);
    }

    // --- persistence ---

    public void Write(BinaryWriter bw)
    {
        bw.Write(DriveRoot);

        bw.Write(DirCount);
        bw.Write(MemoryMarshal.AsBytes(Dirs.AsSpan(0, DirCount)));

        bw.Write(Narrow.Length);
        foreach (var c in Narrow)
        {
            bw.Write(c.Length);
            bw.Write(c);
        }

        bw.Write(Wide.Length);
        foreach (var c in Wide)
        {
            bw.Write(c.Length);
            bw.Write(MemoryMarshal.AsBytes(c.AsSpan()));
        }

        bw.Write(EntryCount);
        int left = EntryCount;
        foreach (var c in EntryChunks)
        {
            int n = Math.Min(left, EntryChunkSize);
            if (n <= 0) break;
            bw.Write(MemoryMarshal.AsBytes(c.AsSpan(0, n)));
            left -= n;
        }
    }

    /// <summary>Reads a segment written by <see cref="Write"/> straight into arrays (no per-name allocation) and checks
    /// every reference, so a damaged file cannot make a search read out of range. Throws on any problem.</summary>
    public static IndexSegment Read(BinaryReader br)
    {
        var s = br.BaseStream;
        string root = br.ReadString();

        int dirCount = br.ReadInt32();
        if (dirCount < 0 || dirCount > (1 << 24)) throw new InvalidDataException("dirs");
        var dirs = new DirRec[dirCount];
        s.ReadExactly(MemoryMarshal.AsBytes(dirs.AsSpan()));

        int narrowCount = br.ReadInt32();
        if (narrowCount < 0 || narrowCount > NamePools.MaxNarrowChunks) throw new InvalidDataException("narrow");
        var narrow = new byte[narrowCount][];
        for (int i = 0; i < narrowCount; i++)
        {
            int len = br.ReadInt32();
            if (len < 0 || len > NamePools.NarrowChunk) throw new InvalidDataException("narrow chunk");
            narrow[i] = new byte[len];
            s.ReadExactly(narrow[i]);
        }

        int wideCount = br.ReadInt32();
        if (wideCount < 0 || wideCount > NamePools.MaxWideChunks) throw new InvalidDataException("wide");
        var wide = new char[wideCount][];
        for (int i = 0; i < wideCount; i++)
        {
            int len = br.ReadInt32();
            if (len < 0 || len > NamePools.WideChunk) throw new InvalidDataException("wide chunk");
            wide[i] = new char[len];
            s.ReadExactly(MemoryMarshal.AsBytes(wide[i].AsSpan()));
        }

        int entryCount = br.ReadInt32();
        if (entryCount < 0) throw new InvalidDataException("entries");
        int chunkCount = (int)(((long)entryCount + EntryChunkSize - 1) >> EntryChunkShift);
        var chunks = new IndexEntry[chunkCount][];
        int left = entryCount;
        for (int i = 0; i < chunkCount; i++)
        {
            int n = Math.Min(left, EntryChunkSize);
            chunks[i] = new IndexEntry[n];
            s.ReadExactly(MemoryMarshal.AsBytes(chunks[i].AsSpan()));
            left -= n;
        }

        var seg = new IndexSegment(root, chunks, entryCount, dirs, dirCount, narrow, wide);
        seg.Validate();
        return seg;
    }

    private bool IsValidNameRef(uint r)
    {
        if ((r & NamePools.WideBit) != 0)
        {
            uint w = r & ~NamePools.WideBit;
            int c = (int)(w >> NamePools.WideShift);
            if (c >= Wide.Length) return false;
            var chunk = Wide[c];
            int i = (int)(w & (NamePools.WideChunk - 1));
            return i < chunk.Length && i + 1 + chunk[i] <= chunk.Length;
        }
        else
        {
            int c = (int)(r >> NamePools.NarrowShift);
            if (c >= Narrow.Length) return false;
            var chunk = Narrow[c];
            int i = (int)(r & (NamePools.NarrowChunk - 1));
            return i < chunk.Length && i + 1 + chunk[i] <= chunk.Length;
        }
    }

    private void Validate()
    {
        for (int d = 0; d < DirCount; d++)
        {
            int p = Dirs[d].Parent;
            if (p < -1 || p >= d || !IsValidNameRef(Dirs[d].NameRef)) throw new InvalidDataException("dir");
        }
        int idx = 0;
        foreach (var chunk in EntryChunks)
        {
            for (int j = 0; j < chunk.Length; j++, idx++)
            {
                ref readonly var e = ref chunk[j];
                if (e.DirIdx >= DirCount || !IsValidNameRef(e.NameRef)) throw new InvalidDataException("entry");
            }
        }
    }
}

/// <summary>Appends the entries of a drive while it is walked, under one lock, straight into pooled chunks.</summary>
internal sealed class IndexBuilder
{
    private readonly object _lock = new();
    public readonly string DriveRoot;

    private readonly List<byte[]> _narrow = new();
    private byte[] _curN;
    private int _posN;

    private readonly List<char[]> _wide = new();
    private char[] _curW;
    private int _posW;

    private readonly List<IndexEntry[]> _entryChunks = new();
    private IndexEntry[] _curE;
    private int _posE;
    private int _entryCount;

    private DirRec[] _dirs = new DirRec[1024];
    private int _dirCount;

    public IndexBuilder(string driveRoot) => DriveRoot = driveRoot;

    public int EntryCount { get { lock (_lock) return _entryCount; } }

    /// <summary>
    /// Adds a folder (its name, and its parent's index, -1 for the drive root) with everything in it. Returns the folder's
    /// index, which the caller passes as the parent of its sub-folders, or -1 when nothing was added.
    /// </summary>
    public int AddBatch(int parentDir, string dirName, bool dirNoise, List<RawFsItem> items)
    {
        if (items.Count == 0) return -1;
        lock (_lock)
        {
            if (_dirCount > (int)IndexEntry.DirMask) return -1;
            if (!TryAddName(dirName, out uint dirRef)) return -1;

            if (_dirCount == _dirs.Length) Array.Resize(ref _dirs, _dirs.Length * 2);
            int dirIdx = _dirCount++;
            _dirs[dirIdx] = new DirRec { Parent = parentDir, NameRef = dirRef };

            Span<char> lowerBuf = stackalloc char[256];
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                string nm = it.Name;
                Span<char> lower = nm.Length <= lowerBuf.Length ? lowerBuf.Slice(0, nm.Length) : new char[nm.Length];
                nm.AsSpan().ToLowerInvariant(lower);

                if (!TryAddName(nm, out uint nameRef)) break;

                uint flags = (uint)dirIdx;
                if (it.IsDir) flags |= IndexEntry.FlagDir;
                if (dirNoise || it.IsNoise) flags |= IndexEntry.FlagNoise;

                if (_curE == null || _posE == IndexSegment.EntryChunkSize)
                {
                    _curE = new IndexEntry[IndexSegment.EntryChunkSize];
                    _entryChunks.Add(_curE);
                    _posE = 0;
                }
                _curE[_posE++] = new IndexEntry
                {
                    NameRef = nameRef,
                    Mask = UniversalQuery.ComputeLetterMask(lower),
                    ModifiedUnix = (uint)Math.Clamp(it.ModifiedUnix, 0L, (long)uint.MaxValue),
                    DirFlags = flags,
                    SizeBytes = it.IsDir ? 0 : it.SizeBytes
                };
                _entryCount++;
            }
            return dirIdx;
        }
    }

    private bool TryAddName(ReadOnlySpan<char> name, out uint r)
    {
        if (name.Length > NamePools.MaxNameLength) name = name.Slice(0, NamePools.MaxNameLength);
        int len = name.Length;

        if (len <= NamePools.MaxNarrowNameLength && !name.ContainsAnyExceptInRange('\0', 'ÿ'))
        {
            int need = len + 1;
            if (_curN == null || _posN + need > NamePools.NarrowChunk)
            {
                if (_narrow.Count >= NamePools.MaxNarrowChunks) { r = 0; return false; }
                _curN = new byte[NamePools.NarrowChunk];
                _narrow.Add(_curN);
                _posN = 0;
            }
            r = ((uint)(_narrow.Count - 1) << NamePools.NarrowShift) | (uint)_posN;
            _curN[_posN] = (byte)len;
            Encoding.Latin1.GetBytes(name, _curN.AsSpan(_posN + 1, len));
            _posN += need;
            return true;
        }
        else
        {
            int need = len + 1;
            if (_curW == null || _posW + need > NamePools.WideChunk)
            {
                if (_wide.Count >= NamePools.MaxWideChunks) { r = 0; return false; }
                _curW = new char[NamePools.WideChunk];
                _wide.Add(_curW);
                _posW = 0;
            }
            r = NamePools.WideBit | ((uint)(_wide.Count - 1) << NamePools.WideShift) | (uint)_posW;
            _curW[_posW] = (char)len;
            name.CopyTo(_curW.AsSpan(_posW + 1));
            _posW += need;
            return true;
        }
    }

    /// <summary>
    /// The drive as it is now. Cheap: it shares the builder's chunk arrays (a few references and counts). With
    /// <paramref name="final"/> the last, partly filled chunks are trimmed to size; use it only when no more is added.
    /// </summary>
    public IndexSegment Snapshot(bool final = false)
    {
        lock (_lock)
        {
            var narrow = _narrow.ToArray();
            if (final && narrow.Length > 0 && _posN < narrow[^1].Length)
                narrow[^1] = narrow[^1].AsSpan(0, _posN).ToArray();

            var wide = _wide.ToArray();
            if (final && wide.Length > 0 && _posW < wide[^1].Length)
                wide[^1] = wide[^1].AsSpan(0, _posW).ToArray();

            var chunks = _entryChunks.ToArray();
            if (final && chunks.Length > 0 && _posE < chunks[^1].Length)
                chunks[^1] = chunks[^1].AsSpan(0, _posE).ToArray();

            var dirs = _dirs;
            if (final && _dirCount < dirs.Length)
                dirs = dirs.AsSpan(0, _dirCount).ToArray();

            return new IndexSegment(DriveRoot, chunks, _entryCount, dirs, _dirCount, narrow, wide);
        }
    }
}

/// <summary>Per-thread scan state: the best hits so far plus reusable buffers (lowercase name, widened name, parent path).</summary>
internal sealed class SegmentScanner
{
    public readonly PriorityQueue<SegHit, SegHit> Queue = new(WorstFirstSegHitComparer.Instance);

    private readonly char[] _narrowBuf = new char[NamePools.MaxNarrowNameLength + 1];
    private char[] _lower = new char[256];

    // Lowercase path of the last folder looked at, kept as a chain of prefixes: folders are visited roughly in tree order, so
    // the next one usually shares most of its path with the previous and only the tail needs building.
    private readonly char[] _dirNameBuf = new char[NamePools.MaxNarrowNameLength + 1];
    private char[] _dirLower = new char[1024];
    private int[] _chain = new int[64];
    private int[] _cIdx = new int[64];
    private int[] _cEnd = new int[64];
    private int _cDepth;
    private IndexSegment _dirSeg;

    /// <summary>Scores entries [start, end) of one entry chunk of the segment, keeping the best <paramref name="limit"/>.
    /// Returns false when cancelled.</summary>
    public bool Scan(IndexSegment seg, int segIdx, int start, int end, UniversalQuery q, bool allowFuzzy, int limit, CancellationToken ct)
    {
        uint reqMask = q.RequiredMask;
        bool needParent = q.NeedsParent;
        var chunk = seg.EntryChunks[start >> IndexSegment.EntryChunkShift];
        int baseIdx = start & ~(IndexSegment.EntryChunkSize - 1);

        for (int i = start; i < end; i++)
        {
            if ((i & 511) == 0 && ct.IsCancellationRequested) return false;

            ref readonly var e = ref chunk[i - baseIdx];
            if ((e.Mask & reqMask) != reqMask) continue;

            ReadOnlySpan<char> name = seg.GetName(e.NameRef, _narrowBuf);
            if (_lower.Length < name.Length) _lower = new char[name.Length];
            name.ToLowerInvariant(_lower);
            ReadOnlySpan<char> nameLower = _lower.AsSpan(0, name.Length);

            ReadOnlySpan<char> parentLower = needParent ? ParentLower(seg, e.DirIdx) : default;
            int rank = q.ScoreMatch(name, nameLower, parentLower, e.IsDir, e.IsNoise, e.SizeBytes, e.ModifiedUnix, e.Mask, allowFuzzy);
            if (rank < 0) continue;
            if (allowFuzzy && (rank >> 8) != 5) continue;

            var hit = new SegHit(segIdx, i, rank, name.Length, e.ModifiedUnix);
            if (Queue.Count < limit)
                Queue.Enqueue(hit, hit);
            else if (WorstFirstSegHitComparer.CompareBetter(hit, Queue.Peek()) < 0)
                Queue.DequeueEnqueue(hit, hit);
        }
        return true;
    }

    private ReadOnlySpan<char> ParentLower(IndexSegment seg, int dirIdx)
    {
        if (ReferenceEquals(_dirSeg, seg) && _cDepth > 0 && _cIdx[_cDepth - 1] == dirIdx)
            return _dirLower.AsSpan(0, _cEnd[_cDepth - 1]);

        var dirs = seg.Dirs;
        int depth = 0;
        for (int d = dirIdx; d >= 0 && d < seg.DirCount; d = dirs[d].Parent)
        {
            depth++;
            if (dirs[d].Parent >= d) break;   // never for a valid index
        }
        if (depth == 0) return default;
        if (_chain.Length < depth)
        {
            int n = Math.Max(depth, _chain.Length * 2);
            _chain = new int[n];
            Array.Resize(ref _cIdx, n);
            Array.Resize(ref _cEnd, n);
        }
        for (int d = dirIdx, k = depth - 1; k >= 0; k--, d = dirs[d].Parent)
            _chain[k] = d;

        int common = 0;
        if (ReferenceEquals(_dirSeg, seg))
        {
            int max = Math.Min(_cDepth, depth);
            while (common < max && _cIdx[common] == _chain[common]) common++;
        }

        int pos = common > 0 ? _cEnd[common - 1] : 0;
        for (int k = common; k < depth; k++)
        {
            uint nameRef = dirs[_chain[k]].NameRef;
            int need = pos + seg.NameLength(nameRef) + 1;
            if (_dirLower.Length < need) Array.Resize(ref _dirLower, Math.Max(need, _dirLower.Length * 2));
            if (pos > 0 && _dirLower[pos - 1] != '\\') _dirLower[pos++] = '\\';
            var nm = seg.GetName(nameRef, _dirNameBuf);
            nm.ToLowerInvariant(_dirLower.AsSpan(pos));
            pos += nm.Length;
            _cIdx[k] = _chain[k];
            _cEnd[k] = pos;
        }
        _cDepth = depth;
        _dirSeg = seg;
        return _dirLower.AsSpan(0, pos);
    }
}
