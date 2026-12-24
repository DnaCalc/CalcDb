using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 176 Track 1 focused ISAM tests (<c>R-TXN-1</c>, <c>R-FMT-2</c>, <c>R-EDIT-1</c>):
/// <list type="bullet">
/// <item>Jet 4 MDB depth-1 multi-table existing-page AutoNumber rollback (<see cref="TransactionCoordinator.Rollback"/>)
/// against <c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c> (<c>e0c88af29b.a1</c>
/// <c>hmr1</c> <c>mdb-rel-after</c>) plus refusal when an AutoNumber is consumed only by <c>AddNew</c> + <c>CancelUpdate</c>.</item>
/// <item>Non-empty regular-table ACCDB AutoNumber <c>3058</c> Null-in-index refusal inside <c>BeginStatement</c> with
/// an active session reservation pool (<c>evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb</c> <c>ed7353154e.a1</c>
/// <c>pgdx0</c> <c>DX6</c>, <c>evidence/r-fix-fmt-sort/sort3b-dao-index-flags</c> <c>db95f1620a.a1</c>) vs freshly reopened
/// session (<c>reservedPool.Count == 0</c>) and recordset <c>AddNew</c>/<c>Update</c> outside a statement staying refused
/// (<see cref="MutationOpen.CounterWrite"/>).</item>
/// </list>
/// </summary>
public sealed class Wave176IsamRollbackAnd3058Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Jet4_mdb_depth1_multi_table_existing_page_rollback_persists_both_autonumbers_and_refuses_cancelupdate_only()
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1 hmr1)
        byte[] mdbImage = ReadHandleBytes(
            "r-q97-ready-gate",
            "xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb",
            "hmr1");

        // 1. Accepted inserts on CntT (dynaset AddNew + statement INSERT) and CntT2 (statement INSERT) inside depth-1
        // BeginTrans -> Rollback writes both TDEF +0x14 in +1 commit with no Close commit required.
        using (var db = new RawIsamHarness((byte[])mdbImage.Clone()))
        {
            ulong commitBefore = D.Header.CommitCounter.Read(db.Image.Snapshot().AsSpan(0, D.PageSize));
            TableDefinition cntT = db.OpenTable("CntT");
            TableDefinition cntT2 = db.OpenTable("CntT2");

            using MutationSemantics semT = MutationSemantics.Compile("CntT", cntT, null, new NoRules(), D.IndexDescriptor);
            var ctxT = new TableEditContext(semT, new StoredUniqueProbe(db.Cache, D, cntT, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, cntT, db.PageCount));
            using MutationSemantics semT2 = MutationSemantics.Compile("CntT2", cntT2, null, new NoRules(), D.IndexDescriptor);
            var ctxT2 = new TableEditContext(semT2, new StoredUniqueProbe(db.Cache, D, cntT2, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, cntT2, db.PageCount));

            Assert.Null(db.Workspace.BeginTrans());
            InsertTag(db, cntT, ctxT, "rb-dyn", inStatement: false);
            InsertTag(db, cntT, ctxT, "rb-sql", inStatement: true);
            InsertTag(db, cntT2, ctxT2, "rb-sql2", inStatement: true);

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            Assert.Equal(0, db.Workspace.Depth);
            Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));

            byte[] after = db.Image.Snapshot();
            Assert.Equal(commitBefore + 1UL, D.Header.CommitCounter.Read(after.AsSpan(0, D.PageSize)));
            Assert.Equal(4u, (uint)D.TableDef.AutoNumber.Read(after.AsSpan((int)(cntT.FirstPage * D.PageSize), D.PageSize)));
            Assert.Equal(3u, (uint)D.TableDef.AutoNumber.Read(after.AsSpan((int)(cntT2.FirstPage * D.PageSize), D.PageSize)));
        }

        // 2. Unrecorded neighbour: AddNew + CancelUpdate on CntT (no accepted Insert for CntT) + Insert on CntT2 -> CounterWrite.
        using (var db = new RawIsamHarness((byte[])mdbImage.Clone()))
        {
            TableDefinition cntT = db.OpenTable("CntT");
            TableDefinition cntT2 = db.OpenTable("CntT2");

            using MutationSemantics semT = MutationSemantics.Compile("CntT", cntT, null, new NoRules(), D.IndexDescriptor);
            var ctxT = new TableEditContext(semT, new StoredUniqueProbe(db.Cache, D, cntT, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, cntT, db.PageCount));
            using MutationSemantics semT2 = MutationSemantics.Compile("CntT2", cntT2, null, new NoRules(), D.IndexDescriptor);
            var ctxT2 = new TableEditContext(semT2, new StoredUniqueProbe(db.Cache, D, cntT2, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, cntT2, db.PageCount));

            Assert.Null(db.Workspace.BeginTrans());
            using (TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, cntT, db.PageCount, 0, out _)!)
            using (var frame = new EditFrame(ctxT, cur, db.Workspace))
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.CancelUpdate().Succeeded);
            }
            InsertTag(db, cntT2, ctxT2, "rb-only-t2", inStatement: true);

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.CounterWrite, rb.Open);
            Assert.Equal(1, db.Workspace.Depth);
            Assert.True(db.Workspace.CommitTrans().Succeeded);
        }
    }

    [Fact]
    public void NonEmpty_regular_accdb_3058_admits_active_pool_statement_and_refuses_cold_reopen_or_recordset()
    {
        // evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1 pgdx0 = after-dx-ddl-close):
        // DX6 has (S COUNTER, K TEXT(20), N LONG) with Required index IX on (K) at physical 0.
        byte[] afterDdl = ReadHandleBytes(
            "r-q67-ready-gate",
            "sort3-np-and-delete-burst-accdb",
            "pgdx0");

        // 1. Same session with an active session reservation pool (reservedPool.Count > 0, matching r-q67 / sort3b):
        // 3058 returns NullInIndex, writes TDEF AutoNumber=2 (+1 on page 0 +3586), allocates 0 pages and consumes 0 reserved pages.
        byte[] seededClosed;
        using (var db = new RawIsamHarness((byte[])afterDdl.Clone()))
        {
            var writer = new SchemaWriter(db.Cache, D, db.Catalog, db.PageCount, NewDatabaseRequest.GeneralSort);
            SchemaOutcome warm = writer.CreateTable(
                db.Workspace,
                new CreateTableRequest("WarmPool", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
                0,
                0);
            Assert.True(warm.Succeeded, warm.Refused?.NotWritten ?? warm.Accepted.Detail);

            TableDefinition dx6 = db.OpenTable("DX6");
            using MutationSemantics sem = MutationSemantics.Compile("DX6", dx6, null, new NoRules(), D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, dx6, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, dx6, db.PageCount));

            using (StatementScope stmt = db.Workspace.BeginStatement(isInsertSelect: false))
            {
                using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, dx6, db.PageCount, 0, out _)!;
                using var frame = new EditFrame(ctx, cur, db.Workspace) { AllowSingleRowDaoNullInIndexAutoNumberBurn = true };
                Assert.True(frame.AddNew().Succeeded);
                ColumnDescriptor kCol = dx6.Columns.Single(c => c.Name == "K");
                Assert.True(frame.AssignNative(kCol, new NativeValue(NativeKind.Text) { Text = "a" }).Succeeded);
                Assert.True(frame.Update().Succeeded);
                Assert.True(stmt.Complete().Succeeded);
            }

            byte[] before3058 = db.Image.Snapshot();
            ulong commitBefore = D.Header.CommitCounter.Read(before3058.AsSpan(0, D.PageSize));
            int reservedBefore = db.Workspace.SessionReservedPages(db.Cache).Count;
            Assert.True(reservedBefore > 0);

            using (StatementScope stmt = db.Workspace.BeginStatement(isInsertSelect: false))
            {
                using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, dx6, db.PageCount, 0, out _)!;
                using var frame = new EditFrame(ctx, cur, db.Workspace) { AllowSingleRowDaoNullInIndexAutoNumberBurn = true };
                Assert.True(frame.AddNew().Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.False(upd.Succeeded);
                Assert.Equal(MutationOpen.None, upd.Open);
                Assert.Equal(MutationError.NullInIndex, upd.Error?.Number);
                Assert.True(stmt.Complete().Succeeded);
            }

            byte[] after3058 = db.Image.Snapshot();
            Assert.Equal(before3058.Length, after3058.Length);
            Assert.Equal(reservedBefore, db.Workspace.SessionReservedPages(db.Cache).Count);
            Assert.Equal(commitBefore + 1UL, D.Header.CommitCounter.Read(after3058.AsSpan(0, D.PageSize)));
            Assert.Equal(1u, D.TableDef.RowCount.Read(after3058.AsSpan((int)(dx6.FirstPage * D.PageSize), D.PageSize)));
            Assert.Equal(2u, (uint)D.TableDef.AutoNumber.Read(after3058.AsSpan((int)(dx6.FirstPage * D.PageSize), D.PageSize)));

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }
            seededClosed = db.Image.Snapshot();
        }

        // 2. Freshly reopened session (reservedPool.Count == 0): stays refused by name (MutationOpen.CounterWrite)
        // with 0 bytes written (no oracle record covers non-empty regular 3058 without an active extent reservation).
        using (var db = new RawIsamHarness((byte[])seededClosed.Clone()))
        {
            TableDefinition dx6 = db.OpenTable("DX6");
            Assert.Empty(db.Workspace.SessionReservedPages(db.Cache));

            using (StatementScope stmt = db.Workspace.BeginStatement(isInsertSelect: false))
            {
                using MutationSemantics sem = MutationSemantics.Compile("DX6", dx6, null, new NoRules(), D.IndexDescriptor);
                var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, dx6, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, dx6, db.PageCount));
                using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, dx6, db.PageCount, 0, out _)!;
                using var frame = new EditFrame(ctx, cur, db.Workspace) { AllowSingleRowDaoNullInIndexAutoNumberBurn = true };
                Assert.True(frame.AddNew().Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.False(upd.Succeeded);
                Assert.Equal(MutationOpen.CounterWrite, upd.Open);
                stmt.Abort();
            }

            Assert.Equal(seededClosed, db.Image.Snapshot());
        }

        // 3. Outside BeginStatement (DAO Recordset AddNew -> Update 3058 on non-empty regular AutoNumber table):
        // stays refused by name (MutationOpen.CounterWrite) and writes 0 additional bytes on Update().
        using (var db = new RawIsamHarness((byte[])seededClosed.Clone()))
        {
            TableDefinition dx6 = db.OpenTable("DX6");
            using MutationSemantics sem = MutationSemantics.Compile("DX6", dx6, null, new NoRules(), D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(db.Cache, D, dx6, db.PageCount), 1033, false, new TableFootprints(db.Cache, D, dx6, db.PageCount));
            using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, dx6, db.PageCount, 0, out _)!;
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            byte[] afterAddNew = db.Image.Snapshot();
            UpdateOutcome upd = frame.Update();
            Assert.False(upd.Succeeded);
            Assert.Equal(MutationOpen.CounterWrite, upd.Open);
            Assert.Equal(afterAddNew, db.Image.Snapshot());
        }
    }

    private static void InsertTag(RawIsamHarness db, TableDefinition table, TableEditContext ctx, string tag, bool inStatement)
    {
        StatementScope? stmt = inStatement ? db.Workspace.BeginStatement(isInsertSelect: false) : null;
        try
        {
            using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, table, db.PageCount, 0, out _)!;
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            ColumnDescriptor tagCol = table.Columns.Single(c => c.Name == "Tag");
            Assert.True(frame.AssignNative(tagCol, new NativeValue(NativeKind.Text) { Text = tag }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, $"{upd.Error} {upd.Open} {upd.Detail}");
            if (stmt is { } s)
            {
                Assert.True(s.Complete().Succeeded);
            }
        }
        finally
        {
            stmt?.Dispose();
        }
    }

    private static byte[] ReadHandleBytes(string folder, string question, string handleName)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        return Convert.FromHexString(ev.Bytes!);
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string expression, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }

    private sealed class RawIsamHarness : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _image;
        private readonly PageCache _cache;
        private readonly CatalogSnapshot _catalog;
        private ulong _pageCount;

        public RawIsamHarness(byte[] bytes)
        {
            _image = new MemoryDatabaseFile(bytes, D.PageSize);
            _pageCount = _image.PageCount;
            _cache = new PageCache(_image, _image.Incarnation, D.PageSize, 256);
            _catalog = CatalogBootstrap.Open(_cache, D, _pageCount, out CatalogFailure? fail, readProperties: true)!;
            Assert.Null(fail);
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this };
        }

        public MemoryDatabaseFile Image => _image;
        public PageCache Cache => _cache;
        public CatalogSnapshot Catalog => _catalog;
        public ulong PageCount => _pageCount;
        public TransactionCoordinator Workspace { get; }

        public TableDefinition OpenTable(string name)
        {
            CatalogEntry entry = _catalog.LocalTables(D).Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            return TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)entry.Id, p => _cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
                (uint)entry.Id, D, out _)!;
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return _image;
        }

        public void Published(PageCache cache, IReadOnlyCollection<ulong> pages, ulong newPageCount) => _pageCount = newPageCount;

        public void Dispose()
        {
            Workspace.Dispose();
            _image.Dispose();
        }

        private static byte[] CopyPin(PagePin pin)
        {
            using (pin)
            {
                return pin.Bytes.ToArray();
            }
        }
    }
}
