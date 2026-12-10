using System.Collections.Concurrent;
using System.IO;
using System.IO.Enumeration;
using System.Text;

namespace Nimbus.Launcher;

/// <summary>
/// Native multi-drive file index with binary cache persistence, parallel directory traversal,
/// live FileSystemWatcher updates, bloom-filtered parallel search, and fuzzy fallback.
/// </summary>
public sealed class UniversalFileIndex
{
    public sealed record FileHit(
        string FullPath,
        string Name,
        string ParentDir,
        bool IsDirectory,
        long SizeBytes,
        DateTime ModifiedUtc,
        int Rank);

    public static UniversalFileIndex Instance { get; } = new();

    private const byte FlagDir = 1;
    private const byte FlagNoise = 2;
    private const int FreshCap = 20_000;
    private const int CacheFreshHours = 6;
    private static readonly byte[] CacheMagic = "PUIDX02"u8.ToArray();

    private static readonly string CacheFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nimbus",
        "file-index.bin");

    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin",
        "System Volume Information",
        "$WinREAgent",
        "WinSxS"
    };

    private static readonly HashSet<string> NoiseDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".hg", ".svn", "__pycache__", ".venv", "venv",
        ".vs", ".idea", ".vscode", "obj", "bin", "dist", "build", ".next", ".nuxt",
        ".cache", "cache", "caches", "temp", "tmp", "appdata", "programdata",
        "windows", "packages", ".nuget", "coverage", ".pytest_cache", ".mypy_cache", "target"
    };

    private static readonly HashSet<string> NoiseExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".log", ".etl", ".cat", ".mui", ".sys", ".dll", ".pdb",
        ".ilk", ".obj", ".o", ".pyc", ".pyo", ".class", ".cache", ".lock",
        ".bak", ".old", ".dmp", ".crdownload", ".part"
    };

    private struct IndexEntry
    {
        public int NameIdx;
        public int DirIdx;
        public uint Mask;
        public long SizeBytes;
        public long ModifiedUnix;
        public byte Flags;
    }

    private sealed class DriveSegment
    {
        public readonly string DriveRoot;
        public readonly string[] Names;
        public readonly string[] NamesLower;
        public readonly string[] Dirs;
        public readonly string[] DirsLower;
        public readonly IndexEntry[] Entries;

        public DriveSegment(
            string driveRoot,
            string[] names,
            string[] namesLower,
            string[] dirs,
            string[] dirsLower,
            IndexEntry[] entries)
        {
            DriveRoot = driveRoot;
            Names = names;
            NamesLower = namesLower;
            Dirs = dirs;
            DirsLower = dirsLower;
            Entries = entries;
        }
    }

    private sealed class FreshEntry
    {
        public string FullPath;
        public string Name;
        public string NameLower;
        public string ParentDir;
        public string ParentLower;
        public bool IsDir;
        public bool IsNoise;
        public uint Mask;
        public long SizeBytes;
        public long ModifiedUnix;
    }

    private sealed class DriveBuilder
    {
        private readonly object _lock = new();
        public readonly string DriveRoot;
        private readonly List<string> _dirs = new();
        private readonly List<string> _dirsLower = new();
        private readonly Dictionary<string, int> _dirMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _names = new();
        private readonly List<string> _namesLower = new();
        private readonly List<IndexEntry> _entries = new();

        public DriveBuilder(string driveRoot) => DriveRoot = driveRoot;

        public int EntryCount { get { lock (_lock) return _entries.Count; } }

        public void AddBatch(string parentDir, bool parentNoise, List<RawFsItem> items)
        {
            if (items.Count == 0) return;
            lock (_lock)
            {
                if (!_dirMap.TryGetValue(parentDir, out int dirIdx))
                {
                    dirIdx = _dirs.Count;
                    _dirs.Add(parentDir);
                    _dirsLower.Add(parentDir.ToLowerInvariant());
                    _dirMap[parentDir] = dirIdx;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    int nameIdx = _names.Count;
                    string lower = it.Name.ToLowerInvariant();
                    _names.Add(it.Name);
                    _namesLower.Add(lower);

                    byte flags = 0;
                    if (it.IsDir) flags |= FlagDir;
                    if (parentNoise || it.IsNoise) flags |= FlagNoise;

                    _entries.Add(new IndexEntry
                    {
                        NameIdx = nameIdx,
                        DirIdx = dirIdx,
                        Mask = UniversalQuery.ComputeLetterMask(lower),
                        SizeBytes = it.IsDir ? 0 : it.SizeBytes,
                        ModifiedUnix = it.ModifiedUnix,
                        Flags = flags
                    });
                }
            }
        }

        public DriveSegment Snapshot()
        {
            lock (_lock)
            {
                return new DriveSegment(
                    DriveRoot,
                    _names.ToArray(),
                    _namesLower.ToArray(),
                    _dirs.ToArray(),
                    _dirsLower.ToArray(),
                    _entries.ToArray());
            }
        }
    }

    private readonly struct RawFsItem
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

    private readonly struct SegHit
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

    private sealed class WorstFirstSegHitComparer : IComparer<SegHit>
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

    private readonly object _segmentsLock = new();
    private readonly Dictionary<string, DriveSegment> _segmentsByDrive = new(StringComparer.OrdinalIgnoreCase);
    private volatile DriveSegment[] _segmentsSnapshot = Array.Empty<DriveSegment>();

    private readonly ConcurrentDictionary<string, FreshEntry> _fresh = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _deleted = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _watchersLock = new();

    private readonly object _rebuildLock = new();
    private CancellationTokenSource _rebuildCts;
    private Task _activeRebuild = Task.CompletedTask;

    private int _started;
    private int _ownStarted;
    private volatile bool _isIndexing;
    private volatile int _totalIndexedCount;
    private volatile bool _useEverything;
    private Timer _everythingCheck;

    public bool IsIndexing => !_useEverything && _isIndexing;
    public int TotalIndexedCount => _totalIndexedCount;
    /// <summary>Searches go to a running Everything (voidtools) and Nimbus keeps no index of its own.</summary>
    public bool UsingEverything => _useEverything;
    public event Action IndexUpdated;

    private UniversalFileIndex() { }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        Task.Run(() =>
        {
            CheckEverything();
            // Everything can start after Nimbus, or quit: look again now and then.
            _everythingCheck = new Timer(_ => CheckEverything(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
        });
    }

    /// <summary>Uses Everything while it runs, and Nimbus's own index otherwise (built only when needed, dropped when Everything returns).</summary>
    private void CheckEverything()
    {
        bool available = false;
        try { available = EverythingClient.IsAvailable; } catch { }
        bool was = _useEverything;
        _useEverything = available;
        if (available)
        {
            if (Interlocked.Exchange(ref _ownStarted, 0) == 1) ReleaseOwnIndex();
        }
        else
        {
            StartOwnIndex();
        }
        if (was != available) IndexUpdated?.Invoke();
    }

    private void StartOwnIndex()
    {
        if (Interlocked.Exchange(ref _ownStarted, 1) != 0) return;
        StartWatchers();

        bool needRebuild = true;
        if (TryLoadCache(out DateTime savedUtc))
        {
            needRebuild = (DateTime.UtcNow - savedUtc) > TimeSpan.FromHours(CacheFreshHours);
        }

        if (needRebuild)
            _ = RebuildAsync();
    }

    /// <summary>Everything is back: free the memory of Nimbus's own index (the cache file stays for next time).</summary>
    private void ReleaseOwnIndex()
    {
        lock (_rebuildLock) _rebuildCts?.Cancel();
        lock (_watchersLock)
        {
            foreach (var w in _watchers) { try { w.Dispose(); } catch { } }
            _watchers.Clear();
        }
        lock (_segmentsLock)
        {
            _segmentsByDrive.Clear();
            RefreshSnapshotLocked();
        }
        _fresh.Clear();
        _deleted.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public Task RebuildAsync()
    {
        if (_useEverything) return Task.CompletedTask;   // nothing to build: Everything answers
        lock (_rebuildLock)
        {
            _rebuildCts?.Cancel();
            var cts = new CancellationTokenSource();
            _rebuildCts = cts;
            var prev = _activeRebuild;

            _activeRebuild = Task.Run(async () =>
            {
                try { await prev.ConfigureAwait(false); } catch { }
                if (cts.IsCancellationRequested) return;
                await RunRebuildAsync(cts.Token).ConfigureAwait(false);
            }, CancellationToken.None);

            return _activeRebuild;
        }
    }

    private async Task RunRebuildAsync(CancellationToken ct)
    {
        _isIndexing = true;
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .ToArray();

            var builtRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in drives)
            {
                if (ct.IsCancellationRequested) return;
                string root = drive.RootDirectory.FullName;
                builtRoots.Add(root);
                await Task.Run(() => WalkDrive(root, ct), ct).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) return;

            // Drop any stale segments from drives that are no longer present.
            lock (_segmentsLock)
            {
                foreach (var k in _segmentsByDrive.Keys.ToArray())
                {
                    if (!builtRoots.Contains(k))
                        _segmentsByDrive.Remove(k);
                }
                RefreshSnapshotLocked();
            }

            _deleted.Clear();
            SaveCacheAtomic();
            IndexUpdated?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            _isIndexing = false;
            IndexUpdated?.Invoke();
        }
    }

    public List<FileHit> Search(string rawQuery, int maxResults = 60, CancellationToken ct = default)
    {
        if (maxResults <= 0 || string.IsNullOrWhiteSpace(rawQuery))
            return new List<FileHit>();

        var q = UniversalQuery.Parse(rawQuery);
        if (q.IsEmpty)
            return new List<FileHit>();

        if (_useEverything)
        {
            var viaEverything = SearchEverything(q, maxResults, ct);
            if (viaEverything != null) return viaEverything;
            // Everything did not answer: fall back to our own index from now on.
            _ = Task.Run(CheckEverything);
        }

        var segments = _segmentsSnapshot;
        int limitPerPass = Math.Max(maxResults * 4, 256);

        var merged = RunSegmentSearch(segments, q, allowFuzzy: false, limit: limitPerPass, ct);
        var freshHits = SearchFresh(q, allowFuzzy: false, ct);

        int totalNormal = merged.Count + freshHits.Count;
        if (totalNormal < 20 && q.IsSinglePlainTerm && !ct.IsCancellationRequested)
        {
            var fuzzySeg = RunSegmentSearch(segments, q, allowFuzzy: true, limit: 40, ct);
            var fuzzyFresh = SearchFresh(q, allowFuzzy: true, ct);
            if (fuzzySeg.Count > 0) merged.AddRange(fuzzySeg);
            if (fuzzyFresh.Count > 0) freshHits.AddRange(fuzzyFresh);
        }

        if (merged.Count == 0 && freshHits.Count == 0)
            return new List<FileHit>();

        var byPath = new Dictionary<string, FileHit>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < merged.Count; i++)
        {
            var sh = merged[i];
            var seg = segments[sh.SegIdx];
            ref readonly var entry = ref seg.Entries[sh.EntryIdx];
            string name = seg.Names[entry.NameIdx];
            string parent = seg.Dirs[entry.DirIdx];
            string full = BuildFullPath(parent, name);

            if (_deleted.ContainsKey(full)) continue;

            var hit = new FileHit(
                full,
                name,
                parent,
                (entry.Flags & FlagDir) != 0,
                entry.SizeBytes,
                entry.ModifiedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(entry.ModifiedUnix).UtcDateTime : DateTime.MinValue,
                sh.Rank);

            if (!byPath.TryGetValue(full, out var existing) || hit.Rank < existing.Rank)
                byPath[full] = hit;
        }

        for (int i = 0; i < freshHits.Count; i++)
        {
            var hit = freshHits[i];
            if (!byPath.TryGetValue(hit.FullPath, out var existing) || hit.Rank < existing.Rank)
                byPath[hit.FullPath] = hit;
        }

        if (byPath.Count == 0)
            return new List<FileHit>();

        var ordered = byPath.Values
            .OrderBy(h => h.Rank)
            .ThenByDescending(h => h.ModifiedUtc)
            .ThenBy(h => h.Name.Length)
            .ThenBy(h => h.FullPath, StringComparer.OrdinalIgnoreCase);

        var results = new List<FileHit>(Math.Min(maxResults, byPath.Count));
        int checkedCount = 0;
        int maxVerify = Math.Max(maxResults * 3, 120);

        foreach (var candidate in ordered)
        {
            if (ct.IsCancellationRequested) break;
            if (checkedCount++ >= maxVerify) break;

            bool exists = candidate.IsDirectory
                ? Directory.Exists(candidate.FullPath)
                : File.Exists(candidate.FullPath);

            if (!exists) continue;

            results.Add(candidate);
            if (results.Count >= maxResults) break;
        }

        return results;
    }

    /// <summary>
    /// Asks Everything for the newest matches (it has no relevance order of its own), then ranks them with the same scoring as
    /// Nimbus's own index. Returns null when Everything did not answer.
    /// </summary>
    private static List<FileHit> SearchEverything(UniversalQuery q, int maxResults, CancellationToken ct)
    {
        if (q.IsImpossible) return new List<FileHit>();
        string search = q.ToEverythingSearch();
        if (string.IsNullOrWhiteSpace(search)) return new List<FileHit>();

        var items = EverythingClient.Query(search, 2000);
        if (items == null) return null;

        var hits = new List<FileHit>(items.Count);
        foreach (var it in items)
        {
            if (ct.IsCancellationRequested) break;
            string nameLower = it.Name.ToLowerInvariant();
            string parentLower = it.Path.ToLowerInvariant();
            bool noise = PathHasNoiseSegment(it.Path) || (it.IsFolder ? NoiseDirs.Contains(it.Name) : IsNoisyFileName(it.Name));
            long mod = it.ModifiedUtc > DateTime.UnixEpoch ? new DateTimeOffset(it.ModifiedUtc).ToUnixTimeSeconds() : 0;
            int rank = q.ScoreMatch(it.Name, nameLower, parentLower, it.IsFolder, noise, it.IsFolder ? 0 : it.Size, mod,
                UniversalQuery.ComputeLetterMask(nameLower), allowFuzzy: false);
            if (rank < 0)
            {
                // Everything matched it (a word only in the folder path, say) but our scoring did not: keep it, last,
                // unless a size or date filter, which Everything was not told about, rules it out.
                if (q.HasPostFilters) continue;
                rank = 1_000_000;
            }
            hits.Add(new FileHit(BuildFullPath(it.Path, it.Name), it.Name, it.Path, it.IsFolder,
                it.IsFolder ? 0 : it.Size, it.ModifiedUtc, rank));
        }

        return hits
            .OrderBy(h => h.Rank)
            .ThenByDescending(h => h.ModifiedUtc)
            .ThenBy(h => h.Name.Length)
            .Take(maxResults)
            .ToList();
    }

    private static List<SegHit> RunSegmentSearch(
        DriveSegment[] segments,
        UniversalQuery q,
        bool allowFuzzy,
        int limit,
        CancellationToken ct)
    {
        if (segments.Length == 0) return new List<SegHit>();

        const int ChunkSize = 8192;
        var work = new List<(int SegIdx, int Start, int End)>();
        for (int s = 0; s < segments.Length; s++)
        {
            int len = segments[s].Entries.Length;
            for (int start = 0; start < len; start += ChunkSize)
                work.Add((s, start, Math.Min(start + ChunkSize, len)));
        }

        if (work.Count == 0) return new List<SegHit>();

        var partialLists = new ConcurrentBag<List<SegHit>>();
        var po = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = ct
        };

        try
        {
            Parallel.ForEach(
                work,
                po,
                () => new PriorityQueue<SegHit, SegHit>(WorstFirstSegHitComparer.Instance),
                (chunk, loopState, pq) =>
                {
                    if (ct.IsCancellationRequested) { loopState.Stop(); return pq; }

                    var seg = segments[chunk.SegIdx];
                    var entries = seg.Entries;
                    var names = seg.Names;
                    var namesLower = seg.NamesLower;
                    var dirsLower = seg.DirsLower;
                    uint reqMask = q.RequiredMask;

                    for (int i = chunk.Start; i < chunk.End; i++)
                    {
                        if ((i & 511) == 0 && ct.IsCancellationRequested) { loopState.Stop(); break; }

                        ref readonly var e = ref entries[i];
                        if ((e.Mask & reqMask) != reqMask) continue;

                        string name = names[e.NameIdx];
                        string nameLower = namesLower[e.NameIdx];
                        string parentLower = dirsLower[e.DirIdx];
                        bool isDir = (e.Flags & FlagDir) != 0;
                        bool isNoise = (e.Flags & FlagNoise) != 0;

                        int rank = q.ScoreMatch(name, nameLower, parentLower, isDir, isNoise, e.SizeBytes, e.ModifiedUnix, e.Mask, allowFuzzy);
                        if (rank < 0) continue;

                        if (allowFuzzy && (rank >> 8) != 5) continue;

                        var hit = new SegHit(chunk.SegIdx, i, rank, name.Length, e.ModifiedUnix);
                        if (pq.Count < limit)
                        {
                            pq.Enqueue(hit, hit);
                        }
                        else if (WorstFirstSegHitComparer.CompareBetter(hit, pq.Peek()) < 0)
                        {
                            pq.DequeueEnqueue(hit, hit);
                        }
                    }

                    return pq;
                },
                pq =>
                {
                    if (pq.Count == 0) return;
                    var list = new List<SegHit>(pq.Count);
                    while (pq.Count > 0) list.Add(pq.Dequeue());
                    partialLists.Add(list);
                });
        }
        catch (OperationCanceledException) { }

        var globalPq = new PriorityQueue<SegHit, SegHit>(WorstFirstSegHitComparer.Instance);
        foreach (var list in partialLists)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var hit = list[i];
                if (globalPq.Count < limit)
                    globalPq.Enqueue(hit, hit);
                else if (WorstFirstSegHitComparer.CompareBetter(hit, globalPq.Peek()) < 0)
                    globalPq.DequeueEnqueue(hit, hit);
            }
        }

        var result = new List<SegHit>(globalPq.Count);
        while (globalPq.Count > 0) result.Add(globalPq.Dequeue());
        return result;
    }

    private List<FileHit> SearchFresh(UniversalQuery q, bool allowFuzzy, CancellationToken ct)
    {
        var list = new List<FileHit>();
        if (_fresh.IsEmpty) return list;

        uint reqMask = q.RequiredMask;
        foreach (var kvp in _fresh)
        {
            if (ct.IsCancellationRequested) break;
            var f = kvp.Value;
            if ((f.Mask & reqMask) != reqMask) continue;

            int rank = q.ScoreMatch(f.Name, f.NameLower, f.ParentLower, f.IsDir, f.IsNoise, f.SizeBytes, f.ModifiedUnix, f.Mask, allowFuzzy);
            if (rank < 0) continue;
            if (allowFuzzy && (rank >> 8) != 5) continue;

            list.Add(new FileHit(
                f.FullPath,
                f.Name,
                f.ParentDir,
                f.IsDir,
                f.SizeBytes,
                f.ModifiedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(f.ModifiedUnix).UtcDateTime : DateTime.MinValue,
                rank));
        }
        return list;
    }

    private void WalkDrive(string driveRoot, CancellationToken ct)
    {
        var builder = new DriveBuilder(driveRoot);

        string usersDir = null;
        var normalDirs = new List<(string Path, bool Noise)>();
        var programDirs = new List<(string Path, bool Noise)>();
        var systemDirs = new List<(string Path, bool Noise)>();

        try
        {
            var rootItems = EnumerateSingleDirectory(driveRoot, out var rootSubDirs);
            builder.AddBatch(driveRoot, parentNoise: false, rootItems);

            foreach (var sub in rootSubDirs)
            {
                if (ct.IsCancellationRequested) return;
                if (sub.Name.Equals("Users", StringComparison.OrdinalIgnoreCase))
                {
                    usersDir = sub.FullPath;
                }
                else if (sub.Name.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
                    || sub.Name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase))
                {
                    programDirs.Add((sub.FullPath, sub.IsNoise));
                }
                else if (sub.Name.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
                    || sub.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                {
                    systemDirs.Add((sub.FullPath, true));
                }
                else
                {
                    normalDirs.Add((sub.FullPath, sub.IsNoise));
                }
            }
        }
        catch
        {
            return;
        }

        // Phase 1: Users first, with periodic partial snapshots so user files appear immediately.
        if (usersDir != null && !ct.IsCancellationRequested)
        {
            TraverseParallel(new[] { (usersDir, false) }, builder, publishProgress: true, ct);
            if (!ct.IsCancellationRequested)
            {
                PublishSegment(driveRoot, builder.Snapshot());
                IndexUpdated?.Invoke();
            }
        }

        // Phase 2: Normal root folders -> Program Files -> ProgramData / Windows.
        var rest = new List<(string Path, bool Noise)>(normalDirs.Count + programDirs.Count + systemDirs.Count);
        rest.AddRange(normalDirs);
        rest.AddRange(programDirs);
        rest.AddRange(systemDirs);

        if (rest.Count > 0 && !ct.IsCancellationRequested)
        {
            // Push in reverse priority order onto stack so highest-priority roots pop first.
            rest.Reverse();
            TraverseParallel(rest, builder, publishProgress: false, ct);
        }

        if (!ct.IsCancellationRequested)
        {
            PublishSegment(driveRoot, builder.Snapshot());
            IndexUpdated?.Invoke();
        }
    }

    private void TraverseParallel(
        IEnumerable<(string Path, bool Noise)> initialDirs,
        DriveBuilder builder,
        bool publishProgress,
        CancellationToken ct)
    {
        var workLock = new object();
        var stack = new Stack<(string Path, bool Noise)>(initialDirs);
        if (stack.Count == 0) return;

        int activeWorkers = 0;
        int lastPublishedCount = 0;
        long lastPublishedTicks = Environment.TickCount64;
        var publishGate = new object();

        using var reg = ct.Register(() =>
        {
            lock (workLock) Monitor.PulseAll(workLock);
        });

        int workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var tasks = new Task[workers];

        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(() =>
            {
                while (!ct.IsCancellationRequested)
                {
                    (string Path, bool Noise) current;
                    lock (workLock)
                    {
                        while (stack.Count == 0 && activeWorkers > 0 && !ct.IsCancellationRequested)
                            Monitor.Wait(workLock);

                        if (ct.IsCancellationRequested || (stack.Count == 0 && activeWorkers == 0))
                            return;

                        current = stack.Pop();
                        activeWorkers++;
                    }

                    try
                    {
                        var items = EnumerateSingleDirectory(current.Path, out var subDirs);
                        builder.AddBatch(current.Path, current.Noise, items);

                        if (subDirs.Count > 0)
                        {
                            lock (workLock)
                            {
                                for (int i = 0; i < subDirs.Count; i++)
                                {
                                    var s = subDirs[i];
                                    stack.Push((s.FullPath, current.Noise || s.IsNoise));
                                }
                            }
                        }

                        if (publishProgress)
                        {
                            int count = builder.EntryCount;
                            long now = Environment.TickCount64;
                            if (count - lastPublishedCount >= 25_000 && now - lastPublishedTicks >= 1200)
                            {
                                bool doPublish = false;
                                lock (publishGate)
                                {
                                    if (count - lastPublishedCount >= 25_000 && now - lastPublishedTicks >= 1200)
                                    {
                                        lastPublishedCount = count;
                                        lastPublishedTicks = now;
                                        doPublish = true;
                                    }
                                }
                                if (doPublish && !ct.IsCancellationRequested)
                                {
                                    PublishSegment(builder.DriveRoot, builder.Snapshot());
                                    IndexUpdated?.Invoke();
                                }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        lock (workLock)
                        {
                            activeWorkers--;
                            Monitor.PulseAll(workLock);
                        }
                    }
                }
            }, CancellationToken.None);
        }

        Task.WaitAll(tasks);
    }

    private readonly struct SubDirCandidate
    {
        public readonly string Name;
        public readonly string FullPath;
        public readonly bool IsNoise;

        public SubDirCandidate(string name, string fullPath, bool isNoise)
        {
            Name = name;
            FullPath = fullPath;
            IsNoise = isNoise;
        }
    }

    private static List<RawFsItem> EnumerateSingleDirectory(string dir, out List<SubDirCandidate> subDirs)
    {
        var items = new List<RawFsItem>();
        var subs = new List<SubDirCandidate>();

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            // OneDrive (Files On-Demand) marks every file and folder as a reparse point and online-only files as offline, so
            // nothing is skipped by attribute: only folder links (junctions, symlinks) are left out, below, to avoid loops.
            AttributesToSkip = 0
        };

        try
        {
            var enumerable = new FileSystemEnumerable<RawFsItem>(
                dir,
                (ref FileSystemEntry entry) =>
                {
                    string name = entry.FileName.ToString();
                    bool isDir = entry.IsDirectory;
                    bool attrNoise = (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                    bool nameNoise = isDir
                        ? NoiseDirs.Contains(name)
                        : IsNoisyFileName(name);

                    long modUnix = entry.LastWriteTimeUtc.ToUnixTimeSeconds();
                    if (modUnix < 0) modUnix = 0;

                    if (isDir)
                    {
                        subs.Add(new SubDirCandidate(name, BuildFullPath(dir, name), attrNoise || nameNoise));
                    }

                    return new RawFsItem(name, isDir, attrNoise || nameNoise, isDir ? 0 : entry.Length, modUnix);
                },
                opts)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    if (!entry.IsDirectory) return true;
                    string name = entry.FileName.ToString();
                    if (SkippedDirs.Contains(name)) return false;
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && IsFolderLink(BuildFullPath(dir, name)))
                        return false;
                    return true;
                }
            };

            foreach (var item in enumerable)
                items.Add(item);
        }
        catch { }

        subDirs = subs;
        return items;
    }

    /// <summary>
    /// A folder that points somewhere else (junction, symbolic link, mount point), as opposed to a OneDrive placeholder folder,
    /// which is also a reparse point but holds its own files.
    /// </summary>
    private static bool IsFolderLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget != null; }
        catch { return true; }
    }

    private static bool IsNoisyFileName(string name)
    {
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        int dot = name.LastIndexOf('.');
        if (dot >= 0)
        {
            string ext = name[dot..];
            if (NoiseExts.Contains(ext)) return true;
        }
        return false;
    }

    private void PublishSegment(string driveRoot, DriveSegment segment)
    {
        lock (_segmentsLock)
        {
            _segmentsByDrive[driveRoot] = segment;
            RefreshSnapshotLocked();
        }
    }

    private void RefreshSnapshotLocked()
    {
        var arr = _segmentsByDrive.Values.ToArray();
        _segmentsSnapshot = arr;
        int total = 0;
        for (int i = 0; i < arr.Length; i++)
            total += arr[i].Entries.Length;
        _totalIndexedCount = total;
    }

    private void StartWatchers()
    {
        lock (_watchersLock)
        {
            if (_watchers.Count > 0) return;
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                try
                {
                    var w = new FileSystemWatcher(drive.RootDirectory.FullName)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                        InternalBufferSize = 65536
                    };
                    w.Created += OnFsCreated;
                    w.Renamed += OnFsRenamed;
                    w.Deleted += OnFsDeleted;
                    w.Error += (_, _) => { };
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch { }
            }
        }
    }

    private void OnFsCreated(object sender, FileSystemEventArgs e) => TrackFreshPath(e.FullPath);

    private void OnFsRenamed(object sender, RenamedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.OldFullPath))
        {
            _fresh.TryRemove(e.OldFullPath, out _);
            TrackDeletedPath(e.OldFullPath);
        }
        TrackFreshPath(e.FullPath);
    }

    private void OnFsDeleted(object sender, FileSystemEventArgs e)
    {
        if (string.IsNullOrEmpty(e.FullPath)) return;
        _fresh.TryRemove(e.FullPath, out _);
        TrackDeletedPath(e.FullPath);
    }

    private void TrackDeletedPath(string fullPath)
    {
        if (_deleted.Count < FreshCap)
            _deleted[fullPath] = 0;
    }

    private void TrackFreshPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || IsChurnPath(fullPath)) return;
        _deleted.TryRemove(fullPath, out _);

        if (_fresh.Count >= FreshCap && !_fresh.ContainsKey(fullPath))
            return;

        try
        {
            string name = Path.GetFileName(fullPath);
            string parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(parent)) return;

            bool isDir = Directory.Exists(fullPath);
            bool isFile = !isDir && File.Exists(fullPath);
            if (!isDir && !isFile) return;

            long size = 0;
            long modUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool isNoise = false;

            if (isDir)
            {
                var di = new DirectoryInfo(fullPath);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0 && IsFolderLink(fullPath)) return;
                isNoise = (di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || NoiseDirs.Contains(name);
                if (di.LastWriteTimeUtc > DateTime.UnixEpoch)
                    modUnix = new DateTimeOffset(di.LastWriteTimeUtc).ToUnixTimeSeconds();
            }
            else
            {
                var fi = new FileInfo(fullPath);
                size = fi.Length;
                isNoise = (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || IsNoisyFileName(name);
                if (fi.LastWriteTimeUtc > DateTime.UnixEpoch)
                    modUnix = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            }

            if (!isNoise)
                isNoise = PathHasNoiseSegment(parent);

            string nameLower = name.ToLowerInvariant();
            _fresh[fullPath] = new FreshEntry
            {
                FullPath = fullPath,
                Name = name,
                NameLower = nameLower,
                ParentDir = parent,
                ParentLower = parent.ToLowerInvariant(),
                IsDir = isDir,
                IsNoise = isNoise,
                Mask = UniversalQuery.ComputeLetterMask(nameLower),
                SizeBytes = size,
                ModifiedUnix = modUnix
            };
        }
        catch { }
    }

    private static bool IsChurnPath(string path)
    {
        if (path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\node_modules\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\WinSxS\", StringComparison.OrdinalIgnoreCase))
            return true;

        string name = Path.GetFileName(path);
        if (name.StartsWith("~$", StringComparison.Ordinal)
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool PathHasNoiseSegment(string parentDir)
    {
        foreach (string seg in parentDir.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (NoiseDirs.Contains(seg)) return true;
        }
        return false;
    }

    private static string BuildFullPath(string parentDir, string name) =>
        parentDir.EndsWith('\\') ? parentDir + name : parentDir + "\\" + name;

    private bool TryLoadCache(out DateTime savedUtc)
    {
        savedUtc = DateTime.MinValue;
        try
        {
            if (!File.Exists(CacheFilePath)) return false;

            using var fs = new FileStream(CacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var br = new BinaryReader(fs, Encoding.UTF8);

            byte[] magic = br.ReadBytes(CacheMagic.Length);
            if (magic.Length != CacheMagic.Length || !magic.AsSpan().SequenceEqual(CacheMagic))
                return false;

            long unixSaved = br.ReadInt64();
            savedUtc = DateTimeOffset.FromUnixTimeSeconds(unixSaved).UtcDateTime;

            int driveCount = br.ReadInt32();
            if (driveCount < 0 || driveCount > 64) return false;

            var loaded = new Dictionary<string, DriveSegment>(driveCount, StringComparer.OrdinalIgnoreCase);
            for (int d = 0; d < driveCount; d++)
            {
                string driveRoot = br.ReadString();

                int dirCount = br.ReadInt32();
                if (dirCount < 0) return false;
                var dirs = new string[dirCount];
                var dirsLower = new string[dirCount];
                for (int i = 0; i < dirCount; i++)
                {
                    string dir = br.ReadString();
                    dirs[i] = dir;
                    dirsLower[i] = dir.ToLowerInvariant();
                }

                int entryCount = br.ReadInt32();
                if (entryCount < 0) return false;
                var names = new string[entryCount];
                var namesLower = new string[entryCount];
                var entries = new IndexEntry[entryCount];

                for (int i = 0; i < entryCount; i++)
                {
                    string name = br.ReadString();
                    string nameLower = name.ToLowerInvariant();
                    names[i] = name;
                    namesLower[i] = nameLower;

                    entries[i] = new IndexEntry
                    {
                        NameIdx = i,
                        DirIdx = br.ReadInt32(),
                        Mask = br.ReadUInt32(),
                        SizeBytes = br.ReadInt64(),
                        ModifiedUnix = br.ReadInt64(),
                        Flags = br.ReadByte()
                    };
                }

                loaded[driveRoot] = new DriveSegment(driveRoot, names, namesLower, dirs, dirsLower, entries);
            }

            lock (_segmentsLock)
            {
                _segmentsByDrive.Clear();
                foreach (var kvp in loaded)
                    _segmentsByDrive[kvp.Key] = kvp.Value;
                RefreshSnapshotLocked();
            }

            IndexUpdated?.Invoke();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SaveCacheAtomic()
    {
        try
        {
            var segments = _segmentsSnapshot;
            string dir = Path.GetDirectoryName(CacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = CacheFilePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(CacheMagic);
                bw.Write(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                bw.Write(segments.Length);

                for (int s = 0; s < segments.Length; s++)
                {
                    var seg = segments[s];
                    bw.Write(seg.DriveRoot);

                    bw.Write(seg.Dirs.Length);
                    for (int i = 0; i < seg.Dirs.Length; i++)
                        bw.Write(seg.Dirs[i]);

                    bw.Write(seg.Entries.Length);
                    for (int i = 0; i < seg.Entries.Length; i++)
                    {
                        ref readonly var e = ref seg.Entries[i];
                        bw.Write(seg.Names[e.NameIdx]);
                        bw.Write(e.DirIdx);
                        bw.Write(e.Mask);
                        bw.Write(e.SizeBytes);
                        bw.Write(e.ModifiedUnix);
                        bw.Write(e.Flags);
                    }
                }
            }

            File.Move(tmp, CacheFilePath, overwrite: true);
        }
        catch { }
    }
}
