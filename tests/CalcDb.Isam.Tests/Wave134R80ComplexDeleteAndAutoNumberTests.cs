using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 134 Track 1 ISAM tests:
/// <list type="bullet">
/// <item><c>BUG-CRB-038</c>, <c>R-COMPLEX-1</c>, <c>R-SQL-2</c>: cascading single-row complex deletion in
/// <see cref="EditFrame.Delete"/> &amp; <see cref="SameWidthWriter"/> replaying
/// <c>evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb</c> (<c>c83dc94e25.a1</c>): parent row,
/// <c>f_*_Tags</c>, <c>f_*_Docs</c>, attachment LVAL page <c>0x01 -&gt; 0x09</c> + Close page-1 release,
/// unchanged <c>TDEF+20</c>/<c>TDEF+28</c>, and preserved negative guards.</item>
/// <item>CP37 <c>r-q66-ready-gate/create-props-rich-and-parameter-values-accdb</c> (<c>412ece7940.a1</c>):
/// single-row autocommit ACCDB SQL INSERT failing <c>3314</c> (<c>Required</c>) on a non-CHECK AutoNumber table
/// advances <c>TDEF+20</c> (<c>AutoNumber</c>) without incrementing <c>RowCount</c>.</item>
/// </list>
/// </summary>
public sealed class Wave134R80ComplexDeleteAndAutoNumberTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void ComplexRowDelete_replays_c83dc94e25_sql_and_dao_deletes_cascading_backing_rows_and_retiring_LVAL_page()
    {
        // evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb (c83dc94e25.a1):
        //   reads[0] = before-delete   (T=3 rows, f_*_Tags=5 rows, f_*_Docs=2 rows, LVAL p60=0x01 with 2 slots)
        //   reads[1] = after-sql-delete (DELETE FROM T WHERE Name='r2' -> T=2, Tags=3, Docs=1, LVAL p60=0x01)
        //   reads[2] = after-dao-delete (rd.Delete() on r1 + Close -> T=1, Tags=1, Docs=0, LVAL p60=0x09, p1 frees 60)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "complex-row-sql-delete-pages-accdb",
            "r-q80-ready-gate.complex-row-sql-delete-pages-accdb.c83dc94e25.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 3, $"Expected at least 3 kept snapshots (before-delete, after-sql-delete, after-dao-delete), got {reads.Length}.");

        byte[] beforeDelete = Convert.FromHexString(reads[0].Bytes!);
        byte[] aceAfterSql = Convert.FromHexString(reads[1].Bytes!);
        byte[] aceAfterDao = Convert.FromHexString(reads[2].Bytes!);

        using var session = new MemorySession(beforeDelete);
        CatalogSnapshot cat = session.OpenCatalog();
        CatalogEntry tEntry = cat.Entries.Single(e => e.ParentId == cat.TablesContainer && e.Name == "T");
        CatalogEntry tagsEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.EndsWith("_Tags", StringComparison.Ordinal));
        CatalogEntry docsEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.EndsWith("_Docs", StringComparison.Ordinal));
        uint tPage = (uint)tEntry.Id;
        uint tagsPage = (uint)tagsEntry.Id;
        uint docsPage = (uint)docsEntry.Id;
        Assert.Equal(42u, tPage);
        Assert.Equal(45u, tagsPage);
        Assert.Equal(52u, docsPage);

        // Verify initial state matches ACE before-delete.
        Assert.Equal((3u, 3u, 3u), ReadCounts(beforeDelete, tPage));
        Assert.Equal((5u, 5u, 0u), ReadCounts(beforeDelete, tagsPage));
        Assert.Equal((2u, 2u, 0u), ReadCounts(beforeDelete, docsPage));
        Assert.Equal((byte)0x01, beforeDelete[60 * D.PageSize]);

        // Step 1: Filtered SQL DELETE FROM T WHERE Name = 'r2' (inside BeginStatement).
        (TableDefinition tDef1, TableEditContext tCtx1, MutationSemantics tSem1) = session.OpenTable("T");
        using (tSem1)
        {
            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, tDef1, session.Pages, 0, out _)!;
            Assert.True(FindRowByName(cur, tDef1, "r2"));
            using var frame = new EditFrame(tCtx1, cur, session.Workspace) { ConflictSource = MutationErrorSource.Database };
            using (StatementScope stmt = session.Workspace.BeginStatement())
            {
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
                ResolutionOutcome pub = stmt.Complete();
                Assert.True(pub.Succeeded, pub.Detail ?? pub.Error?.ToString());
            }
        }
        session.Close();

        byte[] ourAfterSql = session.Snapshot();
        Assert.Empty(Inspector.Inspect(ourAfterSql, D).Problems);
        Assert.Equal(ReadCounts(aceAfterSql, tPage), ReadCounts(ourAfterSql, tPage));
        Assert.Equal((2u, 3u, 3u), ReadCounts(ourAfterSql, tPage));
        Assert.Equal(ReadCounts(aceAfterSql, tagsPage), ReadCounts(ourAfterSql, tagsPage));
        Assert.Equal((3u, 5u, 0u), ReadCounts(ourAfterSql, tagsPage));
        Assert.Equal(ReadCounts(aceAfterSql, docsPage), ReadCounts(ourAfterSql, docsPage));
        Assert.Equal((1u, 2u, 0u), ReadCounts(ourAfterSql, docsPage));
        Assert.Equal(["r1", "r3"], ReadTextColumn(ourAfterSql, tPage, "Name"));
        Assert.Equal(["t1a", "t1b", "t3a"], ReadTextColumn(ourAfterSql, tagsPage, "Value"));
        Assert.Equal(["doc1.txt"], ReadTextColumn(ourAfterSql, docsPage, "FileName"));
        Assert.Equal((byte)0x01, ourAfterSql[60 * D.PageSize]); // LVAL page 60 still holds doc1.txt.

        // Step 2: DAO Dynaset rd.Delete() on Name = 'r1' (outside statement, PopulationCursor) + Close.
        (TableDefinition tDef2, TableEditContext tCtx2, MutationSemantics tSem2) = session.OpenTable("T");
        using (tSem2)
        {
            using PopulationCursor dynCur = PopulationCursor.Open(
                new PageSource(session.Cache, session.Workspace),
                D,
                tDef2,
                session.Pages,
                forwardOnly: false,
                out TraversalFailure? dynFail)!;
            Assert.Null(dynFail);
            Assert.True(FindRowByName(dynCur, tDef2, "r1"));
            using (var frame = new EditFrame(tCtx2, dynCur, session.Workspace))
            {
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
            }
        }
        session.Close();

        byte[] ourAfterDao = session.Snapshot();
        Assert.Empty(Inspector.Inspect(ourAfterDao, D).Problems);
        Assert.Equal(ReadCounts(aceAfterDao, tPage), ReadCounts(ourAfterDao, tPage));
        Assert.Equal((1u, 3u, 3u), ReadCounts(ourAfterDao, tPage));
        Assert.Equal(ReadCounts(aceAfterDao, tagsPage), ReadCounts(ourAfterDao, tagsPage));
        Assert.Equal((1u, 5u, 0u), ReadCounts(ourAfterDao, tagsPage));
        Assert.Equal(ReadCounts(aceAfterDao, docsPage), ReadCounts(ourAfterDao, docsPage));
        Assert.Equal((0u, 2u, 0u), ReadCounts(ourAfterDao, docsPage));
        Assert.Equal(["r3"], ReadTextColumn(ourAfterDao, tPage, "Name"));
        Assert.Equal(["t3a"], ReadTextColumn(ourAfterDao, tagsPage, "Value"));
        Assert.Empty(ReadTextColumn(ourAfterDao, docsPage, "FileName"));

        // LVAL page 60 transitioned 0x01 -> 0x09 (emptied) matching ACE after-dao-delete, and page 1 freed bit 60 at Close!
        Assert.Equal((byte)0x09, aceAfterDao[60 * D.PageSize]);
        Assert.Equal((byte)0x09, ourAfterDao[60 * D.PageSize]);
        Assert.Equal(aceAfterDao[(60 * D.PageSize)..(60 * D.PageSize + 16)], ourAfterDao[(60 * D.PageSize)..(60 * D.PageSize + 16)]);
        // Page 53 (f_*_Docs UsageMap) cleared page 60 from both OwnedMap and FreeMap.
        Assert.Equal(aceAfterDao[(53 * D.PageSize)..(54 * D.PageSize)], ourAfterDao[(53 * D.PageSize)..(54 * D.PageSize)]);
        // Page 1 global UsageMap freed page 60 (offset 0xFC7 bit 4: 0x80 -> 0x90).
        Assert.Equal((byte)0x90, aceAfterDao[(1 * D.PageSize) + 0xFC7]);
        Assert.Equal((byte)0x90, ourAfterDao[(1 * D.PageSize) + 0xFC7]);
        // f_*_Docs data page 61 stays 0x01 empty (no lower FreeMap page).
        Assert.Equal((byte)0x01, ourAfterDao[61 * D.PageSize]);

        // Step 3: Deleting r3 (Tags = ['t3a'], Docs = NULL) deletes cleanly and leaves AutoNumber=3, ComplexAutoNumber=3.
        (TableDefinition tDef3, TableEditContext tCtx3, MutationSemantics tSem3) = session.OpenTable("T");
        using (tSem3)
        {
            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, tDef3, session.Pages, 0, out _)!;
            Assert.True(FindRowByName(cur, tDef3, "r3"));
            using var frame = new EditFrame(tCtx3, cur, session.Workspace) { ConflictSource = MutationErrorSource.Database };
            using (StatementScope stmt = session.Workspace.BeginStatement())
            {
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
                Assert.True(stmt.Complete().Succeeded);
            }
        }
        session.Close();

        byte[] ourAfterAll = session.Snapshot();
        Assert.Empty(Inspector.Inspect(ourAfterAll, D).Problems);
        Assert.Equal((0u, 3u, 3u), ReadCounts(ourAfterAll, tPage));
        Assert.Equal((0u, 5u, 0u), ReadCounts(ourAfterAll, tagsPage));
        Assert.Equal((0u, 2u, 0u), ReadCounts(ourAfterAll, docsPage));
    }

    [Fact]
    public void ComplexRowDelete_keeps_DeleteEveryRow_and_direct_CompileDelete_guards_intact()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "complex-row-sql-delete-pages-accdb",
            "r-q80-ready-gate.complex-row-sql-delete-pages-accdb.c83dc94e25.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] beforeDelete = Convert.FromHexString(record.Capture!.Events.OfType<HandleEvent>().First(static e => e.Op == "read" && e.Bytes is { Length: > 0 }).Bytes!);

        using var session = new MemorySession(beforeDelete);
        (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = session.OpenTable("T");
        using (tSem)
        {
            byte[] snapBefore = session.Snapshot();
            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, tDef, session.Pages, 0, out _)!;
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            RowId firstRow = cur.CurrentRow!.Value;
            using var frame = new EditFrame(tCtx, cur, session.Workspace);

            // Unfiltered DeleteEveryRow stays refused by name (d1d4396056.a1 shows unfiltered DELETE does not cascade).
            UpdateOutcome delAll = frame.DeleteEveryRow(out int deletedRows);
            Assert.False(delAll.Succeeded);
            Assert.Equal(0, deletedRows);
            Assert.Equal(MutationOpen.ColumnType, delAll.Open);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", delAll.Detail, StringComparison.Ordinal);

            // Table-type recordset (TableCursor) Delete inside BeginTrans stays refused (autocommit TableCursor Delete is
            // now admitted per evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 call 370).
            Assert.Null(session.Workspace.BeginTrans());
            try
            {
                UpdateOutcome tableCurDel = frame.Delete();
                Assert.False(tableCurDel.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, tableCurDel.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", tableCurDel.Detail, StringComparison.Ordinal);
            }
            finally
            {
                session.Workspace.Rollback();
            }

            // Delete inside BeginTrans (Depth > 0) stays refused (Gate 4 Finding #2).
            Assert.Null(session.Workspace.BeginTrans());
            try
            {
                using StatementScope stmtInTxn = session.Workspace.BeginStatement();
                UpdateOutcome txnDel = frame.Delete();
                Assert.False(txnDel.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, txnDel.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", txnDel.Detail, StringComparison.Ordinal);
                stmtInTxn.Abort();
            }
            finally
            {
                session.Workspace.Rollback();
            }

            // Complex table participating in a wired relationship (even with 0 cascades) stays refused (Gate 4 Finding #2).
            var relCtx = new TableEditContext(tSem, tCtx.Probe, tCtx.Lcid, hasRelationships: true, footprints: tCtx.Footprints, relationships: new AdmitAllRelationshipProbe());
            using (var relFrame = new EditFrame(relCtx, cur, session.Workspace))
            {
                using StatementScope relStmt = session.Workspace.BeginStatement();
                UpdateOutcome relDel = relFrame.Delete();
                Assert.False(relDel.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, relDel.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", relDel.Detail, StringComparison.Ordinal);
                relStmt.Abort();
            }

            // Direct RowWriter.CompileDelete without allowComplexParentDelete stays refused (defense-in-depth).
            CompiledChange directDel = tCtx.Writer!.CompileDelete(tSem, firstRow);
            Assert.Null(directDel.Change);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", directDel.NotWritten, StringComparison.Ordinal);
            Assert.Equal(snapBefore, session.Snapshot());
        }
    }

    [Fact]
    public void SingleRow_INSERT_3314_Required_on_nonCheck_ACCDB_AutoNumber_table_advances_TDEF_AutoNumber_matching_r_q66()
    {
        // evidence/r-q66-ready-gate/create-props-rich-and-parameter-values-accdb (412ece7940.a1):
        // Typed (K COUNTER PK, TText, TMemo, TInt, TLong Required=True, TDouble) has 1 row (K=1, TDEF+20=1).
        // A single-row INSERT INTO Typed ... VALUES ('t2', 'm2', 1, NULL, 1.0) fails 3314 (Required) AND
        // advances Typed TDEF+20 (AutoNumber) from 1 -> 2 while keeping RowCount = 1 (q66-rich.accdb p42).
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q66-ready-gate",
            "create-props-rich-and-parameter-values-accdb",
            "r-q66-ready-gate.create-props-rich-and-parameter-values-accdb.412ece7940.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        HandleEvent richRead = record.Capture!.Events.OfType<HandleEvent>().Single(static e => e.Handle == "pgr2" && e.Op == "read" && e.Bytes is { Length: > 0 });
        byte[] aceRichClose = Convert.FromHexString(richRead.Bytes!);
        Assert.Equal((1u, 2u, 0u), ReadCounts(aceRichClose, 42u));

        // Build an equivalent ACCDB Typed table, insert row 1 (K=1, AutoNumber=1), then fail single-row statement insert with 3314.
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(image);
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Typed",
                [
                    new NewField("K", NewFieldType.Counter),
                    new NewField("TText", NewFieldType.Text, Size: 25),
                    new NewField("TLong", NewFieldType.Long, Required: true),
                ],
                SchemaRoute.Sql,
                [new NewIndex("PK_Typed", ["K"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = session.OpenTable("Typed");
        using (tSem)
        {
            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, tDef, session.Pages, 0, out _)!;
            using var frame = new EditFrame(tCtx, cur, session.Workspace) { ConflictSource = MutationErrorSource.Database };

            // Row 1 succeeds: RowCount=1, AutoNumber=1.
            using (StatementScope s1 = session.Workspace.BeginStatement())
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.AssignNative(tDef.FindColumn("TText")!, new NativeValue(NativeKind.Text) { Text = "t" }).Succeeded);
                Assert.True(frame.AssignNative(tDef.FindColumn("TLong")!, new NativeValue(NativeKind.Long) { Integer = 70000 }).Succeeded);
                UpdateOutcome u1 = frame.Update();
                Assert.True(u1.Succeeded, u1.Detail ?? u1.Error?.ToString());
                Assert.True(s1.Complete().Succeeded);
            }
            session.Close();
            Assert.Equal((1u, 1u, 0u), ReadCounts(session.Snapshot(), tDef.FirstPage));

            // Row 2 fails 3314 (TLong = NULL) inside single-row statement: RowCount stays 1, AutoNumber advances 1 -> 2!
            using (StatementScope s2 = session.Workspace.BeginStatement())
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.AssignNative(tDef.FindColumn("TText")!, new NativeValue(NativeKind.Text) { Text = "t2" }).Succeeded);
                Assert.True(frame.AssignNative(tDef.FindColumn("TLong")!, new NativeValue(NativeKind.Null)).Succeeded);
                UpdateOutcome u2 = frame.Update();
                Assert.False(u2.Succeeded);
                Assert.Equal(MutationError.Required, u2.Error?.Number);
                ResolutionOutcome pub2 = s2.Complete();
                Assert.True(pub2.Succeeded, pub2.Detail ?? pub2.Error?.ToString());
            }
            session.Close();

            byte[] after3314 = session.Snapshot();
            Assert.Empty(Inspector.Inspect(after3314, D).Problems);
            Assert.Equal((1u, 2u, 0u), ReadCounts(after3314, tDef.FirstPage));
            Assert.Equal(ReadCounts(aceRichClose, 42u), ReadCounts(after3314, tDef.FirstPage));
        }
    }

    private static bool FindRowByName(IRecordCursor cursor, TableDefinition def, string expectedName)
    {
        ColumnDescriptor nameCol = def.FindColumn("Name")!;
        for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            FieldResult r = cursor.Read(nameCol);
            if (r.Succeeded && r.Value.Kind == NativeKind.Text && string.Equals(r.Value.Text, expectedName, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string[] ReadTextColumn(byte[] image, uint tdefPage, string columnName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        TableDefinition def = DecodeTableDef(image, tdefPage);
        ColumnDescriptor col = def.FindColumn(columnName)!;
        List<string> values = [];
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, def, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult r = cur.Read(col);
            Assert.True(r.Succeeded);
            values.Add(r.Value.Text ?? "");
        }
        return [.. values];
    }

    private static (uint RowCount, uint AutoNumber, uint ComplexAutoNumber) ReadCounts(byte[] image, uint tdefPage)
    {
        TableDefinition td = DecodeTableDef(image, tdefPage);
        return (td.RowCount, td.AutoNumber, td.ComplexAutoNumber);
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(
            tdefPage,
            p => image.AsMemory((int)(p * D.PageSize), D.PageSize),
            D,
            16,
            out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition def = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail)!;
        Assert.True(def is not null, defFail);
        return def;
    }

    private sealed class AdmitAllRelationshipProbe : IRelationshipProbe
    {
        public bool HasEnforcedParentRelations => true;
        public string? CheckDeleteAttributes() => null;
        public RelationshipOutcome CheckUpdate(ReadOnlySpan<NativeValue> candidate, ReadOnlySpan<NativeValue> originals, bool isEdit, RowId? self, TransactionCoordinator workspace) => new(RelationshipVerdict.Admit);
        public RelationshipOutcome CheckDelete(ReadOnlySpan<NativeValue> originals, RowId self, TransactionCoordinator workspace) => new(RelationshipVerdict.Admit);
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public void SyncPages() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        public byte[] Snapshot() => File.Snapshot();

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public CatalogSnapshot OpenCatalog()
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.Null(fail);
            return cat;
        }

        public SchemaWriter Writer()
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            SyncPages();
            CatalogSnapshot cat = OpenCatalog();
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefinition raw = DecodeTableDef(File.Snapshot(), (uint)entry.Id);
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, raw, Pages);
            var probe = new StoredUniqueProbe(Cache, D, raw, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (raw, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(File.PageCount, Cache.KnownExtentPages);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
