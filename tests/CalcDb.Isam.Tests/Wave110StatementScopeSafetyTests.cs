using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 110 Track 1 <see cref="StatementScope"/> safety regression tests (<c>II-08</c>, <c>R-TXN-1</c>,
/// <c>W-05</c>, <c>BUG-CRB-035</c>):
/// <list type="bullet">
///   <item>Uncompleted <see cref="StatementScope.Dispose"/> defaults to <see cref="StatementScope.Abort"/> so
///     an unhandled exception unwinding mid-statement never publishes partial multi-row or AutoNumber edits to disk.</item>
///   <item>Inside an enclosing <c>BeginTrans</c> level (<c>Depth == 1</c>), uncompleted <see cref="StatementScope.Dispose"/>
///     rolls back staged statement edits to the pre-statement checkpoint while leaving the outer transaction open.</item>
///   <item>Explicit <see cref="StatementScope.Complete"/> continues to publish all accepted edits atomically.</item>
/// </list>
/// </summary>
public sealed class Wave110StatementScopeSafetyTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder Sort = NewDatabaseRequest.GeneralLegacySort;
    private const ulong FixedDateBits = 0x40E6A0E0F2520000UL;

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = "none";
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = "none";
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted)
        {
            notAdmitted = "none";
            return null;
        }
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class SimpleTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }

        public bool IsExclusiveSession(PageCache cache) => false;
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image)
        {
            File = new MemoryDatabaseFile([.. image], PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, PageSize, 256);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = new SimpleTarget(File),
                Scheduler = new ImmediateScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public ulong EffectivePages => PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), Workspace.OverlayOf(Cache));

        public void SyncPages()
        {
            if (Workspace.OverlayOf(Cache) is null)
            {
                Cache.NoteExtent(File.PageCount);
                Pages = File.PageCount;
            }
        }

        public CatalogSnapshot OpenCatalog()
        {
            PrivateOverlay? ov = Workspace.OverlayOf(Cache);
            ulong extent = EffectivePages;
            return CatalogBootstrap.Open(Cache, D, extent, out CatalogFailure? fail, readProperties: true, overlay: ov)
                ?? throw new InvalidOperationException($"Catalog open failed: {fail}");
        }

        public SchemaWriter OpenWriter() => new(Cache, D, OpenCatalog(), EffectivePages, Sort, Workspace.OverlayOf(Cache));

        public TableDefinition DecodeTable(CatalogEntry entry)
        {
            PrivateOverlay? ov = Workspace.OverlayOf(Cache);
            var source = new PageSource(Cache, ov);
            uint tdefPage = (uint)entry.Id;
            TableDefSegmentView seg = TableDefSegmentView.Open(
                tdefPage,
                p =>
                {
                    using PagePin? pin = source.Pin(p).Pin;
                    return pin is null ? null : pin.Bytes.ToArray();
                },
                D,
                16,
                out string? segFail) ?? throw new InvalidOperationException($"TableDefSegmentView failed for {entry.Name}: {segFail}");
            return TableDefDecoder.Decode(seg, tdefPage, D, out string? fail)
                ?? throw new InvalidOperationException($"TableDef decode failed for {entry.Name}: {fail}");
        }

        public TableEditContext MakeContext(string tableName)
        {
            CatalogSnapshot cat = OpenCatalog();
            CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
            TableDefinition td = DecodeTable(entry);
            MutationSemantics sem = MutationSemantics.Compile(tableName, td, null, NoRules.Instance, D.IndexDescriptor);
            return new TableEditContext(
                sem,
                new StoredUniqueProbe(Cache, D, td, EffectivePages),
                lcid: 1033,
                footprints: new TableFootprints(Cache, D, td, EffectivePages));
        }

        public List<int> ReadIntColumn(string tableName, string columnName)
        {
            CatalogSnapshot cat = OpenCatalog();
            CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
            TableDefinition td = DecodeTable(entry);
            ColumnDescriptor col = td.Columns.Single(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
            var values = new List<int>();
            using TableCursor cur = TableCursor.Open(new PageSource(Cache, Workspace.OverlayOf(Cache)), D, td, EffectivePages, 0, out _)!;
            for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                FieldResult read = cur.Read(col);
                Assert.True(read.Succeeded);
                values.Add((int)read.Value.Integer);
            }
            return values;
        }

        public void Dispose()
        {
            Workspace.Dispose();
        }
    }

    private static byte[] FreshAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            D);

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = v };

    [Fact]
    public void StatementScope_DisposeWithoutComplete_AtDepth0_AbortsAndPublishesZeroBytes()
    {
        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Counter), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();

        TableEditContext ctx = s.MakeContext("T");
        try
        {
            TableDefinition td = ctx.Semantics.Table;
            ColumnDescriptor vCol = td.Columns.Single(c => c.Name == "V");

            // Seed 1 committed row via explicit Complete().
            using (StatementScope seedScope = s.Workspace.BeginStatement())
            using (TableCursor seedCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!)
            using (var seedFrame = new EditFrame(ctx, seedCur, s.Workspace))
            {
                Assert.True(seedFrame.AddNew().Succeeded);
                Assert.True(seedFrame.Assign(vCol, I4(10)).Succeeded);
                Assert.True(seedFrame.Update().Succeeded);
                Assert.True(seedScope.Complete().Succeeded);
            }
            s.SyncPages();
            Assert.Equal([10], s.ReadIntColumn("T", "V"));
            Assert.Equal(1L, ctx.Counter!.Last);

            byte[] diskBeforeUnwind = s.File.Snapshot();

            // Simulate an unhandled exception unwinding after staging 2 new rows inside BeginStatement() without calling Complete().
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using StatementScope stmt = s.Workspace.BeginStatement();
                using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!;
                using var frame = new EditFrame(ctx, cur, s.Workspace);

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(vCol, I4(20)).Succeeded);
                Assert.True(frame.Update().Succeeded);

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(vCol, I4(30)).Succeeded);
                Assert.True(frame.Update().Succeeded);

                throw new InvalidOperationException("simulated mid-statement crash");
            }));
            Assert.Contains("simulated mid-statement crash", ex.Message);

            // StatementScope.Dispose() must have called Abort(): zero bytes changed on disk, no partial rows visible,
            // InStatement cleared, and AutoNumber counter restored.
            Assert.False(s.Workspace.InStatement);
            Assert.Equal(diskBeforeUnwind, s.File.Snapshot());
            Assert.Equal([10], s.ReadIntColumn("T", "V"));
            Assert.Equal(1L, ctx.Counter!.Last);

            // Subsequent normal statement with explicit Complete() still publishes cleanly and gets AutoNumber 2.
            using (StatementScope nextScope = s.Workspace.BeginStatement())
            using (TableCursor nextCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!)
            using (var nextFrame = new EditFrame(ctx, nextCur, s.Workspace))
            {
                Assert.True(nextFrame.AddNew().Succeeded);
                Assert.True(nextFrame.Assign(vCol, I4(40)).Succeeded);
                Assert.True(nextFrame.Update().Succeeded);
                Assert.True(nextScope.Complete().Succeeded);
            }
            s.SyncPages();
            Assert.Equal([10, 40], s.ReadIntColumn("T", "V"));
            Assert.Equal([1, 2], s.ReadIntColumn("T", "ID"));
        }
        finally
        {
            ctx.Semantics.Dispose();
        }
    }

    [Fact]
    public void StatementScope_DisposeWithoutComplete_InsideBeginTrans_RollsBackOnlyStatementLeavingOuterTxnIntact()
    {
        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();

        TableEditContext ctx = s.MakeContext("T");
        try
        {
            TableDefinition td = ctx.Semantics.Table;
            ColumnDescriptor idCol = td.Columns[0];
            ColumnDescriptor vCol = td.Columns[1];

            // Seed one committed row at depth 0 so the table has a data page before opening BeginTrans.
            using (StatementScope seed = s.Workspace.BeginStatement())
            using (TableCursor seedCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!)
            using (var seedFrame = new EditFrame(ctx, seedCur, s.Workspace))
            {
                Assert.True(seedFrame.AddNew().Succeeded);
                Assert.True(seedFrame.Assign(idCol, I4(10)).Succeeded);
                Assert.True(seedFrame.Assign(vCol, I4(10)).Succeeded);
                UpdateOutcome seedUpd = seedFrame.Update();
                Assert.True(seedUpd.Succeeded, seedUpd.ToString());
                Assert.True(seed.Complete().Succeeded);
            }
            s.SyncPages();

            Assert.Null(s.Workspace.BeginTrans());
            Assert.Equal(1, s.Workspace.Depth);

            // First statement inside BeginTrans succeeds and calls Complete().
            using (StatementScope s1 = s.Workspace.BeginStatement())
            using (TableCursor cur1 = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!)
            using (var frame1 = new EditFrame(ctx, cur1, s.Workspace))
            {
                Assert.True(frame1.AddNew().Succeeded);
                Assert.True(frame1.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame1.Assign(vCol, I4(100)).Succeeded);
                UpdateOutcome upd1 = frame1.Update();
                Assert.True(upd1.Succeeded, upd1.ToString());
                Assert.True(s1.Complete().Succeeded);
            }

            // Second statement inside BeginTrans throws before Complete() -> Dispose() aborts only statement 2.
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using StatementScope s2 = s.Workspace.BeginStatement();
                using TableCursor cur2 = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, td, s.Pages, 0, out _)!;
                using var frame2 = new EditFrame(ctx, cur2, s.Workspace);

                Assert.True(frame2.AddNew().Succeeded);
                Assert.True(frame2.Assign(idCol, I4(2)).Succeeded);
                Assert.True(frame2.Assign(vCol, I4(200)).Succeeded);
                UpdateOutcome upd2 = frame2.Update();
                Assert.True(upd2.Succeeded, upd2.ToString());

                throw new InvalidOperationException("abort statement 2");
            }));

            Assert.False(s.Workspace.InStatement);
            Assert.Equal(1, s.Workspace.Depth);

            // Committing the outer transaction publishes ONLY seed (10) + row 1 (from s1), NOT row 2 (from aborted s2).
            Assert.True(s.Workspace.CommitTrans().Succeeded);
            s.SyncPages();
            Assert.Equal([10, 1], s.ReadIntColumn("T", "ID"));
            Assert.Equal([10, 100], s.ReadIntColumn("T", "V"));
        }
        finally
        {
            ctx.Semantics.Dispose();
        }
    }
}
