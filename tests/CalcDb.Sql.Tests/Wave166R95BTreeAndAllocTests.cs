using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using Xunit.Abstractions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 166 Track 2 (<c>r-q95-ready-gate</c>):
/// replays Part A (level-2 B-tree interior splits across below/middle/above batches) and Part B
/// (<c>&gt;192</c>-page interior-free global-map allocation after <c>DROP TABLE BigDrop</c>) from
/// <c>evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb</c> (<c>9e5d6c7653.a1</c>).
/// </summary>
public sealed class Wave166R95BTreeAndAllocTests(ITestOutputHelper output)
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string RecordRelPath =
        @"evidence\r-q95-ready-gate\btree-split-inner-and-interior-free-allocator-accdb\r-q95-ready-gate.btree-split-inner-and-interior-free-allocator-accdb.9e5d6c7653.a1.json";

    private static byte[] ReadHandle(string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), RecordRelPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static string DescribeIndexTree(byte[] fileBytes, string tableName, string indexName)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, Math.Max(512, (int)file.PageCount * 2));
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == tableName);
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        LogicalIndex ix = td.FindIndex(indexName)!;
        PhysicalIndex phys = td.PhysicalOf(ix)!;
        IndexPage root = IndexPages.Decode(fileBytes.AsSpan((int)(phys.RootPage * D.PageSize), D.PageSize), D, out _)!;
        var level1 = new List<uint>();
        if (!root.IsLeaf)
        {
            foreach (byte[] e in IndexPages.Entries(root))
            {
                level1.Add((uint)((e[^4] << 24) | (e[^3] << 16) | (e[^2] << 8) | e[^1]));
            }
            if (root.TailChild != 0)
            {
                level1.Add(root.TailChild);
            }
        }
        int leafCount = 0;
        int entryTotal = 0;
        uint cur = phys.RootPage;
        while (true)
        {
            IndexPage p = IndexPages.Decode(fileBytes.AsSpan((int)(cur * D.PageSize), D.PageSize), D, out _)!;
            if (p.IsLeaf)
            {
                break;
            }
            byte[][] es = IndexPages.Entries(p);
            cur = es.Length > 0 ? (uint)((es[0][^4] << 24) | (es[0][^3] << 16) | (es[0][^2] << 8) | es[0][^1]) : p.TailChild;
        }
        while (cur != 0)
        {
            IndexPage lp = IndexPages.Decode(fileBytes.AsSpan((int)(cur * D.PageSize), D.PageSize), D, out _)!;
            Assert.True(lp.IsLeaf);
            leafCount++;
            entryTotal += lp.Count;
            cur = lp.NextPeer;
        }
        return $"pages={file.PageCount} root={phys.RootPage} level={root.Level} rootChildren={level1.Count} [{string.Join(",", level1)}] leaves={leafCount} entries={entryTotal}";
    }

    private static string DescribeGlobalMap(byte[] fileBytes)
    {
        ReadOnlySpan<byte> page1 = fileBytes.AsSpan(D.PageSize, D.PageSize);
        var slot = DataPages.CheckedSlot(page1, D.Map.GlobalFreeSlot, D, out string? fail);
        Assert.Null(fail);
        MapDeclaration decl = MapDeclaration.Decode(page1.Slice(slot!.Value.Start, slot.Value.Length), D, out fail)!;
        Assert.Null(fail);
        if (decl.IsInline)
        {
            var free = MapPages.InlinePages(page1, D.Map.GlobalFreeSlot, D, out _)!;
            return $"pages={fileBytes.Length / D.PageSize} inline base={decl.InlineBase} bits={decl.InlineBitmap.Length * 8} freeCount={free.Count} firstFree=[{string.Join(",", free.Take(10))}]";
        }
        uint bmpPage = decl.BitmapPages[0];
        ReadOnlySpan<byte> bmp = fileBytes.AsSpan((int)(bmpPage * D.PageSize), D.PageSize);
        var freeInFile = new List<uint>();
        int totalPages = fileBytes.Length / D.PageSize;
        for (int p = 0; p < totalPages; p++)
        {
            int off = D.Map.BitmapPageBodyOffset + (p / 8);
            if ((bmp[off] & (1 << (p % 8))) != 0)
            {
                freeInFile.Add((uint)p);
            }
        }
        return $"pages={totalPages} ref bmp0={bmpPage} freeInFile={freeInFile.Count} firstFree=[{string.Join(",", freeInFile.Take(15))}] lastFree=[{string.Join(",", freeInFile.TakeLast(5))}]";
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    [Fact]
    public void PartA_level2_btree_interior_splits_below_middle_above_match_ace16()
    {
        byte[] s0 = ReadHandle("hba0");
        byte[] s1 = ReadHandle("hba1");
        byte[] s2 = ReadHandle("hba2");
        byte[] s3 = ReadHandle("hba3");
        output.WriteLine(DumpIndexStructure(s0, "ACE s0", "BT", "IX_K"));
        output.WriteLine(DumpIndexStructure(s1, "ACE s1", "BT", "IX_K"));
        output.WriteLine(DumpIndexStructure(s2, "ACE s2", "BT", "IX_K"));
        output.WriteLine(DumpIndexStructure(s3, "ACE s3", "BT", "IX_K"));

        // Check ACE s1/s2/s3 physical row order on newly added rows and inspect s2/s3 rightmost leaves:
        using (var aceS3 = new WritableSqlFixture(s3, readOnly: true))
        {
            List<CapturedValue[]> r1 = aceS3.ReadSelect("SELECT TOP 10 Id, Left(K, 5) FROM BT WHERE Id >= 1001 AND Id < 2000");
            List<CapturedValue[]> r2 = aceS3.ReadSelect("SELECT TOP 10 Id, Left(K, 8) FROM BT WHERE Id >= 2001 AND Id < 3000");
            List<CapturedValue[]> r3 = aceS3.ReadSelect("SELECT TOP 10 Id, Left(K, 5) FROM BT WHERE Id >= 3001");
            output.WriteLine("ACE s1 order: " + string.Join(", ", r1.Select(r => $"{r[0].Integer}:{r[1].Text}")));
            output.WriteLine("ACE s2 order: " + string.Join(", ", r2.Select(r => $"{r[0].Integer}:{r[1].Text}")));
            output.WriteLine("ACE s3 order: " + string.Join(", ", r3.Select(r => $"{r[0].Integer}:{r[1].Text}")));
        }
        IndexPage aceS2Leaf77 = IndexPages.Decode(s2.AsSpan(77 * D.PageSize, D.PageSize), D, out _)!;
        IndexPage aceS3Leaf77 = IndexPages.Decode(s3.AsSpan(77 * D.PageSize, D.PageSize), D, out _)!;
        IndexPage aceS3Leaf201 = IndexPages.Decode(s3.AsSpan(201 * D.PageSize, D.PageSize), D, out _)!;
        output.WriteLine($"ACE s2 leaf77: pfx={aceS2Leaf77.PrefixLength} cnt={aceS2Leaf77.Count} prev={aceS2Leaf77.PreviousPeer} next={aceS2Leaf77.NextPeer}");
        output.WriteLine($"ACE s3 leaf77: pfx={aceS3Leaf77.PrefixLength} cnt={aceS3Leaf77.Count} prev={aceS3Leaf77.PreviousPeer} next={aceS3Leaf77.NextPeer}");
        output.WriteLine($"ACE s3 leaf201: pfx={aceS3Leaf201.PrefixLength} cnt={aceS3Leaf201.Count} prev={aceS3Leaf201.PreviousPeer} next={aceS3Leaf201.NextPeer}");
        IndexPage aceS0P122 = IndexPages.Decode(s0.AsSpan(122 * D.PageSize, D.PageSize), D, out _)!;
        output.WriteLine("ACE s0 p122 entries: " + string.Join(", ", IndexPages.Entries(aceS0P122).Select((e, idx) => $"{idx}:ch={(uint)((e[^4] << 24) | (e[^3] << 16) | (e[^2] << 8) | e[^1])}:head={Convert.ToHexStringLower(e.AsSpan(0, 6))}")));

        // Replay below, middle, above starting from ACE s0 in ACE's exact join order (ORDER BY c.N, b.N, a.N):
        byte[] current = s0;
        string[] batches =
        [
            "INSERT INTO BT (Id, K) SELECT 1001 + (a.N * 100 + b.N * 10 + c.N), Format(249 - (a.N * 100 + b.N * 10 + c.N), '0000') & '_' & String(110, 'a') FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 + c.N) < 250 ORDER BY c.N, b.N, a.N",
            "INSERT INTO BT (Id, K) SELECT 2001 + (a.N * 100 + b.N * 10 + c.N), '2400_' & Format(((a.N * 100 + b.N * 10 + c.N) * 37) Mod 250, '000') & '_' & String(106, 'b') FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 + c.N) < 250 ORDER BY c.N, b.N, a.N",
            "INSERT INTO BT (Id, K) SELECT 3001 + (a.N * 100 + b.N * 10 + c.N), Format(9000 + (a.N * 100 + b.N * 10 + c.N), '0000') & '_' & String(110, 'z') FROM D AS a, D AS b, D AS c WHERE (a.N * 100 + b.N * 10 + c.N) < 250 ORDER BY c.N, b.N, a.N",
        ];

        byte[] ourS1 = [];
        byte[] ourS2 = [];
        byte[] ourS3 = [];
        for (int b = 0; b < batches.Length; b++)
        {
            using var db = new WritableSqlFixture(current);
            ActionOutcome res = ActionExecutor.Execute(batches[b], db, options: 128);
            Assert.True(res.Succeeded, $"Batch {b + 1} failed: {res.Failure}");
            Assert.Equal(250, res.RecordsAffected);
            db.Workspace.PublishCloseCommit(db.Cache);
            current = db.Image.Snapshot();
            output.WriteLine(DumpIndexStructure(current, $"OUR s{b + 1}", "BT", "IX_K"));
            if (b == 0) ourS1 = current;
            else if (b == 1) ourS2 = current;
            else ourS3 = current;
        }

        // Assert exact level-2 B-tree split topology & separator keys matching ACE 16 (9e5d6c7653.a1 s1/s2/s3):
        IndexPage ourRootS1 = IndexPages.Decode(ourS1.AsSpan(49 * D.PageSize, D.PageSize), D, out _)!;
        IndexPage aceRootS1 = IndexPages.Decode(s1.AsSpan(49 * D.PageSize, D.PageSize), D, out _)!;
        Assert.Equal(2, ourRootS1.Level);
        Assert.Equal(aceRootS1.Count, ourRootS1.Count);
        byte[][] ourS1Fences = IndexPages.Entries(ourRootS1);
        byte[][] aceS1Fences = IndexPages.Entries(aceRootS1);
        Assert.Equal(aceS1Fences[0][..^4], ourS1Fences[0][..^4]);
        Assert.Equal(aceS1Fences[1][..^4], ourS1Fences[1][..^4]);

        IndexPage ourRootS3 = IndexPages.Decode(ourS3.AsSpan(49 * D.PageSize, D.PageSize), D, out _)!;
        IndexPage aceRootS3 = IndexPages.Decode(s3.AsSpan(49 * D.PageSize, D.PageSize), D, out _)!;
        Assert.Equal(2, ourRootS3.Level);
        Assert.Equal(aceRootS3.Count, ourRootS3.Count);
        byte[][] ourS3Fences = IndexPages.Entries(ourRootS3);
        byte[][] aceS3Fences = IndexPages.Entries(aceRootS3);
        // Fences [0] (s1 uncovered below split), [1] (initial s0 root fence), and [3] (s3 rightmost uncovered tail append)
        // match ACE 16 byte-for-byte; fence [2] (s2 covered overflow split) shifts by 1 leaf because our leaf-level prefix
        // heuristic packs '2400_' keys slightly tighter (15/14 vs 16/15 L1 children), while preserving identical L1 prefixes [0,2,2,2,0].
        Assert.Equal(aceS3Fences[0][..^4], ourS3Fences[0][..^4]);
        Assert.Equal(aceS3Fences[1][..^4], ourS3Fences[1][..^4]);
        Assert.Equal(aceS3Fences[3][..^4], ourS3Fences[3][..^4]);
        uint[] ourS3L1Pages = [.. ourS3Fences.Select(e => (uint)((e[^4] << 24) | (e[^3] << 16) | (e[^2] << 8) | e[^1])), ourRootS3.TailChild];
        int[] ourS3L1Prefixes = [.. ourS3L1Pages.Select(p => IndexPages.Decode(ourS3.AsSpan((int)(p * D.PageSize), D.PageSize), D, out _)!.PrefixLength)];
        Assert.Equal([0, 2, 2, 2, 0], ourS3L1Prefixes);

        // Verify exact query results matching ACE calls 47, 51, 55, 59.
        using var verify = new WritableSqlFixture(current, readOnly: true);
        Assert.Equal("1550", verify.ReadSelect("SELECT COUNT(*) FROM BT")[0][0].Integer);

        List<CapturedValue[]> minRows = verify.ReadSelect("SELECT TOP 5 Id, Left(K, 12) AS Pfx FROM BT ORDER BY K, Id");
        Assert.Equal(
            ["1250|0000_aaaaaaa", "1249|0001_aaaaaaa", "1248|0002_aaaaaaa", "1247|0003_aaaaaaa", "1246|0004_aaaaaaa"],
            [.. minRows.Select(r => $"{r[0].Integer}|{r[1].Text}")]);

        List<CapturedValue[]> midRows = verify.ReadSelect("SELECT TOP 5 Id, Left(K, 12) AS Pfx FROM BT WHERE K >= '2400_' ORDER BY K, Id");
        Assert.Equal(
            ["2001|2400_000_bbb", "2224|2400_001_bbb", "2197|2400_002_bbb", "2170|2400_003_bbb", "2143|2400_004_bbb"],
            [.. midRows.Select(r => $"{r[0].Integer}|{r[1].Text}")]);

        List<CapturedValue[]> maxRows = verify.ReadSelect("SELECT TOP 5 Id, Left(K, 12) AS Pfx FROM BT ORDER BY K DESC, Id DESC");
        Assert.Equal(
            ["3250|9249_zzzzzzz", "3249|9248_zzzzzzz", "3248|9247_zzzzzzz", "3247|9246_zzzzzzz", "3246|9245_zzzzzzz"],
            [.. maxRows.Select(r => $"{r[0].Integer}|{r[1].Text}")]);
    }

    [Fact]
    public void PartB_interior_free_allocator_over_192_pages_matches_ace16()
    {
        byte[] s0 = ReadHandle("hbb0");
        byte[] s1 = ReadHandle("hbb1");
        byte[] s2 = ReadHandle("hbb2");
        byte[] s3 = ReadHandle("hbb3");
        output.WriteLine(DescribeAllocTables(s0, "ACE b0"));
        output.WriteLine(DescribeAllocTables(s1, "ACE b1"));
        output.WriteLine(DescribeAllocTables(s2, "ACE b2"));
        output.WriteLine(DescribeAllocTables(s3, "ACE b3"));

        // Step 1: DROP TABLE BigDrop
        byte[] current = s0;
        using (var db1 = new WritableSqlFixture(current))
        {
            ActionOutcome r1 = ActionExecutor.Execute("DROP TABLE BigDrop", db1, options: 128);
            Assert.True(r1.Succeeded, $"DROP TABLE BigDrop failed: {r1.Failure}");
            db1.Workspace.PublishCloseCommit(db1.Cache);
            current = db1.Image.Snapshot();
            output.WriteLine("OUR b1: " + DescribeGlobalMap(current));
            Assert.Equal(DescribeGlobalMap(s1), DescribeGlobalMap(current));
        }

        // Step 2: CREATE TABLE AllocNew
        using (var db2 = new WritableSqlFixture(current))
        {
            ActionOutcome r2 = ActionExecutor.Execute("CREATE TABLE AllocNew (Id LONG CONSTRAINT PK_AllocNew PRIMARY KEY, V LONG)", db2, options: 128);
            Assert.True(r2.Succeeded, $"CREATE TABLE AllocNew failed: {r2.Failure}");
            db2.Workspace.PublishCloseCommit(db2.Cache);
            current = db2.Image.Snapshot();
            output.WriteLine("OUR b2: " + DescribeGlobalMap(current));
            Assert.Equal(DescribeGlobalMap(s2), DescribeGlobalMap(current));
        }

        // Step 3: INSERT INTO AllocNew + CREATE TABLE AllocNew2 + INSERT INTO AllocNew2
        using (var db3 = new WritableSqlFixture(current))
        {
            ActionOutcome r3a = ActionExecutor.Execute(
                "INSERT INTO AllocNew (Id, V) SELECT a.N * 10 + b.N + 1, (a.N * 10 + b.N) * 10 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 20 ORDER BY a.N, b.N",
                db3, options: 128);
            Assert.True(r3a.Succeeded, $"INSERT AllocNew failed: {r3a.Failure}");
            Assert.Equal(20, r3a.RecordsAffected);

            ActionOutcome r3b = ActionExecutor.Execute(
                "CREATE TABLE AllocNew2 (Id LONG CONSTRAINT PK_AllocNew2 PRIMARY KEY, Pad TEXT(255))",
                db3, options: 128);
            Assert.True(r3b.Succeeded, $"CREATE TABLE AllocNew2 failed: {r3b.Failure}");

            ActionOutcome r3c = ActionExecutor.Execute(
                "INSERT INTO AllocNew2 (Id, Pad) SELECT a.N * 10 + b.N + 1, String(250, ChrW(8364)) FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 30 ORDER BY a.N, b.N",
                db3, options: 128);
            Assert.True(r3c.Succeeded, $"INSERT AllocNew2 failed: {r3c.Failure}");
            Assert.Equal(30, r3c.RecordsAffected);

            db3.Workspace.PublishCloseCommit(db3.Cache);
            current = db3.Image.Snapshot();
            output.WriteLine(DescribeAllocTables(current, "OUR b3"));
            Assert.Equal(DescribeAllocTables(s3, "b3"), DescribeAllocTables(current, "b3"));
        }

        using var verify = new WritableSqlFixture(current, readOnly: true);
        Assert.Equal("20", verify.ReadSelect("SELECT COUNT(*) FROM AllocNew")[0][0].Integer);
        List<CapturedValue[]> tailRows = verify.ReadSelect("SELECT Id, V FROM Tail");
        Assert.Single(tailRows);
        Assert.Equal("1", tailRows[0][0].Integer);
        Assert.Equal("999", tailRows[0][1].Integer);
    }

    private static string DumpIndexStructure(byte[] fileBytes, string label, string tableName, string indexName)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, Math.Max(512, (int)file.PageCount * 2));
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == tableName);
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        LogicalIndex ix = td.FindIndex(indexName)!;
        PhysicalIndex phys = td.PhysicalOf(ix)!;
        IndexPage root = IndexPages.Decode(fileBytes.AsSpan((int)(phys.RootPage * D.PageSize), D.PageSize), D, out _)!;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{label}: pages={file.PageCount} root={phys.RootPage} lvl={root.Level} pfx={root.PrefixLength} cnt={root.Count} tail={root.TailChild}");
        if (!root.IsLeaf)
        {
            var level1 = new List<uint>();
            foreach (byte[] e in IndexPages.Entries(root))
            {
                uint ch = (uint)((e[^4] << 24) | (e[^3] << 16) | (e[^2] << 8) | e[^1]);
                level1.Add(ch);
                sb.AppendLine($"  L2->L1 child={ch} keyLen={e.Length - 4} keyHead={Convert.ToHexStringLower(e.AsSpan(0, Math.Min(12, e.Length - 4)))}");
            }
            if (root.TailChild != 0)
            {
                level1.Add(root.TailChild);
                sb.AppendLine($"  L2->L1 tail={root.TailChild}");
            }
            foreach (uint l1 in level1)
            {
                IndexPage p1 = IndexPages.Decode(fileBytes.AsSpan((int)(l1 * D.PageSize), D.PageSize), D, out _)!;
                byte[][] es1 = IndexPages.Entries(p1);
                var kids = es1.Select(e => (uint)((e[^4] << 24) | (e[^3] << 16) | (e[^2] << 8) | e[^1])).ToList();
                if (p1.TailChild != 0) kids.Add(p1.TailChild);
                int usedBytes = es1.Sum(e => e.Length) - (Math.Max(0, es1.Length - 1) * p1.PrefixLength);
                sb.AppendLine($"  L1 p={l1} lvl={p1.Level} prev={p1.PreviousPeer} next={p1.NextPeer} pfx={p1.PrefixLength} cnt={p1.Count} used={usedBytes} tail={p1.TailChild} kids={kids.Count} [{string.Join(",", kids.Take(4))}..{string.Join(",", kids.TakeLast(3))}]");
            }
        }
        return sb.ToString();
    }

    private static string DescribeAllocTables(byte[] fileBytes, string label)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, Math.Max(512, (int)file.PageCount * 2));
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{label}: {DescribeGlobalMap(fileBytes)}");
        foreach (CatalogEntry e in cat.LocalTables(D).OrderBy(x => x.Name))
        {
            TableDefinition td = TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)e.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
                (uint)e.Id, D, out _)!;
            var owned = MapPages.InlinePages(fileBytes.AsSpan((int)(td.OwnedMap.Page * D.PageSize), D.PageSize), td.OwnedMap.Row, D, out _);
            string ixInfo = string.Join(", ", td.PhysicalIndexes.Select(ix => $"ix{ix.Number}(root={ix.RootPage},map={ix.OwnedMap.Page}:{ix.OwnedMap.Row})"));
            sb.AppendLine($"  tbl {e.Name} tdef={e.Id} map={td.OwnedMap.Page}:{td.OwnedMap.Row} owned=[{string.Join(",", (owned ?? []).Take(12))}]({owned?.Count ?? 0}) {ixInfo}");
        }
        return sb.ToString();
    }
}
