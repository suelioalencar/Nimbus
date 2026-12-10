using System.IO;
using Nimbus.Launcher;
using Xunit;

namespace Nimbus.Tests;

public class FileIndexStoreTests
{
    private static RawFsItem F(string name, long size = 10, long mod = 1_700_000_000, bool noise = false) =>
        new(name, false, noise, size, mod);
    private static RawFsItem D(string name, long mod = 1_700_000_000) => new(name, true, false, 0, mod);

    private static IndexSegment Build(out int usersIdx, bool final = true)
    {
        var b = new IndexBuilder(@"C:\");
        int root = b.AddBatch(-1, @"C:\", false, new List<RawFsItem> { D("Users"), F("Report.TXT"), F("readme.md") });
        usersIdx = b.AddBatch(root, "Users", false, new List<RawFsItem> { D("Suélio"), F("notes.txt") });
        int home = b.AddBatch(usersIdx, "Suélio", false, new List<RawFsItem>
        {
            F("Plano de Ação.docx"),
            F("ファイル検索.txt"),                       // outside Latin-1: char pool
            F(new string('x', 300) + ".txt"),           // longer than 255: char pool
            F("MyProject.CS", noise: true),
            D("node_modules"),
        });
        b.AddBatch(home, "node_modules", true, new List<RawFsItem> { F("index.js") });
        return b.Snapshot(final);
    }

    private static List<(string Path, int Rank)> Search(IndexSegment seg, string query, bool fuzzy = false)
    {
        var q = UniversalQuery.Parse(query);
        var sc = new SegmentScanner();
        Assert.True(sc.Scan(seg, 0, 0, seg.EntryCount, q, fuzzy, 1000, CancellationToken.None));
        var list = new List<(string, int)>();
        while (sc.Queue.Count > 0)
        {
            var h = sc.Queue.Dequeue();
            ref readonly var e = ref seg.EntryAt(h.EntryIdx);
            string name = seg.GetNameString(e.NameRef);
            string parent = seg.GetDirPath(e.DirIdx);
            list.Add((parent.EndsWith('\\') ? parent + name : parent + "\\" + name, h.Rank));
        }
        return list;
    }

    [Fact]
    public void NamesAndFolderPathsRoundTrip()
    {
        var seg = Build(out int users);
        Assert.Equal(@"C:\", seg.GetDirPath(0));
        Assert.Equal(@"C:\Users", seg.GetDirPath(users));
        Assert.Equal(@"C:\Users\Suélio", seg.GetDirPath(2));
        Assert.Equal(@"C:\Users\Suélio\node_modules", seg.GetDirPath(3));

        var names = new List<string>();
        for (int i = 0; i < seg.EntryCount; i++) names.Add(seg.GetNameString(seg.EntryAt(i).NameRef));
        Assert.Contains("Plano de Ação.docx", names);
        Assert.Contains("ファイル検索.txt", names);
        Assert.Contains(new string('x', 300) + ".txt", names);
        Assert.Contains("Report.TXT", names);
        Assert.NotEmpty(seg.Wide);
    }

    [Fact]
    public void ScanMatchesTheStringScorer()
    {
        var seg = Build(out _);
        foreach (string query in new[] { "report", "txt", "plano", "ação", "ファイル", "myproject", "users\\notes", "in:suélio txt", "ext:txt -report", "project:", "folder:node", "re*me" })
        {
            var q = UniversalQuery.Parse(query);
            var expected = new List<(string, int)>();
            for (int i = 0; i < seg.EntryCount; i++)
            {
                ref readonly var e = ref seg.EntryAt(i);
                string name = seg.GetNameString(e.NameRef);
                string parent = seg.GetDirPath(e.DirIdx);
                int r = q.ScoreMatch(name, name.ToLowerInvariant(), parent.ToLowerInvariant(), e.IsDir, e.IsNoise, e.SizeBytes, e.ModifiedUnix, e.Mask, false);
                if (r >= 0) expected.Add((parent.EndsWith('\\') ? parent + name : parent + "\\" + name, r));
            }
            var actual = Search(seg, query);
            Assert.Equal(expected.OrderBy(x => x.Item1).ToList(), actual.OrderBy(x => x.Path).ToList());
        }
    }

    [Fact]
    public void FuzzyAndCaseBehaviourAreKept()
    {
        var seg = Build(out _);
        Assert.Contains(Search(seg, "REPORT"), h => h.Path.EndsWith("Report.TXT"));
        Assert.Contains(Search(seg, "rprt", fuzzy: true), h => h.Path.EndsWith("Report.TXT"));
        Assert.DoesNotContain(Search(seg, "rprt"), h => h.Path.EndsWith("Report.TXT"));
    }

    [Fact]
    public void NoiseAndDirectoryFlagsAreStored()
    {
        var seg = Build(out _);
        var hits = Search(seg, "index");
        Assert.Single(hits);
        Assert.Equal(1, (hits[0].Rank >> 4) & 1);                 // inside node_modules: noise
        Assert.Single(Search(seg, "folder:users"));
    }

    [Fact]
    public void CacheRoundTripKeepsEverything()
    {
        var seg = Build(out _);
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) seg.Write(bw);
        ms.Position = 0;
        IndexSegment back;
        using (var br = new BinaryReader(ms)) back = IndexSegment.Read(br);

        Assert.Equal(seg.DriveRoot, back.DriveRoot);
        Assert.Equal(seg.EntryCount, back.EntryCount);
        Assert.Equal(seg.DirCount, back.DirCount);
        for (int i = 0; i < seg.EntryCount; i++)
        {
            Assert.Equal(seg.GetNameString(seg.EntryAt(i).NameRef), back.GetNameString(back.EntryAt(i).NameRef));
            Assert.Equal(seg.EntryAt(i).Mask, back.EntryAt(i).Mask);
            Assert.Equal(seg.EntryAt(i).SizeBytes, back.EntryAt(i).SizeBytes);
        }
        Assert.Equal(Search(seg, "txt").OrderBy(x => x.Path), Search(back, "txt").OrderBy(x => x.Path));
    }

    [Fact]
    public void DamagedCacheIsRejected()
    {
        var seg = Build(out _);
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) seg.Write(bw);
        byte[] bytes = ms.ToArray();

        // Truncated.
        using (var br = new BinaryReader(new MemoryStream(bytes, 0, bytes.Length - 20)))
            Assert.ThrowsAny<Exception>(() => IndexSegment.Read(br));

        // An entry pointing at a folder that does not exist: flip the last entry's folder bits.
        var bad = (byte[])bytes.Clone();
        int dirFlagsOffset = bad.Length - 24 + 12;
        bad[dirFlagsOffset] = 0xFF; bad[dirFlagsOffset + 1] = 0xFF;
        using (var br = new BinaryReader(new MemoryStream(bad)))
            Assert.ThrowsAny<Exception>(() => IndexSegment.Read(br));
    }

    [Fact]
    public void SnapshotsAreCheapAndStayValidWhileTheBuilderGrows()
    {
        var b = new IndexBuilder(@"D:\");
        int root = b.AddBatch(-1, @"D:\", false, new List<RawFsItem> { F("a.txt") });
        var early = b.Snapshot();
        var chunkBefore = early.EntryChunks[0];

        var many = new List<RawFsItem>();
        for (int i = 0; i < 200_000; i++) many.Add(F("file" + i + ".txt"));
        b.AddBatch(root, "big", false, many);

        // The early snapshot still sees exactly what it saw, and shares the first chunk instead of copying it.
        Assert.Equal(1, early.EntryCount);
        Assert.Same(chunkBefore, early.EntryChunks[0]);
        Assert.Equal("a.txt", early.GetNameString(early.EntryAt(0).NameRef));

        var final = b.Snapshot(final: true);
        Assert.Equal(200_001, final.EntryCount);
        Assert.Equal(final.EntryCount, final.EntryChunks.Sum(c => c.Length));       // last chunk trimmed
        Assert.Equal("file199999.txt", final.GetNameString(final.EntryAt(200_000).NameRef));
        Assert.Equal(@"D:\big", final.GetDirPath(1));
    }

    [Fact]
    public void ManyEntriesAcrossChunksAreAllScanned()
    {
        var b = new IndexBuilder(@"E:\");
        int root = b.AddBatch(-1, @"E:\", false, new List<RawFsItem> { D("d") });
        int n = IndexSegment.EntryChunkSize * 2 + 123;
        var items = new List<RawFsItem>();
        for (int i = 0; i < n; i++) items.Add(F(i % 1000 == 0 ? "needle" + i + ".bin" : "hay" + i + ".bin"));
        b.AddBatch(root, "d", false, items);
        var seg = b.Snapshot(final: true);

        var q = UniversalQuery.Parse("needle");
        var sc = new SegmentScanner();
        for (int start = 0; start < seg.EntryCount; start += 8192)
            sc.Scan(seg, 0, start, Math.Min(start + 8192, seg.EntryCount), q, false, 10_000, CancellationToken.None);
        Assert.Equal((n + 999) / 1000, sc.Queue.Count);
    }
}
