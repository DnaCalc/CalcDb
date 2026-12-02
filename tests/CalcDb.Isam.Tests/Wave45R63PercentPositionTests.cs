using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// R-CURSOR-1 CUR-POP / CUR-SEEK replay over <c>r-q63-ready-gate/percent-position-table-and-index-accdb-mdb</c>
/// (<c>57a61528a5.a1.json</c>) for multi-page ACCDB and Jet 4 MDB tables with deleted holes, freed empty pages,
/// descending and composite indexes, and post-delete indexed <c>PercentPosition</c>.
/// </summary>
public sealed class Wave45R63PercentPositionTests
{
    private const string RecordPath =
        @"evidence\r-q63-ready-gate\percent-position-table-and-index-accdb-mdb\r-q63-ready-gate.percent-position-table-and-index-accdb-mdb.57a61528a5.a1.json";

    private const string Pga1Sha = "bd80cf13c8a25bbcbb4e5535f7f951c0b979b622ae5d68087c08723b4db0ffa1";
    private const string Pgm1Sha = "c9bdab0a6b8ac296fc46fe2119c8560b2d8447f936c4f10a66a65ba3e5f9d67b";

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

    private sealed class MemTarget(MemoryDatabaseFile file, PageCache cache) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache c, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = ReferenceEquals(c, cache) ? null : "other cache";
            return failure is null ? file : null;
        }
    }

    private static (MemoryDatabaseFile File, PageCache Cache, FormatDescriptor Format, TableDefinition Table, TableEditContext Context) OpenTable(
        string sha,
        FormatDescriptor d,
        string tableName)
    {
        byte[] bytes = Reads.Value[sha];
        var image = new MemoryDatabaseFile(bytes, d.PageSize);
        var cache = new PageCache(image, image.Incarnation, d.PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, d, image.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = catalog.LocalTables(d).Single(e => e.Name == tableName);
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null, d, 64, out _)!;
        TableDefinition def = TableDefDecoder.Decode(seg, (uint)entry.Id, d, out _)!;
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(DatabaseHeader.Decode(bytes.AsSpan(0, d.PageSize), d).SortOrder), ExpressionUse.Query));
        var semantics = MutationSemantics.Compile(entry.Name, def, null, binder, d.IndexDescriptor, []);
        var ctx = new TableEditContext(semantics, new StoredUniqueProbe(cache, d, def, image.PageCount), 7177, false, new TableFootprints(cache, d, def, image.PageCount), null);
        return (image, cache, d, def, ctx);
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static float Pct(TableCursor rs)
    {
        float? pct = rs.PercentPosition(out CursorFailure? f);
        Assert.Null(f);
        return pct!.Value;
    }

    private static long Col(TableCursor rs, string name) => rs.Read(name).Value!.Integer;

    [Fact]
    public void SmallT_storage_puts_and_indexed_post_delete_percent_position_match_oracle()
    {
        (MemoryDatabaseFile fa, PageCache ca, FormatDescriptor da, TableDefinition smallT, TableEditContext ctx) = OpenTable(Pga1Sha, FormatDescriptor.Jet4Family, "SmallT");
        using (fa)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemTarget(fa, ca), Scheduler = new Edit.CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            var src = new PageSource(ca, ws);
            using TableCursor rs = TableCursor.Open(src, da, smallT, fa.PageCount, 1, out _)!;

            // Calls 38..62: storage order over 1 page (5 rows)
            Assert.Equal(0f, Pct(rs));
            Assert.Equal(MoveOutcome.ReachedBoundary, rs.MovePrevious());
            Assert.Equal(0f, Pct(rs));
            Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
            Assert.Equal(80f, Pct(rs));
            Assert.Equal(MoveOutcome.ReachedBoundary, rs.MoveNext());
            Assert.Equal(100f, Pct(rs));

            foreach ((float put, long expectedId, float expectedPct) in new[]
            {
                (0f, 1L, 0f),
                (20f, 2L, 20f),
                (50f, 3L, 40f),
                (80f, 5L, 80f),
                (100f, 5L, 80f),
                (-1f, 1L, 0f),
            })
            {
                Assert.Null(rs.SetPercentPosition(put));
                Assert.Equal(expectedId, Col(rs, "ID"));
                Assert.Equal(expectedPct, Pct(rs));
            }
            Assert.Equal(CursorFailure.OutOfRange, rs.SetPercentPosition(-214729760f));

            // Calls 63..70: PK_SmallT Seek(=3) -> Delete() -> PercentPosition()==25 -> MoveNext()==(ID 5, 50)
            Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_SmallT"));
            Assert.Equal(IndexRefusal.None, rs.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 3))], out bool found));
            Assert.True(found);

            using var frame = new EditFrame(ctx, rs, ws);
            Assert.True(frame.Delete().Succeeded);
            Assert.Equal(25f, Pct(rs));
            Assert.Equal(MoveOutcome.Moved, rs.MoveNext());
            Assert.Equal(5L, Col(rs, "ID"));
            Assert.Equal(50f, Pct(rs));
        }
    }

    [Fact]
    public void MultiT_accdb_storage_getter_and_index_seek_and_percent_position_match_oracle()
    {
        (MemoryDatabaseFile fa, PageCache ca, FormatDescriptor da, TableDefinition multiT, TableEditContext ctx) = OpenTable(Pga1Sha, FormatDescriptor.Jet4Family, "MultiT");
        using (fa)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Scheduler = new Edit.CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            var src = new PageSource(ca, ws);
            using var scan = ScanNavigator.Open(src, da, multiT, fa.PageCount, out _)!;
            Assert.Equal(18, scan.PageCount);

            using TableCursor rs = TableCursor.Open(src, da, multiT, fa.PageCount, 1, out _)!;

            // Verify storage-order getter at every ACE landing row from calls 81..113 (18 owned pages after ID 15..28 delete)
            foreach ((long targetId, float expectedPct) in new[]
            {
                (1L, 0f),
                (10L, 16.666666f),
                (14L, 25f),
                (37L, 44.444443f),
                (45L, 59.25926f),
                (50L, 68.51852f),
                (59L, 85.18519f),
                (63L, 92.59259f),
                (64L, 94.44444f),
            })
            {
                Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
                while (!rs.Eof && Col(rs, "ID") != targetId)
                {
                    rs.MoveNext();
                }
                Assert.False(rs.Eof);
                Assert.Equal(expectedPct, Pct(rs));
            }

            // Calls 114..125: PK_MultiT
            Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_MultiT"));
            Assert.Equal(IndexRefusal.None, rs.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 30))], out bool f1));
            Assert.True(f1);
            Assert.Equal(28f, Pct(rs));
            Assert.Equal(MoveOutcome.Moved, rs.MoveNext());
            Assert.Equal(31L, Col(rs, "ID"));
            Assert.Equal(30f, Pct(rs));
            Assert.Null(rs.SetPercentPosition(25f));
            Assert.Equal(13L, Col(rs, "ID"));
            Assert.Equal(22f, Pct(rs));
            Assert.Null(rs.SetPercentPosition(50f));
            Assert.Equal(40L, Col(rs, "ID"));
            Assert.Equal(48f, Pct(rs));

            // Calls 126..135: IX_Desc (V DESC)
            Assert.Equal(IndexRefusal.None, rs.SetIndex("IX_Desc"));
            Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
            Assert.Equal(73L, Col(rs, "V"));
            Assert.Equal(0f, Pct(rs));
            Assert.Null(rs.SetPercentPosition(50f));
            Assert.Equal(48L, Col(rs, "V"));
            Assert.Equal(48f, Pct(rs));
            Assert.Equal(IndexRefusal.None, rs.Seek(SeekOperator.GreaterOrEqual, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 40))], out bool f2));
            Assert.True(f2);
            Assert.Equal(40L, Col(rs, "V"));
            Assert.Equal(64f, Pct(rs));

            // Calls 136..147: IX_Comp (G ASC, V DESC)
            Assert.Equal(IndexRefusal.None, rs.SetIndex("IX_Comp"));
            Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
            Assert.Equal(1L, Col(rs, "G"));
            Assert.Equal(41L, Col(rs, "V"));
            Assert.Equal(0f, Pct(rs));
            Assert.Null(rs.SetPercentPosition(50f));
            Assert.Equal(3L, Col(rs, "G"));
            Assert.Equal(62L, Col(rs, "V"));
            Assert.Equal(48f, Pct(rs));
            Assert.Equal(IndexRefusal.None, rs.Seek(SeekOperator.GreaterOrEqual, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 2)), new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 40))], out bool f3));
            Assert.True(f3);
            Assert.Equal(14L, Col(rs, "ID"));
            Assert.Equal(12f, Pct(rs));
        }
    }

    [Fact]
    public void MultiT_mdb_storage_getter_and_IX_Comp_delete_percent_position_match_oracle()
    {
        (MemoryDatabaseFile fm, PageCache cm, FormatDescriptor dm, TableDefinition multiTm, TableEditContext ctx) = OpenTable(Pgm1Sha, FormatDescriptor.Jet4Family, "MultiT");
        using (fm)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemTarget(fm, cm), Scheduler = new Edit.CountingScheduler(), Clock = static () => TimeSpan.Zero })
        {
            var src = new PageSource(cm, ws);
            using var scan = ScanNavigator.Open(src, dm, multiTm, fm.PageCount, out _)!;
            Assert.Equal(9, scan.PageCount);

            using TableCursor rs = TableCursor.Open(src, dm, multiTm, fm.PageCount, 1, out _)!;

            // Storage-order getter at MDB ACE landing rows (calls 234..248)
            foreach ((long targetId, float expectedPct) in new[]
            {
                (1L, 0f),
                (6L, 18.518518f),
                (18L, 38.88889f),
                (22L, 55.555557f),
                (32L, 94.44444f),
            })
            {
                Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
                while (!rs.Eof && Col(rs, "ID") != targetId)
                {
                    rs.MoveNext();
                }
                Assert.False(rs.Eof);
                Assert.Equal(expectedPct, Pct(rs));
            }

            // Calls 249..254: IX_Comp PercentPosition(50) -> ID 20, 45.833332 -> Delete -> 47.826088
            Assert.Equal(IndexRefusal.None, rs.SetIndex("IX_Comp"));
            Assert.Null(rs.SetPercentPosition(50f));
            Assert.Equal(20L, Col(rs, "ID"));
            Assert.Equal(45.833332f, Pct(rs));
            using var frame = new EditFrame(ctx, rs, ws);
            Assert.True(frame.Delete().Succeeded);
            Assert.Equal(47.826088f, Pct(rs));
        }
    }
}
