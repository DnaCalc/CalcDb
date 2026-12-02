using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using Xunit.Abstractions;

namespace CalcDb.Isam.Tests;

public sealed class Wave45R63SortCollationTests(ITestOutputHelper output)
{
    private const string RecordPath =
        @"evidence\r-q63-ready-gate\sort-non-general-collation-keys-accdb\r-q63-ready-gate.sort-non-general-collation-keys-accdb.0185fad55b.a1.json";

    private const string SrcSha = "90443117a4b5f8f482eb3d4ecde045a2a0e0f067d0a6e17180979d79f958e3a3";
    private const string DeSha = "920e7e6e58a305e5c4ddc3247dc2d9db4be8ce0522b44caa67653f3dbbb61b34";
    private const string SvSha = "981e091c8b5239f784e37d6769f19842a330b0fb4c4985e4d124efeed81ef75c";
    private const string CzSha = "a1aad6a3723d82544ba2c96933dd051e0b53dc23dfe4c93a222a7ddc6a19aae4";
    private const string JpSha = "f0beb036626214e4ddacd40dbb26ecba6e14f80ca93ab71579aca45c1406b81d";
    private const string FrSha = "9e982a8a1a01751651ac67b5a870f806fb782fdfe2f90861bd22932d58948508";
    private const string EsSha = "53515570f440533bb9ce6a8c4913e1388f2ed8d7df282a9a1d4cb52ee879bd54";

    private static readonly Lazy<Dictionary<string, byte[]>> Reads = new(() =>
    {
        string root = RepoRoot();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(root, RecordPath));
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (HandleEvent e in record.Capture!.Events.OfType<HandleEvent>())
        {
            if (e.Op == "read" && e.Bytes is { Length: > 0 } && e.BytesSha256 is { Length: > 0 })
            {
                map.TryAdd(e.BytesSha256, Convert.FromHexString(e.Bytes));
            }
        }
        return map;
    });

    private static string RepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        return root;
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static string? ReadTextCol(TableCursor cur, ColumnDescriptor col)
    {
        TextFieldRead tr = cur.ReadText(col);
        if (!tr.Result.Succeeded || !tr.HasText)
        {
            return null;
        }
        char[] buf = new char[tr.Shape.Units];
        tr.DecodeInto(buf);
        return new string(buf);
    }

    [Fact]
    public void Inspect_all_6_collations_and_TBig_page_splits()
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var cases = new (string Name, string Sha)[]
        {
            ("src-gen", SrcSha),
            ("de-0407", DeSha),
            ("sv-041D", SvSha),
            ("cz-0405", CzSha),
            ("jp-0411", JpSha),
            ("fr-040C", FrSha),
            ("es-040A", EsSha),
        };

        foreach ((string name, string sha) in cases)
        {
            byte[] img = Reads.Value[sha];
            byte[] p0 = HeaderMask.Decode(img.AsSpan(0, d.PageSize), d);
            DatabaseHeader hdr = DatabaseHeader.Decode(p0, d);
            var f = new MemoryDatabaseFile(img, d.PageSize);
            var c = new PageCache(f, f.Incarnation, d.PageSize, 256);
            using (f)
            using (var ws = new TransactionCoordinator(new LockerId(1)) { Scheduler = new Edit.CountingScheduler(), Clock = static () => TimeSpan.Zero })
            {
                var src = new PageSource(c, ws);
                CatalogSnapshot cat = CatalogBootstrap.Open(c, d, f.PageCount, out _, readProperties: true)!;
                CatalogEntry tEnt = cat.LocalTables(d).Single(e => e.Name == "T");
                TableDefSegmentView tSeg = TableDefSegmentView.Open((uint)tEnt.Id, p => c.Pin(p).Pin is { } pin ? Copy(pin) : null, d, 64, out _)!;
                TableDefinition tDef = TableDefDecoder.Decode(tSeg, (uint)tEnt.Id, d, out _)!;

                var rowMap = new Dictionary<RowId, (long Id, string? K)>();
                ColumnDescriptor kCol = tDef.Columns.Single(x => x.Name == "K");
                using (var cur = TableCursor.Open(src, d, tDef, f.PageCount, 1, out _)!)
                {
                    cur.MoveFirst();
                    while (!cur.Eof)
                    {
                        long id = cur.Read("ID").Value!.Integer;
                        string? k = ReadTextCol(cur, kCol);
                        rowMap[cur.CurrentRow!.Value] = (id, k);
                        cur.MoveNext();
                    }
                }

                output.WriteLine($"=== {name} pages={f.PageCount} sort={hdr.SortOrder} ===");
                foreach (string ixName in new[] { "IX_K", "IX_KD" })
                {
                    LogicalIndex li = tDef.LogicalIndexes.Single(x => x.Name == ixName);
                    PhysicalIndex pi = tDef.PhysicalIndexes.Single(x => x.Number == li.PhysicalNumber);
                    output.WriteLine($"  Index {ixName} root={pi.RootPage}:");
                    IndexPage ixPage = IndexPages.Decode(img.AsSpan((int)pi.RootPage * d.PageSize, d.PageSize), d, out _)!;
                    for (int i = 0; i < ixPage.Count; i++)
                    {
                        IndexEntryView ev = ixPage.Entry(i);
                        (long id, string? k) = rowMap[new RowId(ev.DataPage, ev.RowSlot)];
                        string keyHex = Convert.ToHexStringLower(ev.Key.ToArray());
                        output.WriteLine($"    [{i:D2}] id={id:D2} K={(k is null ? "<NULL>" : $"'{k}'")} key={keyHex}");
                    }
                }

                CatalogEntry bEnt = cat.LocalTables(d).Single(e => e.Name == "TBig");
                TableDefSegmentView bSeg = TableDefSegmentView.Open((uint)bEnt.Id, p => c.Pin(p).Pin is { } pin ? Copy(pin) : null, d, 64, out _)!;
                TableDefinition bDef = TableDefDecoder.Decode(bSeg, (uint)bEnt.Id, d, out _)!;
                var bRowMap = new Dictionary<RowId, (long Id, string? K)>();
                ColumnDescriptor bkCol = bDef.Columns.Single(x => x.Name == "K");
                using (var cur = TableCursor.Open(src, d, bDef, f.PageCount, 1, out _)!)
                {
                    cur.MoveFirst();
                    while (!cur.Eof)
                    {
                        long id = cur.Read("ID").Value!.Integer;
                        string? k = ReadTextCol(cur, bkCol);
                        bRowMap[cur.CurrentRow!.Value] = (id, k);
                        cur.MoveNext();
                    }
                }
                LogicalIndex bli = bDef.LogicalIndexes.Single(x => x.Name == "IX_KBig");
                PhysicalIndex bpi = bDef.PhysicalIndexes.Single(x => x.Number == bli.PhysicalNumber);
                byte[] rootRaw = img.AsSpan((int)bpi.RootPage * d.PageSize, d.PageSize).ToArray();
                IndexPage rootIp = IndexPages.Decode(rootRaw, d, out _)!;
                output.WriteLine($"  TBig IX_KBig root={bpi.RootPage} isLeaf={rootIp.IsLeaf} level={rootIp.Level} count={rootIp.Count} tailChild={rootIp.TailChild}");
                if (!rootIp.IsLeaf)
                {
                    var children = new List<uint>();
                    for (int i = 0; i < rootIp.Count; i++)
                    {
                        IndexEntryView ev = rootIp.Entry(i);
                        uint childPg = ev.ChildPage!.Value;
                        children.Add(childPg);
                        output.WriteLine($"    interior[{i}] -> child={childPg} sepKey={Convert.ToHexStringLower(ev.Key.ToArray())} row={ev.DataPage}.{ev.RowSlot}");
                    }
                    children.Add(rootIp.TailChild);
                    for (int ci = 0; ci < children.Count; ci++)
                    {
                        uint cp = children[ci];
                        IndexPage lp = IndexPages.Decode(img.AsSpan((int)cp * d.PageSize, d.PageSize), d, out _)!;
                        IndexEntryView fEv = lp.Entry(0);
                        IndexEntryView lEv = lp.Entry(lp.Count - 1);
                        var rf = bRowMap[new RowId(fEv.DataPage, fEv.RowSlot)];
                        var rl = bRowMap[new RowId(lEv.DataPage, lEv.RowSlot)];
                        output.WriteLine($"    leaf[{ci}] page={cp} count={lp.Count} free={lp.FreeCount} prev={lp.PreviousPeer} next={lp.NextPeer} prefix={lp.PrefixLength} first=(id={rf.Id} K='{rf.K}' len={fEv.Key.Length}) last=(id={rl.Id} K='{rl.K}' len={lEv.Key.Length})");
                        if (ci == 0)
                        {
                            for (int ei = 0; ei < lp.Count; ei++)
                            {
                                IndexEntryView ev = lp.Entry(ei);
                                var r = bRowMap[new RowId(ev.DataPage, ev.RowSlot)];
                                if (r.Id <= 8)
                                {
                                    output.WriteLine($"      sample id={r.Id} K='{r.K}' key={Convert.ToHexStringLower(ev.Key.ToArray())}");
                                }
                            }
                        }
                    }
                }
                if (name == "fr-040C")
                {
                    for (int pg = 40; pg < (int)f.PageCount; pg++)
                    {
                        byte kind = img[pg * d.PageSize];
                        uint owner = BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(pg * d.PageSize + 8, 4));
                        output.WriteLine($"    fr page[{pg}]: kind=0x{kind:X2} owner={owner}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData("de-0407.accdb", DeSha, 0x0407, 1252)]
    [InlineData("sv-041D.accdb", SvSha, 0x041D, 1252)]
    [InlineData("cz-0405.accdb", CzSha, 0x0405, 1250)]
    [InlineData("jp-0411.accdb", JpSha, 0x0411, 932)]
    [InlineData("fr-040C.accdb", FrSha, 0x040C, 1252)]
    [InlineData("es-040A.accdb", EsSha, 0x040A, 1252)]
    public void Compact_0185fad55b_matches_all_6_non_general_collations_byte_for_byte(
        string caseName,
        string dstSha,
        ushort targetSortId,
        ushort targetCodePage)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] srcBytes = Reads.Value[SrcSha];
        byte[] expectedDst = Reads.Value[dstSha];

        byte[] decodedDstPage0 = HeaderMask.Decode(expectedDst.AsSpan(0, d.PageSize), d);
        ulong dstCreationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        var request = new CompactRequest(
            TargetFormat: FileFormat.Ace2007,
            TargetSortOrder: new TextSortOrder(targetSortId, 0, 0),
            TargetCodePage: targetCodePage,
            CreationDateBits: dstCreationDateBits);

        CompactResult result = DatabaseCompactor.Compact(srcBytes, request, d);
        Assert.True(result.Succeeded, $"{caseName}: {result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        InspectionReport report = Inspector.Inspect(result.Image!, d);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        byte[] actual = result.Image!;
        Assert.Equal(expectedDst.Length, actual.Length);

        // Zero unused EntryArea slack past active entries on index pages (0x03/0x04), where ACE retains
        // uninitialized scratch bytes in the unused FreeCount tail (e.g. P52/P53/P54 in 0185fad55b).
        byte[] comparable = NormalizeUnusedIndexSlack(expectedDst, d);

        var diffPages = new List<string>();
        int totalDiffs = 0;
        int pageCount = comparable.Length / d.PageSize;
        for (int p = 0; p < pageCount; p++)
        {
            int pageDiffs = 0;
            int firstOff = -1;
            int baseOff = p * d.PageSize;
            for (int o = 0; o < d.PageSize; o++)
            {
                if (comparable[baseOff + o] != actual[baseOff + o])
                {
                    if (firstOff < 0)
                    {
                        firstOff = o;
                    }
                    pageDiffs++;
                    totalDiffs++;
                }
            }
            if (pageDiffs > 0)
            {
                diffPages.Add($"p{p}({pageDiffs}B @0x{firstOff:X4}: exp=0x{comparable[baseOff + firstOff]:X2} act=0x{actual[baseOff + firstOff]:X2})");
            }
        }

        Assert.True(
            totalDiffs == 0,
            $"{caseName}: {totalDiffs} byte diffs across {diffPages.Count} page(s): {string.Join(", ", diffPages.Take(12))}");
    }

    private static byte[] NormalizeUnusedIndexSlack(byte[] image, FormatDescriptor d)
    {
        byte[] copy = [.. image];
        int pageCount = copy.Length / d.PageSize;
        for (int p = 0; p < pageCount; p++)
        {
            Span<byte> pg = copy.AsSpan(p * d.PageSize, d.PageSize);
            if (pg[0] is 0x03 or 0x04 && IndexPages.Decode(pg, d, out _) is { } ip)
            {
                int used = d.IndexPage.EntryAreaBytes - ip.FreeCount;
                int slackStart = d.IndexPage.EntryAreaOffset + used;
                if (slackStart < d.PageSize && ip.FreeCount > 0)
                {
                    pg[slackStart..(d.IndexPage.EntryAreaOffset + d.IndexPage.EntryAreaBytes)].Clear();
                }
            }
        }
        return copy;
    }

    [Theory]
    [InlineData("de-0407", DeSha, "IX_K", "ß", true, "ß")]
    [InlineData("de-0407", DeSha, "IX_K", "ss", true, "ß")]
    [InlineData("de-0407", DeSha, "IX_K", "ä", true, "ä")]
    [InlineData("sv-041D", SvSha, "IX_K", "w", true, "w")]
    [InlineData("sv-041D", SvSha, "IX_K", "ö", true, "ö")]
    [InlineData("cz-0405", CzSha, "IX_K", "ch", true, "ch")]
    [InlineData("cz-0405", CzSha, "IX_K", "ř", true, "ř")]
    [InlineData("jp-0411", JpSha, "IX_K", "あ", true, "あ")]
    [InlineData("jp-0411", JpSha, "IX_K", "ア", true, "あ")]
    [InlineData("jp-0411", JpSha, "IX_K", "亜", true, "亜")]
    [InlineData("fr-040C", FrSha, "IX_K", "é", true, "é")]
    [InlineData("es-040A", EsSha, "IX_K", "ll", true, "ll")]
    [InlineData("es-040A", EsSha, "IX_K", "ñ", true, "ñ")]
    public void TableCursor_Seek_on_0185fad55b_matches_ACE_collation_keys_and_refuses_unrecorded(
        string caseName,
        string sha,
        string indexName,
        string seekText,
        bool expectedFound,
        string expectedMatch)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] img = Reads.Value[sha];
        using var f = new MemoryDatabaseFile(img, d.PageSize);
        var c = new PageCache(f, f.Incarnation, d.PageSize, 256);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Scheduler = new Edit.CountingScheduler(), Clock = static () => TimeSpan.Zero };
        var src = new PageSource(c, ws);
        CatalogSnapshot cat = CatalogBootstrap.Open(c, d, f.PageCount, out _, readProperties: true)!;
        CatalogEntry tEnt = cat.LocalTables(d).Single(e => e.Name == "T");
        TableDefSegmentView tSeg = TableDefSegmentView.Open((uint)tEnt.Id, p => c.Pin(p).Pin is { } pin ? Copy(pin) : null, d, 64, out _)!;
        TableDefinition tDef = TableDefDecoder.Decode(tSeg, (uint)tEnt.Id, d, out _)!;
        ColumnDescriptor kCol = tDef.Columns.Single(x => x.Name == "K");

        using var cur = TableCursor.Open(src, d, tDef, f.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, cur.SetIndex(indexName));
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(seekText.AsMemory()))], out bool found));
        Assert.Equal(expectedFound, found);
        if (expectedFound)
        {
            Assert.Equal(expectedMatch, ReadTextCol(cur, kCol));
        }
        Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_KD"));
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(seekText.AsMemory()))], out bool descFound));
        Assert.Equal(expectedFound, descFound);
        Assert.Equal(IndexRefusal.SortOrderNotModelled, cur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText("\u6F22".AsMemory()))], out _));

        // 2-level IX_KBig (root P52 -> leaves P53..P54/P55)
        CatalogEntry bEnt = cat.LocalTables(d).Single(e => e.Name == "TBig");
        TableDefSegmentView bSeg = TableDefSegmentView.Open((uint)bEnt.Id, p => c.Pin(p).Pin is { } pin ? Copy(pin) : null, d, 64, out _)!;
        TableDefinition bDef = TableDefDecoder.Decode(bSeg, (uint)bEnt.Id, d, out _)!;
        ColumnDescriptor bkCol = bDef.Columns.Single(x => x.Name == "K");
        using var bCur = TableCursor.Open(src, d, bDef, f.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, bCur.SetIndex("IX_KBig"));
        bCur.MoveFirst();
        Assert.False(bCur.Eof);
        string firstBig = ReadTextCol(bCur, bkCol)!;
        Assert.Equal(IndexRefusal.None, bCur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(firstBig.AsMemory()))], out bool bigFound));
        Assert.True(bigFound, $"{caseName} IX_KBig first row Seek failed");
    }
}
