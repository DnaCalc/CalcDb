using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 50 Track B (<c>r-q68-ready-gate</c>) Phase 1 ISAM cursor parity tests:
/// <list type="bullet">
/// <item><c>mdb-pos-create-pages-and-date-append-accdb</c> (<c>27023f7cfd.a1</c>): MDB <c>Delete + PercentPosition(3021) + MovePrevious -&gt; BOF</c>
/// and <c>M2</c> 228-row storage scan order.</item>
/// <item><c>cursor-percent-partial-and-requery-accdb</c> (<c>0e40d843b2.a1</c>): <c>Big</c> / <c>G</c> <c>TableCursor.PercentPosition</c>
/// and <c>Big</c> partial-population Dynaset (<c>501 -&gt; 2048</c>).</item>
/// <item><c>edit-pub-and-cx-history-persist-accdb</c> (<c>50cf0fcf65.a1</c>): keyless <c>ND</c> <c>PopulationCursor</c> + <c>EditFrame</c>
/// update and delete.</item>
/// </list>
/// </summary>
public sealed class Wave50R68CursorTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R68MdbRelPath =
        @"evidence\r-q68-ready-gate\mdb-pos-create-pages-and-date-append-accdb\r-q68-ready-gate.mdb-pos-create-pages-and-date-append-accdb.27023f7cfd.a1.json";

    private const string R68PctRelPath =
        @"evidence\r-q68-ready-gate\cursor-percent-partial-and-requery-accdb\r-q68-ready-gate.cursor-percent-partial-and-requery-accdb.0e40d843b2.a1.json";

    private const string R68EditRelPath =
        @"evidence\r-q68-ready-gate\edit-pub-and-cx-history-persist-accdb\r-q68-ready-gate.edit-pub-and-cx-history-persist-accdb.50cf0fcf65.a1.json";

    private sealed class MemoryTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache target, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(root, relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static (MemoryDatabaseFile File, PageCache Cache, TableDefinition Table, TableEditContext Ctx) OpenTable(byte[] bytes, string name)
    {
        var file = new MemoryDatabaseFile([.. bytes], D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        cache.NoteExtent(file.PageCount);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == name);
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => { using PagePin? pin = cache.Pin(p).Pin; return pin?.Bytes.ToArray(); }, D, 64, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        PropertyBlob? blob = entry.Properties is { Length: > 0 } ? PropertyBlob.Read(entry.Properties, out _) : null;
        TextSortOrder sortOrder = DatabaseHeader.Decode(bytes.AsSpan(0, D.PageSize), D).SortOrder;
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(sortOrder), ExpressionUse.Query));
        MutationSemantics sem = MutationSemantics.Compile(name, td, blob, binder, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(cache, D, td, file.PageCount),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(cache, D, td, file.PageCount));
        return (file, cache, td, ctx);
    }

    [Fact]
    public void R_q68_mdb_delete_last_percent_position_3021_then_move_previous_lands_at_bof()
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 17..44)
        byte[] pgm0 = ReadHandle(R68MdbRelPath, "pgm0");
        (MemoryDatabaseFile file, PageCache cache, TableDefinition td, TableEditContext ctx) = OpenTable(pgm0, "T");
        ColumnDescriptor idCol = td.Columns.Single(c => c.Name == "ID");
        using (file)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemoryTarget(file), Clock = static () => TimeSpan.Zero })
        {
            using var rs = TableCursor.Open(new PageSource(cache, ws), D, td, file.PageCount, 1, out _)!;
            Assert.Equal(IndexRefusal.None, rs.SetIndex("PK_T"));
            using var frame = new EditFrame(ctx, rs, ws);

            Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
            Assert.True(frame.Delete().Succeeded);
            Assert.False(rs.Bof);
            Assert.False(rs.Eof);
            Assert.Equal(0f, rs.PercentPosition(out CursorFailure? f1));
            Assert.Null(f1);
            Assert.Equal(CursorFailure.DeletedRecord, rs.Read(idCol).Failure);

            Assert.Equal(MoveOutcome.Moved, rs.MoveNext());
            Assert.False(rs.Bof);
            Assert.False(rs.Eof);
            Assert.Equal(14.285714f, rs.PercentPosition(out _));
            Assert.Equal(3L, rs.Read(idCol).Value.Integer);

            Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
            Assert.True(frame.Delete().Succeeded);
            Assert.False(rs.Bof);
            Assert.False(rs.Eof);
            Assert.Null(rs.PercentPosition(out CursorFailure? f2));
            Assert.Equal(CursorFailure.NoCurrentRecord, f2);
            Assert.Equal(CursorFailure.DeletedRecord, rs.Read(idCol).Failure);

            Assert.Equal(MoveOutcome.ReachedBoundary, rs.MovePrevious());
            Assert.True(rs.Bof);
            Assert.False(rs.Eof);
            Assert.Null(rs.PercentPosition(out CursorFailure? f3));
            Assert.Equal(CursorFailure.NoCurrentRecord, f3);
            Assert.Equal(CursorFailure.NoCurrentRecord, rs.Read(idCol).Failure);
            Assert.Equal(6, rs.RecordCount);
        }
    }

    [Fact]
    public void R_q68_m2_storage_scan_order_matches_ace_228_rows()
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 55..65)
        byte[] pgp0 = ReadHandle(R68MdbRelPath, "pgp0");
        (MemoryDatabaseFile file, PageCache cache, TableDefinition td, TableEditContext ctx) = OpenTable(pgp0, "M2");
        ColumnDescriptor idCol = td.Columns.Single(c => c.Name == "ID");
        using (file)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Clock = static () => TimeSpan.Zero })
        {
            using var rs = TableCursor.Open(new PageSource(cache, ws), D, td, file.PageCount, 1, out _)!;
            Assert.Equal(228, rs.RecordCount);
            Assert.Equal(MoveOutcome.Moved, rs.MoveFirst());
            Assert.Equal(449L, rs.Read(idCol).Value.Integer);
            Assert.Equal(MoveOutcome.Moved, rs.MoveNext());
            Assert.Equal(385L, rs.Read(idCol).Value.Integer);
            Assert.Equal(MoveOutcome.Moved, rs.MoveLast());
            Assert.Equal(199L, rs.Read(idCol).Value.Integer);
            Assert.Equal(MoveOutcome.Moved, rs.MovePrevious());
            Assert.Equal(198L, rs.Read(idCol).Value.Integer);
        }
    }

    [Fact]
    public void R_q68_big_and_g_table_percent_position_and_big_partial_population_match_ace()
    {
        // evidence/r-q68-ready-gate/cursor-percent-partial-and-requery-accdb (0e40d843b2.a1)
        byte[] pgb0 = ReadHandle(R68PctRelPath, "pgb0");
        using (var f = new MemoryDatabaseFile([.. pgb0], D.PageSize))
        {
            var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
            c.NoteExtent(f.PageCount);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _, readProperties: false)!;
            CatalogEntry be = cat.LocalTables(D).Single(e => e.Name == "Big");
            TableDefinition big = TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)be.Id, p => { using PagePin? pin = c.Pin(p).Pin; return pin?.Bytes.ToArray(); }, D, 64, out _)!,
                (uint)be.Id,
                D,
                out _)!;
            using var ws = new TransactionCoordinator(new LockerId(1)) { Clock = static () => TimeSpan.Zero };
            var src = new PageSource(c, ws);

            using var tbl = TableCursor.Open(src, D, big, f.PageCount, 1, out _)!;
            Assert.Equal(2048, tbl.RecordCount);
            Assert.Equal(0f, tbl.PercentPosition(out _));
            Assert.Equal(MoveOutcome.Moved, tbl.MoveNext());
            Assert.Equal(MoveOutcome.Moved, tbl.MoveLast());
            Assert.True(tbl.PercentPosition(out _) > 99.3f);
            Assert.Equal(MoveOutcome.ReachedBoundary, tbl.MoveNext());
            Assert.Equal(100f, tbl.PercentPosition(out _));

            using var pop = PopulationCursor.Open(src, D, big, f.PageCount, forwardOnly: false, out _)!;
            Assert.Equal(1, pop.RecordCount);
            Assert.Equal(MoveOutcome.Moved, pop.MoveNext());
            Assert.Equal(501, pop.RecordCount);
            Assert.Equal(MoveOutcome.Moved, pop.Move(499));
            Assert.Equal(501, pop.RecordCount);
            Assert.Equal(MoveOutcome.Moved, pop.MoveLast());
            Assert.Equal(2048, pop.RecordCount);
            Assert.Equal(99.95117f, pop.PercentPosition(out _));
        }

        byte[] pgp0 = ReadHandle(R68PctRelPath, "pgp0");
        using (var f = new MemoryDatabaseFile([.. pgp0], D.PageSize))
        {
            var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
            c.NoteExtent(f.PageCount);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _, readProperties: false)!;
            CatalogEntry ge = cat.LocalTables(D).Single(e => e.Name == "G");
            TableDefinition g = TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)ge.Id, p => { using PagePin? pin = c.Pin(p).Pin; return pin?.Bytes.ToArray(); }, D, 64, out _)!,
                (uint)ge.Id,
                D,
                out _)!;
            using var ws = new TransactionCoordinator(new LockerId(1)) { Clock = static () => TimeSpan.Zero };
            using var tbl = TableCursor.Open(new PageSource(c, ws), D, g, f.PageCount, 1, out _)!;
            Assert.Equal(175, tbl.RecordCount);
            Assert.Equal(0f, tbl.PercentPosition(out _));
            Assert.Equal(MoveOutcome.ReachedBoundary, tbl.Move(175));
            Assert.Equal(100f, tbl.PercentPosition(out _));
        }
    }

    [Fact]
    public void R_q68_keyless_nd_population_cursor_edit_and_delete_succeed()
    {
        // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1, pglks0)
        byte[] ks0 = ReadHandle(R68EditRelPath, "pglks0");
        (MemoryDatabaseFile file, PageCache cache, TableDefinition td, TableEditContext ctx) = OpenTable(ks0, "ND");
        ColumnDescriptor bCol = td.Columns.Single(c => c.Name == "B");
        using (file)
        using (ctx.Semantics)
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemoryTarget(file), Clock = static () => TimeSpan.Zero })
        {
            using var cur = PopulationCursor.Open(new PageSource(cache, ws), D, td, file.PageCount, forwardOnly: false, out _)!;
            using var frame = new EditFrame(ctx, cur, ws);

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.True(frame.Edit().Succeeded);
            frame.AssignNative(bCol, new NativeValue(NativeKind.Text) { Text = "Y2" });
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.Detail);

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            UpdateOutcome del = frame.Delete();
            Assert.True(del.Succeeded, del.Detail);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal("Y2", cur.Read(bCol).Value.Text);
            Assert.Equal(3, cur.RecordCount);
        }
    }
}
