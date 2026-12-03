using System.Buffers.Binary;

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

namespace CalcDb.Isam.Tests.Edit;

/// <summary>
/// ISAM and catalog replay tests for <c>evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb</c>
/// (<c>r-q63-ready-gate.edit-publication-remaining-accdb-mdb.c7b9842800.a1.json</c>):
/// <list type="bullet">
/// <item>Parts A &amp; B: <c>!InStatement</c> depth-0 <c>AddNew</c>/<c>Update</c> past the 32-page DDL extent
/// (ACCDB <c>72 -> 78</c> pages, MDB <c>49 -> 55</c> pages, releasing unused reserved tail at <c>Close</c>).</item>
/// <item>Parts C &amp; D: leading <c>'='</c> <c>DefaultValue</c> expression normalization (<c>=UCase('hi')</c>),
/// <see cref="PopulationCursor"/> <c>AddNew</c>/<c>Update</c> inside nested <c>BeginTrans</c> (<c>Depth == 2</c>),
/// depth-1 non-AutoNumber <c>Rollback</c> deferring reached <c>TableDef</c> counts to <c>Close</c> (+2 commit counter),
/// and MDB depth-2 rollback + depth-1 <c>CommitTrans</c> extra close commit (+2 commit counter).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave45R63EditPublicationTests
{
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdb = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong Stamp = 0x40E6A2B93C4A6224UL;

    private static ExpressionRuleBinder MakeBinder() => new(new ExpressionContext(
        7177,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query));

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private sealed class Session : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages => Math.Max(File.PageCount, Cache.KnownExtentPages);

        public Session(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Cache.NoteExtent(File.PageCount);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return ReferenceEquals(cache, Cache) ? File : null;
        }

        public SchemaWriter Writer()
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, new TextSortOrder(1033, 0, 0));
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name, IMutationRuleBinder binder)
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out _)!;
            TableDefinition raw = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            TableDefinition bound = ScalarCodecs.BindCalculatedResults(raw, props, D.Payload);
            MutationSemantics sem = MutationSemantics.Compile(name, bound, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, bound, Pages);
            var probe = new StoredUniqueProbe(Cache, D, bound, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (bound, ctx, sem);
        }

        public void CloseCommit()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                (MutationOpen open, string? detail) = Workspace.PublishCloseCommit(Cache);
                Assert.Equal(MutationOpen.None, open);
                Assert.Null(detail);
            }
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static void CreateExtentTables(Session session)
    {
        for (int i = 1; i <= 9; i++)
        {
            string tbl = $"D0{i}";
            SchemaOutcome o = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    tbl,
                    [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    [new NewIndex($"PK_{tbl}", ["ID"], PrimaryKey: true)]),
                Stamp,
                Stamp);
            Assert.True(o.Succeeded, $"{tbl}: {o.Refused} {o.Accepted}");
        }

        SchemaOutcome big = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "DBig",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("Pad1", NewFieldType.Text, Size: 255),
                    new NewField("Pad2", NewFieldType.Text, Size: 255),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PK_DBig", ["ID"], PrimaryKey: true)]),
            Stamp,
            Stamp);
        Assert.True(big.Succeeded, $"DBig: {big.Refused} {big.Accepted}");
    }

    private static void InsertEighteenBigRowsOutsideStatement(Session session)
    {
        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("DBig", MakeBinder());
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            Assert.NotNull(cursor);
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                ColumnDescriptor pad1 = table.Columns.Single(c => c.Name == "Pad1");
                ColumnDescriptor pad2 = table.Columns.Single(c => c.Name == "Pad2");
                string padA = new('a', 249);
                string padB = new('b', 249);
                for (int i = 1; i <= 18; i++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(pad1, Bstr($"p1_{i:D2}_{padA}", cleanup)).Succeeded);
                    Assert.True(frame.Assign(pad2, Bstr($"p2_{i:D2}_{padB}", cleanup)).Succeeded);
                    UpdateOutcome up = frame.Update();
                    Assert.True(up.Succeeded, $"row {i}: {up.Error?.Describe()} {up.Open} {up.Detail}");
                }
            }
            finally
            {
                foreach (OwnedVariant v in cleanup)
                {
                    v.Dispose();
                }
            }
        }
    }

    [Theory]
    [InlineData(EmptyAccdb, 72UL, 78UL)]
    [InlineData(EmptyMdb, 49UL, 55UL)]
    public void Non_statement_addnew_18_rows_crosses_32page_ddl_extent_and_closes_cleanly(
        string emptyHash,
        ulong expectedAfterDdlPages,
        ulong expectedAfterClosePages)
    {
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb (c7b9842800.a1.json Parts A & B)
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(emptyHash);
        using var session = new Session(empty);
        CreateExtentTables(session);
        Assert.Equal(expectedAfterDdlPages, session.File.PageCount);

        InsertEighteenBigRowsOutsideStatement(session);
        Assert.Equal(expectedAfterClosePages, session.File.PageCount);
        Assert.True(session.Workspace.NeedsCloseCommit(session.Cache));

        session.CloseCommit();
        Assert.False(session.Workspace.NeedsCloseCommit(session.Cache));
        Assert.Equal(expectedAfterClosePages, session.File.PageCount);
    }

    [Fact]
    public void DefaultValue_strips_leading_equals_sign_for_UCase_expression()
    {
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb (c7b9842800.a1.json calls #257, #285)
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new Session(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TDef",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("DConst", NewFieldType.Long),
                    new NewField("DExpr", NewFieldType.Text, Size: 30),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PK_TDef", ["ID"], PrimaryKey: true)]),
            Stamp,
            Stamp);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        Assert.True(session.Writer().SetFieldMetadata(session.Workspace, "TDef", "DConst", FieldMetadataProperty.DefaultValue, defaultValue: "42", dateUpdateBits: Stamp).Succeeded);
        Assert.True(session.Writer().SetFieldMetadata(session.Workspace, "TDef", "DExpr", FieldMetadataProperty.DefaultValue, defaultValue: "=UCase('hi')", dateUpdateBits: Stamp).Succeeded);

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("TDef", binder);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            Assert.Null(sem.Columns.Single(c => c.Column.Name == "DExpr").DefaultNotAdmitted);
            Assert.NotNull(sem.Columns.Single(c => c.Column.Name == "DExpr").Default);
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.Equal(42, frame.Read(table.Columns.Single(c => c.Name == "DConst")).Value!.Integer);
            Assert.Equal("HI", frame.Read(table.Columns.Single(c => c.Name == "DExpr")).Value!.Text);
            Assert.True(frame.Assign(table.Columns.Single(c => c.Name == "ID"), I4(1)).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }
        session.CloseCommit();
    }

    [Fact]
    public void PartC_nested_dynaset_addnew_and_depth1_rollback_match_oracle_tabledef_counts_at_close()
    {
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb (c7b9842800.a1.json Part C calls #278-#368)
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new Session(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TDef",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("DConst", NewFieldType.Long),
                    new NewField("DExpr", NewFieldType.Text, Size: 30),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PK_TDef", ["ID"], PrimaryKey: true)]),
            Stamp,
            Stamp);
        Assert.True(created.Succeeded);
        Assert.True(session.Writer().SetFieldMetadata(session.Workspace, "TDef", "DConst", FieldMetadataProperty.DefaultValue, defaultValue: "42", dateUpdateBits: Stamp).Succeeded);
        Assert.True(session.Writer().SetFieldMetadata(session.Workspace, "TDef", "DExpr", FieldMetadataProperty.DefaultValue, defaultValue: "=UCase('hi')", dateUpdateBits: Stamp).Succeeded);

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("TDef", binder);
        ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor dConstCol = table.Columns.Single(c => c.Name == "DConst");
        using (sem)
        {
            PopulationCursor? rc0 = PopulationCursor.Open(
                new PageSource(session.Cache, session.Workspace),
                D,
                table,
                session.Pages,
                forwardOnly: false,
                out _,
                KeysetBookmark.FirstBase);
            Assert.NotNull(rc0);
            using (rc0!)
            {
                var rcFrame = new EditFrame(ctx, rc0, session.Workspace) { DeferInsertTableDefCounts = true };

                // Depth 0: rc0.AddNew(1)/Update (deferred TDef +1), then SQL INSERT(2)
                Assert.True(rcFrame.AddNew().Succeeded);
                Assert.True(rcFrame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(rcFrame.Update().Succeeded);

                using (StatementScope stmt = session.Workspace.BeginStatement())
                {
                    var sqlFrame = new EditFrame(ctx, rc0, session.Workspace) { ConflictSource = MutationErrorSource.Database };
                    Assert.True(sqlFrame.AddNew().Succeeded);
                    Assert.True(sqlFrame.Assign(idCol, I4(2)).Succeeded);
                    Assert.True(sqlFrame.Update().Succeeded);
                    Assert.True(stmt.Complete().Succeeded);
                }

                // Depth 1: AddNew(3), Edit(1 -> 99), Delete(3)
                Assert.Null(session.Workspace.BeginTrans());
                Assert.True(rcFrame.AddNew().Succeeded);
                Assert.True(rcFrame.Assign(idCol, I4(3)).Succeeded);
                Assert.True(rcFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, rc0.MoveFirst());
                Assert.True(rcFrame.Edit().Succeeded);
                Assert.True(rcFrame.Assign(dConstCol, I4(99)).Succeeded);
                Assert.True(rcFrame.Update().Succeeded);

                Assert.Equal(MoveOutcome.Moved, rc0.MoveLast()); // row ID=3
                Assert.Equal(3, rc0.Read(idCol).Value!.Integer);
                Assert.True(rcFrame.Delete().Succeeded);

                // Depth 2: rc0.AddNew(4)/Update + SQL INSERT(5), then Rollback() (Depth 2 -> 1)
                Assert.Null(session.Workspace.BeginTrans());
                Assert.True(rcFrame.AddNew().Succeeded);
                Assert.True(rcFrame.Assign(idCol, I4(4)).Succeeded);
                Assert.True(rcFrame.Update().Succeeded);

                using (StatementScope stmt2 = session.Workspace.BeginStatement())
                {
                    var sql2 = new EditFrame(ctx, rc0, session.Workspace) { ConflictSource = MutationErrorSource.Database };
                    Assert.True(sql2.AddNew().Succeeded);
                    Assert.True(sql2.Assign(idCol, I4(5)).Succeeded);
                    Assert.True(sql2.Assign(dConstCol, I4(555)).Succeeded);
                    Assert.True(sql2.Update().Succeeded);
                    Assert.True(stmt2.Complete().Succeeded);
                }
                Assert.True(session.Workspace.Rollback().Succeeded);

                // Depth 1 CommitTrans -> RowCount = 4, Unique = 5 (matching after-c-txn1-commit page 42!)
                Assert.True(session.Workspace.CommitTrans().Succeeded);
                byte[] afterCommit = session.File.Snapshot();
                Assert.Equal(4u, D.TableDef.RowCount.Read(afterCommit.AsSpan((int)table.FirstPage * D.PageSize, D.PageSize)));
                byte commitCounterAfterCommit = afterCommit[D.Header.CommitCounter.Offset];

                // Depth 1: SQL INSERT(6) + rc0.AddNew(7)/Update, then Rollback -> 0 bytes changed live!
                Assert.Null(session.Workspace.BeginTrans());
                using (StatementScope stmt3 = session.Workspace.BeginStatement())
                {
                    var sql3 = new EditFrame(ctx, rc0, session.Workspace) { ConflictSource = MutationErrorSource.Database };
                    Assert.True(sql3.AddNew().Succeeded);
                    Assert.True(sql3.Assign(idCol, I4(6)).Succeeded);
                    Assert.True(sql3.Assign(dConstCol, I4(666)).Succeeded);
                    Assert.True(sql3.Update().Succeeded);
                    Assert.True(stmt3.Complete().Succeeded);
                }
                Assert.True(rcFrame.AddNew().Succeeded);
                Assert.True(rcFrame.Assign(idCol, I4(7)).Succeeded);
                Assert.True(rcFrame.Update().Succeeded);
                Assert.True(session.Workspace.Rollback().Succeeded);

                byte[] afterTxn1Rb = session.File.Snapshot();
                Assert.Equal(afterCommit, afterTxn1Rb);

                // Close writes p42 reached counts (RowCount = 6, Unique = 7) and releases unused reserved bits -> +2 on p0!
                session.CloseCommit();
                byte[] afterClose = session.File.Snapshot();
                Assert.Equal(commitCounterAfterCommit + 2, afterClose[D.Header.CommitCounter.Offset]);
                Assert.Equal(6u, D.TableDef.RowCount.Read(afterClose.AsSpan((int)table.FirstPage * D.PageSize, D.PageSize)));
                uint uniqueAfterClose = BinaryPrimitives.ReadUInt32LittleEndian(
                    afterClose.AsSpan((int)table.FirstPage * D.PageSize + 67, 4));
                Assert.Equal(7u, uniqueAfterClose);
            }
        }
    }

    [Fact]
    public void PartD_mdb_depth2_rollback_and_depth1_commit_adds_extra_close_commit_with_extent_release()
    {
        // evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb (c7b9842800.a1.json Part D after-d-close: p0 +2)
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyMdb);
        using var session = new Session(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TDef",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("DConst", NewFieldType.Long),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PK_TDef", ["ID"], PrimaryKey: true)]),
            Stamp,
            Stamp);
        Assert.True(created.Succeeded);

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("TDef", binder);
        ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor dConstCol = table.Columns.Single(c => c.Name == "DConst");
        using (sem)
        {
            PopulationCursor? rd0 = PopulationCursor.Open(
                new PageSource(session.Cache, session.Workspace),
                D,
                table,
                session.Pages,
                forwardOnly: false,
                out _,
                KeysetBookmark.FirstBase);
            Assert.NotNull(rd0);
            using (rd0!)
            {
                var rdFrame = new EditFrame(ctx, rd0, session.Workspace) { DeferInsertTableDefCounts = true };

                Assert.True(rdFrame.AddNew().Succeeded);
                Assert.True(rdFrame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(rdFrame.Update().Succeeded);

                Assert.Null(session.Workspace.BeginTrans());
                Assert.True(rdFrame.AddNew().Succeeded);
                Assert.True(rdFrame.Assign(idCol, I4(2)).Succeeded);
                Assert.True(rdFrame.Update().Succeeded);

                Assert.Null(session.Workspace.BeginTrans());
                using (StatementScope stmt = session.Workspace.BeginStatement())
                {
                    var sql = new EditFrame(ctx, rd0, session.Workspace) { ConflictSource = MutationErrorSource.Database };
                    Assert.True(sql.AddNew().Succeeded);
                    Assert.True(sql.Assign(idCol, I4(3)).Succeeded);
                    Assert.True(sql.Assign(dConstCol, I4(333)).Succeeded);
                    Assert.True(sql.Update().Succeeded);
                    Assert.True(stmt.Complete().Succeeded);
                }
                Assert.True(session.Workspace.Rollback().Succeeded);
                Assert.True(session.Workspace.CommitTrans().Succeeded);

                byte[] afterCommit = session.File.Snapshot();
                byte commitCounterAfterCommit = afterCommit[D.Header.CommitCounter.Offset];

                // Close both frees unused page-1 extent bits AND writes the RolledBackNonAutoCloseCommits extra commit (+2 total).
                session.CloseCommit();
                byte[] afterClose = session.File.Snapshot();
                Assert.Equal(commitCounterAfterCommit + 2, afterClose[D.Header.CommitCounter.Offset]);
            }
        }
    }

    [Fact]
    public void Depth1_non_auto_rollback_without_pending_close_commit_leaves_close_clean()
    {
        // Regression guard for evidence/r-q-cursor-dao/index-distinctcount-dml and
        // evidence/r-def-cursor-dao/addnew-landing-by-index-and-type: opening an existing DB (no pending
        // close commit) and rolling back a depth-1 non-AutoNumber insert must not schedule a close commit.
        byte[] startBytes;
        using (var setup = new Session(ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb)))
        {
            SchemaOutcome created = setup.Writer().CreateTable(
                setup.Workspace,
                new CreateTableRequest(
                    "T",
                    [new NewField("ID", NewFieldType.Long), new NewField("V", NewFieldType.Long)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                Stamp,
                Stamp);
            Assert.True(created.Succeeded);
            setup.CloseCommit();
            startBytes = setup.File.Snapshot();
        }

        using var session = new Session(startBytes);
        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("T", MakeBinder());
        ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor vCol = table.Columns.Single(c => c.Name == "V");
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            Assert.NotNull(cursor);
            Assert.False(session.Workspace.NeedsCloseCommit(session.Cache));
            Assert.Null(session.Workspace.BeginTrans());
            using (StatementScope stmt = session.Workspace.BeginStatement())
            {
                var sql = new EditFrame(ctx, cursor!, session.Workspace) { ConflictSource = MutationErrorSource.Database };
                Assert.True(sql.AddNew().Succeeded);
                Assert.True(sql.Assign(idCol, I4(1)).Succeeded);
                Assert.True(sql.Assign(vCol, I4(10)).Succeeded);
                Assert.True(sql.Update().Succeeded);
                Assert.True(stmt.Complete().Succeeded);
            }
            Assert.True(session.Workspace.Rollback().Succeeded);
        }

        Assert.False(session.Workspace.NeedsCloseCommit(session.Cache));
        session.CloseCommit();
        Assert.Equal(startBytes, session.File.Snapshot());
    }
}
