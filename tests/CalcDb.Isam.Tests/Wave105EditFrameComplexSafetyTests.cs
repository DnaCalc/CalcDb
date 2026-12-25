using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

using CalcDb.Catalog;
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
/// Wave 105 Track 1 regression tests (<c>BUG-CRB-038</c>, <c>W-05/edit-frames</c>, <c>W-05/fk-cascades</c>,
/// <c>W-L3/association-core</c>, <c>W-L3/child-calculated-history</c>, <c>II-06</c>, <c>II-07 §16</c>, <c>II-08</c>,
/// <c>R-CAT-1</c>, <c>R-FMT-2</c>, <c>R-SQL-2</c>, <c>R-LINK-1</c>):
/// <list type="bullet">
///   <item>Item 1 (<c>BUG-CRB-038</c>): Complex / Attachment / AppendOnly row-delete orphan prevention across
///   <see cref="EditFrame.Delete"/>, <see cref="EditFrame.DeleteEveryRow"/>, <see cref="SameWidthWriter.CompileDelete"/>,
///   <see cref="SameWidthWriter.CompileRelease"/>, and <see cref="CatalogRelationshipContext"/> <c>ON DELETE CASCADE</c>.</item>
///   <item>Item 2 (<c>BUG-CRB-038</c>): <c>ON UPDATE CASCADE</c> onto a child table with calculated columns refused
///   before mutating the parent row.</item>
///   <item>Item 3 (<c>BUG-CRB-038</c>): Atomic <c>AppendOnly</c> version-history commit inside one
///   <see cref="TransactionCoordinator.AcceptBatch"/> with injectable deterministic clock (<c>nowDateBits</c>) and
///   zero split-commit / <c>EditMode</c> corruption / lock leak on companion failure.</item>
///   <item>Item 4 (<c>evidence/r-q-cat-txn-lock/cat-d-two-relations-shared-fk-columns</c> <c>9659b7f177.a1</c> #78):
///   shared-FK INSERT reporting <c>3201</c> for the first parent table while unrecorded multi-FK combinations stay
///   refused as <see cref="MutationOpen.CheckOrder"/>.</item>
///   <item>Item 5 (<c>evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c> <c>0509ce8de5.a1</c>):
///   <see cref="SchemaWriter.RefreshLink"/> <c>0x00200000</c> flag alignment and chained <c>MSysObjects.Lv</c> OLE
///   owned-map clear + page-1 Close release, followed by same-session <c>SetTableAttributes(0)</c>.</item>
/// </list>
/// </summary>
public sealed class Wave105EditFrameComplexSafetyTests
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

    private sealed class SimpleTarget(IPositionedFile file, bool exclusive = false) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }

        public bool IsExclusiveSession(PageCache cache) => exclusive;
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image, bool exclusive = false)
        {
            File = new MemoryDatabaseFile([.. image], PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, PageSize, 256);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = new SimpleTarget(File, exclusive),
                Scheduler = new ImmediateScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public ulong EffectivePages => PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), Workspace.OverlayOf(Cache));

        public CatalogSnapshot OpenCatalog(bool useOverlay = true)
        {
            PrivateOverlay? ov = useOverlay ? Workspace.OverlayOf(Cache) : null;
            ulong extent = PageAllocator.ExtentOf(Cache, Math.Max(Pages, File.PageCount), ov);
            return CatalogBootstrap.Open(Cache, D, extent, out CatalogFailure? fail, readProperties: true, overlay: ov)
                ?? throw new InvalidOperationException($"Catalog open failed: {fail}");
        }

        public SchemaWriter OpenWriter(bool passOverlay = true)
        {
            PrivateOverlay? ov = passOverlay ? Workspace.OverlayOf(Cache) : null;
            ulong extent = EffectivePages;
            return new SchemaWriter(Cache, D, OpenCatalog(useOverlay: passOverlay), extent, Sort, ov);
        }

        public void SyncPages()
        {
            if (Workspace.OverlayOf(Cache) is null)
            {
                Cache.NoteExtent(File.PageCount);
                Pages = File.PageCount;
            }
        }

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
            TableDefinition def = TableDefDecoder.Decode(seg, tdefPage, D, out string? fail)
                ?? throw new InvalidOperationException($"TableDef decode failed for {entry.Name}: {fail}");
            if (entry.Properties is { Length: > 0 } rawProps)
            {
                PropertyBlob? blob = PropertyBlob.Read(rawProps, out _);
                def = ScalarCodecs.BindCalculatedResults(def, blob, D.Payload);
            }
            return def;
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

    private static ExpressionRuleBinder MakeCalcBinder() =>
        new(new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
            ExpressionUse.Query));

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = v };

    private static string RepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir) ?? dir;
        }
        throw new DirectoryNotFoundException("Could not locate CalcDb.slnx above " + AppContext.BaseDirectory);
    }

    private static byte[] LoadKeptHandleBytes(string relativeRecordPath, string handle)
    {
        string full = Path.Combine(RepoRoot(), relativeRecordPath);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(full));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handle)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept handle '{handle}' not found in {relativeRecordPath}");
    }

    private static IReadOnlyList<int> ReadIntColumn(TestSession session, string tableName, string columnName)
    {
        CatalogSnapshot cat = session.OpenCatalog();
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition def = session.DecodeTable(entry);
        ColumnDescriptor col = def.Columns.Single(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
        var source = new PageSource(session.Cache, session.Workspace.OverlayOf(session.Cache));
        using TableCursor cur = TableCursor.Open(source, D, def, session.EffectivePages, 0, out _)!;
        List<int> results = [];
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult read = cur.Read(col);
            Assert.True(read.Succeeded);
            results.Add((int)read.Value.Integer);
        }
        return results;
    }

    // -------------------------------------------------------------------------
    // Item 1 (BUG-CRB-038): Complex / Attachment / AppendOnly row delete orphan prevention
    // -------------------------------------------------------------------------

    [Fact]
    public void Item1_ComplexAndAppendOnlyRowDelete_RefusedBeforeMutation_AndChildFlatDeleteStaysAdmitted()
    {
        // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (pg6):
        // table T has dbComplexText (Tags), dbAttachment (Att), and AppendOnly Memo (Notes / VersionHistory_*).
        string rec = Path.Combine(
            "evidence",
            "r-q63-ready-gate",
            "complex-fields-and-column-history-accdb",
            "r-q63-ready-gate.complex-fields-and-column-history-accdb.a1.json");
        byte[] pg6 = LoadKeptHandleBytes(rec, "pg6");

        using var s = new TestSession(pg6);
        CatalogSnapshot cat = s.OpenCatalog();
        CatalogEntry tEntry = cat.LocalTables(D).Single(e => e.Name == "T");
        TableDefinition tDef = s.DecodeTable(tEntry);
        PropertyBlob? tBlob = tEntry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;

        byte[] before = s.File.Snapshot();
        using MutationSemantics tSem = MutationSemantics.Compile("T", tDef, tBlob, NoRules.Instance, D.IndexDescriptor);
        var tCtx = new TableEditContext(tSem, new StoredUniqueProbe(s.Cache, D, tDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, tDef, s.Pages));
        using TableCursor tCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, tDef, s.Pages, 0, out _)!;
        Assert.Equal(MoveOutcome.Moved, tCur.MoveFirst());
        RowId firstRow = tCur.CurrentRow!.Value;
        using var tFrame = new EditFrame(tCtx, tCur, s.Workspace);

        // 1a. Transactional TableCursor EditFrame.Delete refuses cleanly before mutating disk or backing tables
        // (autocommit TableCursor Delete is now admitted per evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 call 370).
        Assert.Null(s.Workspace.BeginTrans());
        try
        {
            UpdateOutcome delOut = tFrame.Delete();
            Assert.False(delOut.Succeeded);
            Assert.Equal(MutationOpen.ColumnType, delOut.Open);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", delOut.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Assert.True(s.Workspace.Rollback().Succeeded);
        }
        Assert.Equal(before, s.File.Snapshot());

        // 1b. EditFrame.DeleteEveryRow refuses cleanly before mutating disk or backing tables.
        UpdateOutcome delAllOut = tFrame.DeleteEveryRow(out int deletedRows);
        Assert.False(delAllOut.Succeeded);
        Assert.Equal(0, deletedRows);
        Assert.Equal(MutationOpen.ColumnType, delAllOut.Open);
        Assert.Contains("NotModelled.Edit.ComplexRowDelete", delAllOut.Detail, StringComparison.Ordinal);
        Assert.Equal(before, s.File.Snapshot());

        // 1c. Direct RowWriter.CompileDelete and CompileRelease also refuse (defense-in-depth).
        CompiledChange directDel = tCtx.Writer!.CompileDelete(tSem, firstRow);
        Assert.Null(directDel.Change);
        Assert.Contains("NotModelled.Edit.ComplexRowDelete", directDel.NotWritten, StringComparison.Ordinal);

        CompiledChange directRel = tCtx.Writer.CompileRelease(tSem, out int relRows);
        Assert.Null(directRel.Change);
        Assert.Equal(0, relRows);
        Assert.Contains("NotModelled.Edit.ComplexRowDelete", directRel.NotWritten, StringComparison.Ordinal);
        Assert.Equal(before, s.File.Snapshot());

        // 1d. Flat backing table f_*_Tags has NO NativeTypes.Complex / AppendOnly columns: direct child row delete still works!
        CatalogEntry tagsFlat = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.EndsWith("_Tags", StringComparison.Ordinal));
        TableDefinition tagsDef = s.DecodeTable(tagsFlat);
        using MutationSemantics tagsSem = MutationSemantics.Compile(tagsFlat.Name, tagsDef, null, NoRules.Instance, D.IndexDescriptor);
        var tagsCtx = new TableEditContext(tagsSem, new StoredUniqueProbe(s.Cache, D, tagsDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, tagsDef, s.Pages));
        using TableCursor tagsCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, tagsDef, s.Pages, 0, out _)!;
        Assert.Equal(MoveOutcome.Moved, tagsCur.MoveFirst());
        using var tagsFrame = new EditFrame(tagsCtx, tagsCur, s.Workspace);
        UpdateOutcome childDel = tagsFrame.Delete();
        Assert.True(childDel.Succeeded, childDel.Detail ?? childDel.Error?.ToString());
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    [Fact]
    public void Item1_OnDeleteCascade_IntoChildWithComplexColumn_RefusesBeforeMutatingParent()
    {
        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("P", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("C", [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_C", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().AddField(
            s.Workspace,
            new AddFieldRequest("C", new NewField("Tags", NewFieldType.ComplexText, Size: 50), SchemaRoute.Dao),
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().AddForeignKey(
            s.Workspace,
            new AddForeignKeyRequest("C", new NewForeignKey("R_PC", ["PID"], "P", ["ID"], OnDeleteCascade: true), SchemaRoute.Dao),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();

        CatalogSnapshot cat = s.OpenCatalog();
        IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(s.Cache, D, cat, s.Pages, out _)!;
        Dictionary<string, TableEditContext> contexts = new(StringComparer.OrdinalIgnoreCase);
        CatalogRelationshipContext relCtx = new(s.Cache, D, rels, s.Pages, name => contexts.GetValueOrDefault(name));

        CatalogEntry pEntry = cat.LocalTables(D).Single(e => e.Name == "P");
        CatalogEntry cEntry = cat.LocalTables(D).Single(e => e.Name == "C");
        TableDefinition pDef = s.DecodeTable(pEntry);
        TableDefinition cDef = s.DecodeTable(cEntry);
        using MutationSemantics pSem = MutationSemantics.Compile("P", pDef, null, NoRules.Instance, D.IndexDescriptor);
        using MutationSemantics cSem = MutationSemantics.Compile("C", cDef, null, NoRules.Instance, D.IndexDescriptor);
        TableEditContext pCtx = new(pSem, new StoredUniqueProbe(s.Cache, D, pDef, s.Pages), 1033, true, new TableFootprints(s.Cache, D, pDef, s.Pages), relCtx.ForTable("P", pDef));
        TableEditContext cCtx = new(cSem, new StoredUniqueProbe(s.Cache, D, cDef, s.Pages), 1033, true, new TableFootprints(s.Cache, D, cDef, s.Pages), relCtx.ForTable("C", cDef));
        contexts["P"] = pCtx;
        contexts["C"] = cCtx;

        using TableCursor pCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, pDef, s.Pages, 0, out _)!;
        using var pFrame = new EditFrame(pCtx, pCur, s.Workspace);
        Assert.True(pFrame.AddNew().Succeeded);
        Assert.True(pFrame.Assign(pDef.Columns[0], I4(1)).Succeeded);
        Assert.True(pFrame.Update().Succeeded);
        s.SyncPages();

        using TableCursor cCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, cDef, s.Pages, 0, out _)!;
        using var cFrame = new EditFrame(cCtx, cCur, s.Workspace);
        Assert.True(cFrame.AddNew().Succeeded);
        Assert.True(cFrame.Assign(cDef.Columns[0], I4(10)).Succeeded);
        Assert.True(cFrame.Assign(cDef.Columns[1], I4(1)).Succeeded);
        Assert.True(cFrame.Update().Succeeded);
        s.SyncPages();

        byte[] beforeCascade = s.File.Snapshot();
        using (StatementScope stmt = s.Workspace.BeginStatement())
        using (TableCursor pDelCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, pDef, s.Pages, 0, out _)!)
        using (var pDelFrame = new EditFrame(pCtx, pDelCur, s.Workspace))
        {
            Assert.Equal(MoveOutcome.Moved, pDelCur.MoveFirst());
            UpdateOutcome cascadedDel = pDelFrame.Delete();
            Assert.False(cascadedDel.Succeeded);
            Assert.Equal(MutationOpen.Relationship, cascadedDel.Open);
            Assert.Contains("BUG-CRB-038", cascadedDel.Detail, StringComparison.Ordinal);
        }

        // Zero bytes mutated on disk; parent P(1) and child C(10, 1) remain intact.
        Assert.Equal(beforeCascade, s.File.Snapshot());
        Assert.Equal([1], ReadIntColumn(s, "P", "ID"));
        Assert.Equal([10], ReadIntColumn(s, "C", "ID"));
    }

    // -------------------------------------------------------------------------
    // Item 2 (BUG-CRB-038): ON UPDATE CASCADE onto child with Calculated columns
    // -------------------------------------------------------------------------

    [Fact]
    public void Item2_OnUpdateCascade_IntoChildWithCalculatedColumn_RefusesWithoutStaleWrite()
    {
        using var s = new TestSession(FreshAccdb());
        ExpressionRuleBinder calcBinder = MakeCalcBinder();

        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest("P", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        s.SyncPages();
        SchemaOutcome createC = s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "C",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("PID", NewFieldType.Long),
                    new NewField("CalcVal", NewFieldType.Long, Expression: "[PID] * 10"),
                ],
                SchemaRoute.Dao,
                [new NewIndex("PK_C", ["ID"], PrimaryKey: true)],
                RuleBinder: calcBinder),
            FixedDateBits,
            FixedDateBits);
        Assert.True(createC.Succeeded, createC.Refused?.NotWritten ?? createC.Accepted.Detail);
        s.SyncPages();
        SchemaOutcome addUpdFk = s.OpenWriter().AddForeignKey(
            s.Workspace,
            new AddForeignKeyRequest("C", new NewForeignKey("R_Upd", ["PID"], "P", ["ID"], OnUpdateCascade: true), SchemaRoute.Dao),
            FixedDateBits,
            FixedDateBits);
        Assert.True(addUpdFk.Succeeded, addUpdFk.Refused?.NotWritten ?? addUpdFk.Accepted.Detail);
        s.SyncPages();
        Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        byte[] schemaImage = s.File.Snapshot();

        using var dml = new TestSession(schemaImage);
        CatalogSnapshot cat = dml.OpenCatalog();
        IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(dml.Cache, D, cat, dml.Pages, out _)!;
        Dictionary<string, TableEditContext> contexts = new(StringComparer.OrdinalIgnoreCase);
        CatalogRelationshipContext relCtx = new(dml.Cache, D, rels, dml.Pages, name => contexts.GetValueOrDefault(name));

        CatalogEntry pEntry = cat.LocalTables(D).Single(e => e.Name == "P");
        CatalogEntry cEntry = cat.LocalTables(D).Single(e => e.Name == "C");
        TableDefinition pDef = dml.DecodeTable(pEntry);
        TableDefinition cDef = dml.DecodeTable(cEntry);
        PropertyBlob? cBlob = cEntry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;

        using MutationSemantics pSem = MutationSemantics.Compile("P", pDef, null, NoRules.Instance, D.IndexDescriptor);
        using MutationSemantics cSem = MutationSemantics.Compile("C", cDef, cBlob, calcBinder, D.IndexDescriptor);
        Assert.True(cSem.HasCalculatedColumns);

        TableEditContext pCtx = new(pSem, new StoredUniqueProbe(dml.Cache, D, pDef, dml.Pages), 1033, true, new TableFootprints(dml.Cache, D, pDef, dml.Pages), relCtx.ForTable("P", pDef));
        TableEditContext cCtx = new(cSem, new StoredUniqueProbe(dml.Cache, D, cDef, dml.Pages), 1033, true, new TableFootprints(dml.Cache, D, cDef, dml.Pages), relCtx.ForTable("C", cDef));
        contexts["P"] = pCtx;
        contexts["C"] = cCtx;

        using TableCursor pCur = TableCursor.Open(new PageSource(dml.Cache, dml.Workspace), D, pDef, dml.Pages, 0, out _)!;
        using var pFrame = new EditFrame(pCtx, pCur, dml.Workspace);
        Assert.True(pFrame.AddNew().Succeeded);
        Assert.True(pFrame.Assign(pDef.Columns[0], I4(1)).Succeeded);
        UpdateOutcome pIns = pFrame.Update();
        Assert.True(pIns.Succeeded, pIns.Detail ?? pIns.Error?.ToString());
        dml.SyncPages();

        using TableCursor cCur = TableCursor.Open(new PageSource(dml.Cache, dml.Workspace), D, cDef, dml.Pages, 0, out _)!;
        using var cFrame = new EditFrame(cCtx, cCur, dml.Workspace);
        Assert.True(cFrame.AddNew().Succeeded);
        Assert.True(cFrame.Assign(cDef.Columns[0], I4(10)).Succeeded);
        Assert.True(cFrame.Assign(cDef.Columns[1], I4(1)).Succeeded);
        UpdateOutcome cIns = cFrame.Update();
        Assert.True(cIns.Succeeded, cIns.Detail ?? cIns.Error?.ToString());
        dml.SyncPages();

        Assert.Equal([10], ReadIntColumn(dml, "C", "CalcVal"));

        byte[] beforeUpdate = dml.File.Snapshot();
        using (StatementScope stmt = dml.Workspace.BeginStatement())
        using (TableCursor pUpdCur = TableCursor.Open(new PageSource(dml.Cache, dml.Workspace), D, pDef, dml.Pages, 0, out _)!)
        using (var pUpdFrame = new EditFrame(pCtx, pUpdCur, dml.Workspace))
        {
            Assert.Equal(MoveOutcome.Moved, pUpdCur.MoveFirst());
            Assert.True(pUpdFrame.Edit().Succeeded);
            Assert.True(pUpdFrame.Assign(pDef.Columns[0], I4(2)).Succeeded);
            UpdateOutcome cascadedUpd = pUpdFrame.Update();
            Assert.False(cascadedUpd.Succeeded);
            Assert.Equal(MutationOpen.Relationship, cascadedUpd.Open);
            Assert.Contains("calculated", cascadedUpd.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(EditMode.Edit, pUpdFrame.Mode);
            Assert.True(pUpdFrame.CancelUpdate().Succeeded);
        }

        // Zero bytes mutated; neither parent PK nor child FK/CalcVal drifted.
        Assert.Equal(beforeUpdate, dml.File.Snapshot());
        Assert.Equal([1], ReadIntColumn(dml, "P", "ID"));
        Assert.Equal([1], ReadIntColumn(dml, "C", "PID"));
        Assert.Equal([10], ReadIntColumn(dml, "C", "CalcVal"));
    }

    // -------------------------------------------------------------------------
    // Item 3 (BUG-CRB-038): Atomic AppendOnly version-history commit & injected clock
    // -------------------------------------------------------------------------

    [Fact]
    public void Item3_AppendOnlyVersionHistory_CommitsAtomicallyWithInjectedClock_AndRollsBackCleanlyOnFailure()
    {
        using var s = new TestSession(FreshAccdb(), exclusive: true);
        Assert.True(s.OpenWriter().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "H",
                [new NewField("ID", NewFieldType.Counter), new NewField("Notes", NewFieldType.Memo)],
                SchemaRoute.Sql,
                [new NewIndex("PK_H", ["ID"], PrimaryKey: true)]),
            FixedDateBits,
            FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().SetFieldAppendOnly(s.Workspace, "H", "Notes", appendOnly: true, FixedDateBits).Succeeded);
        s.SyncPages();

        CatalogSnapshot cat = s.OpenCatalog();
        CatalogEntry hEntry = cat.LocalTables(D).Single(e => e.Name == "H");
        TableDefinition hDef = s.DecodeTable(hEntry);
        PropertyBlob hBlob = PropertyBlob.Read(hEntry.Properties!, out _)!;
        ColumnDescriptor notesCol = hDef.Columns.Single(c => c.Name == "Notes");

        ulong clockStep = 0;
        ulong[] clockValues = [0x40E6A0E0F2520000UL, 0x40E6A0E100000000UL];
        Func<ulong> deterministicClock = () => clockValues[clockStep++];

        // 3a. Atomic AddNew + Edit with deterministic clock writes exact Modified_* timestamp and memo snapshots.
        using (MutationSemantics hSem = MutationSemantics.Compile("H", hDef, hBlob, NoRules.Instance, D.IndexDescriptor))
        {
            Assert.True(hSem.HasAppendOnlyColumns);
            var hCtx = new TableEditContext(hSem, new StoredUniqueProbe(s.Cache, D, hDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hDef, s.Pages))
            {
                AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(
                        s.Cache, D, cat, s.Pages, 1033, hSem, hEntry.Id, NoRules.Instance, ws, kind, newVals, oldVals,
                        nowDateBits: deterministicClock),
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, hDef, s.Pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(hCtx, cur, s.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v1" }).Succeeded);
            UpdateOutcome insOut = frame.Update();
            Assert.True(insOut.Succeeded, insOut.Detail ?? insOut.Error?.ToString());
            Assert.Equal(EditMode.None, frame.Mode);
            s.SyncPages();

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v2" }).Succeeded);
            UpdateOutcome updOut = frame.Update();
            Assert.True(updOut.Succeeded, updOut.Detail ?? updOut.Error?.ToString());
            Assert.Equal(EditMode.None, frame.Mode);
            s.SyncPages();
        }

        // Verify f_*_VersionHistory_* recorded both snapshots with the exact injected clock timestamps!
        CatalogEntry vhFlatEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        TableDefinition vhFlatDef = s.DecodeTable(vhFlatEntry);
        ColumnDescriptor vhModCol = vhFlatDef.Columns.Single(c => c.Name.StartsWith("Modified_", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor vhNotesCol = vhFlatDef.Columns.Single(c => string.Equals(c.Name, "Notes", StringComparison.OrdinalIgnoreCase));
        List<(ulong Bits, string Text)> historyRows = [];
        using (TableCursor vhCur = TableCursor.Open(s.Cache, D, vhFlatDef, s.Pages, 0, out _)!)
        {
            for (MoveOutcome m = vhCur.MoveFirst(); m == MoveOutcome.Moved; m = vhCur.MoveNext())
            {
                historyRows.Add((vhCur.Read(vhModCol).Value.Bits, vhCur.Read(vhNotesCol).Value.Text!));
            }
        }
        Assert.Equal([(clockValues[0], "v1"), (clockValues[1], "v2")], historyRows);
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);

        // 3b. Companion failure on Edit (real RecordIfNeeded failure via missing MSysComplexColumns tableId) MUST NOT
        // publish parent row, MUST keep EditMode == Edit, and MUST leave disk bytes & cursor value untouched!
        hDef = s.DecodeTable(hEntry);
        notesCol = hDef.Columns.Single(c => c.Name == "Notes");
        byte[] beforeFailEdit = s.File.Snapshot();
        using (MutationSemantics hSem = MutationSemantics.Compile("H", hDef, hBlob, NoRules.Instance, D.IndexDescriptor))
        {
            var hCtx = new TableEditContext(hSem, new StoredUniqueProbe(s.Cache, D, hDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hDef, s.Pages))
            {
                AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(
                        s.Cache, D, cat, s.Pages, 1033, hSem, tableId: 999999, NoRules.Instance, ws, kind, newVals, oldVals,
                        nowDateBits: () => FixedDateBits),
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, hDef, s.Pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(hCtx, cur, s.Workspace);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v3-aborted" }).Succeeded);
            UpdateOutcome failEdit = frame.Update();
            Assert.False(failEdit.Succeeded);
            Assert.Equal(MutationOpen.ColumnType, failEdit.Open);
            Assert.Contains("NotModelled.AppendOnlyHistoryEntry", failEdit.Detail, StringComparison.Ordinal);

            // Parent row was NOT committed, EditMode was NOT cleared, and disk image is byte-for-byte unchanged!
            Assert.Equal(EditMode.Edit, frame.Mode);
            Assert.Equal(beforeFailEdit, s.File.Snapshot());
            Assert.Equal("v2", cur.Read(notesCol).Value.Text);
            Assert.True(frame.CancelUpdate().Succeeded);
            Assert.Equal(EditMode.None, frame.Mode);

            // 3c. Companion failure on AddNew MUST NOT publish parent row, MUST keep EditMode == AddNew, and MUST NOT advance cursor/disk during Update!
            Assert.True(frame.AddNew().Succeeded);
            byte[] beforeFailAddUpdate = s.File.Snapshot();
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "new-aborted" }).Succeeded);
            UpdateOutcome failAdd = frame.Update();
            Assert.False(failAdd.Succeeded);
            Assert.Equal(MutationOpen.ColumnType, failAdd.Open);
            Assert.Equal(EditMode.AddNew, frame.Mode);
            Assert.Equal(beforeFailAddUpdate, s.File.Snapshot());
            Assert.True(frame.CancelUpdate().Succeeded);
        }
        beforeFailEdit = s.File.Snapshot();

        // 3d. Exception thrown inside companion hook rolls back overlay AND unlocks footprint so another locker can immediately edit!
        using (MutationSemantics hSem = MutationSemantics.Compile("H", hDef, hBlob, NoRules.Instance, D.IndexDescriptor))
        {
            var hCtx = new TableEditContext(hSem, new StoredUniqueProbe(s.Cache, D, hDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hDef, s.Pages))
            {
                AfterRowMutation = static (_, _, _, _) => throw new InvalidOperationException("simulated companion crash"),
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, hDef, s.Pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(hCtx, cur, s.Workspace);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v3-throw" }).Succeeded);
            Assert.Throws<InvalidOperationException>(() => frame.Update());
            Assert.Equal(EditMode.Edit, frame.Mode);
            Assert.Equal(beforeFailEdit, s.File.Snapshot());
            Assert.True(frame.CancelUpdate().Succeeded);
        }

        // 3e. Gate 4 Major #1: inside an explicit BeginTrans, a companion hook that writes a VersionHistory row
        // (AutoNumber flat table) and then fails MUST NOT leak ConsumedAutoNumbers onto the explicit transaction frame!
        byte[] beforeTxnFail = s.File.Snapshot();
        using (MutationSemantics hSem = MutationSemantics.Compile("H", hDef, hBlob, NoRules.Instance, D.IndexDescriptor))
        {
            var hCtx = new TableEditContext(hSem, new StoredUniqueProbe(s.Cache, D, hDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hDef, s.Pages))
            {
                AfterRowMutation = (ws, kind, newVals, oldVals) =>
                {
                    UpdateOutcome? vhOk = ComplexVersionHistory.RecordIfNeeded(
                        s.Cache, D, cat, s.Pages, 1033, hSem, hEntry.Id, NoRules.Instance, ws, kind, newVals, oldVals,
                        nowDateBits: () => FixedDateBits);
                    Assert.True(vhOk is { Succeeded: true });
                    return new UpdateOutcome(null, MutationOpen.Publication, "simulated post-companion failure");
                },
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, hDef, s.Pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(hCtx, cur, s.Workspace);

            Assert.Null(s.Workspace.BeginTrans(out MutationOpen beginOpen, out _));
            Assert.Equal(MutationOpen.None, beginOpen);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v3-txn-fail" }).Succeeded);
            UpdateOutcome txnFail = frame.Update();
            Assert.False(txnFail.Succeeded);
            Assert.Equal(MutationOpen.Publication, txnFail.Open);
            Assert.Equal(EditMode.Edit, frame.Mode);
            Assert.True(frame.CancelUpdate().Succeeded);

            ResolutionOutcome rb = s.Workspace.Rollback();
            Assert.True(rb.Succeeded, rb.Detail ?? rb.Error?.ToString());
            Assert.Equal(beforeTxnFail, s.File.Snapshot());
        }

        // Verify zero lock leaks: a second LockerId can immediately edit row 1 without 3188 conflict.
        using (var ws2 = new TransactionCoordinator(new LockerId(2)) { Publisher = new SimpleTarget(s.File, exclusive: false), Scheduler = new ImmediateScheduler(), Clock = static () => TimeSpan.Zero })
        using (MutationSemantics hSem2 = MutationSemantics.Compile("H", hDef, hBlob, NoRules.Instance, D.IndexDescriptor))
        {
            var hCtx2 = new TableEditContext(hSem2, new StoredUniqueProbe(s.Cache, D, hDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hDef, s.Pages));
            using PopulationCursor cur2 = PopulationCursor.Open(new PageSource(s.Cache, ws2), D, hDef, s.Pages, forwardOnly: false, out _)!;
            using var frame2 = new EditFrame(hCtx2, cur2, ws2);
            Assert.Equal(MoveOutcome.Moved, cur2.MoveFirst());
            Assert.True(frame2.Edit().Succeeded);
            Assert.True(frame2.AssignNative(notesCol, new NativeValue(NativeKind.Text) { Text = "v3-unlocked" }).Succeeded);
            UpdateOutcome ok2 = frame2.Update();
            Assert.True(ok2.Succeeded, ok2.Detail ?? ok2.Error?.ToString());
        }
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    // -------------------------------------------------------------------------
    // Item 4 (r-q-cat-txn-lock/cat-d-two-relations-shared-fk-columns #78)
    // -------------------------------------------------------------------------

    [Fact]
    public void Item4_TwoRelationsSharedFkColumns_InsertReportsFirstParent3201_AndUnrecordedNeighborsStayCheckOrder()
    {
        // evidence/r-q-cat-txn-lock/cat-d-two-relations-shared-fk-columns (9659b7f177.a1 calls 62, 70, 78):
        // P(ID={1,2}), P2(ID={1}), C(ID, PID), R1(P.ID -> C.PID), R2(P2.ID -> C.PID).
        using var s = new TestSession(FreshAccdb());
        Assert.True(s.OpenWriter().CreateTable(s.Workspace, new CreateTableRequest("P", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateTable(s.Workspace, new CreateTableRequest("P2", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P2", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().CreateTable(s.Workspace, new CreateTableRequest("C", [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_C", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().AddForeignKey(s.Workspace, new AddForeignKeyRequest("C", new NewForeignKey("R1", ["PID"], "P", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
        s.SyncPages();
        Assert.True(s.OpenWriter().AddForeignKey(s.Workspace, new AddForeignKeyRequest("C", new NewForeignKey("R2", ["PID"], "P2", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
        s.SyncPages();

        CatalogSnapshot cat = s.OpenCatalog();
        IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(s.Cache, D, cat, s.Pages, out _)!;
        Dictionary<string, TableEditContext> contexts = new(StringComparer.OrdinalIgnoreCase);
        CatalogRelationshipContext relCtx = new(s.Cache, D, rels, s.Pages, name => contexts.GetValueOrDefault(name));

        TableEditContext Bind(string name, out TableDefinition def)
        {
            CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == name);
            def = s.DecodeTable(entry);
            MutationSemantics sem = MutationSemantics.Compile(name, def, null, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, true, new TableFootprints(s.Cache, D, def, s.Pages), relCtx.ForTable(name, def));
            contexts[name] = ctx;
            return ctx;
        }

        TableEditContext pCtx = Bind("P", out TableDefinition pDef);
        TableEditContext p2Ctx = Bind("P2", out TableDefinition p2Def);
        TableEditContext cCtx = Bind("C", out TableDefinition cDef);
        using (pCtx.Semantics)
        using (p2Ctx.Semantics)
        using (cCtx.Semantics)
        {
            void InsertP(TableEditContext ctx, TableDefinition def, int id)
            {
                using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, def, s.Pages, 0, out _)!;
                using var f = new EditFrame(ctx, cur, s.Workspace);
                Assert.True(f.AddNew().Succeeded);
                Assert.True(f.Assign(def.Columns[0], I4(id)).Succeeded);
                Assert.True(f.Update().Succeeded);
                s.SyncPages();
            }

            InsertP(pCtx, pDef, 1);
            InsertP(p2Ctx, p2Def, 1);
            InsertP(pCtx, pDef, 2);

            using TableCursor cCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, cDef, s.Pages, 0, out _)!;
            using var cFrame = new EditFrame(cCtx, cCur, s.Workspace);

            // Call 62: INSERT INTO C (ID, PID) VALUES (1, 1) -> succeeds.
            Assert.True(cFrame.AddNew().Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[0], I4(1)).Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[1], I4(1)).Succeeded);
            Assert.True(cFrame.Update().Succeeded);
            s.SyncPages();

            // Call 70: INSERT INTO C (ID, PID) VALUES (2, 2) -> fails 3201 naming 'P2'.
            Assert.True(cFrame.AddNew().Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[0], I4(2)).Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[1], I4(2)).Succeeded);
            UpdateOutcome missP2 = cFrame.Update();
            Assert.Equal(MutationOpen.None, missP2.Open);
            Assert.Equal(MutationError.RelatedRecordRequired, missP2.Error!.Value.Number);
            Assert.Equal("P2", missP2.Error.Value.Argument);
            Assert.True(cFrame.CancelUpdate().Succeeded);

            // Call 78: SQL INSERT INTO C (ID, PID) VALUES (3, 9) (InStatement == true) -> fails 3201 naming 'P' (R1 before R2).
            using (StatementScope stmt = s.Workspace.BeginStatement())
            {
                Assert.True(cFrame.AddNew().Succeeded);
                Assert.True(cFrame.Assign(cDef.Columns[0], I4(3)).Succeeded);
                Assert.True(cFrame.Assign(cDef.Columns[1], I4(9)).Succeeded);
                UpdateOutcome missBoth = cFrame.Update();
                Assert.Equal(MutationOpen.None, missBoth.Open);
                Assert.Equal(MutationError.RelatedRecordRequired, missBoth.Error!.Value.Number);
                Assert.Equal("P", missBoth.Error.Value.Argument);
                Assert.Equal("You cannot add or change a record because a related record is required in table 'P'.", missBoth.Error.Value.Describe());
                Assert.True(cFrame.CancelUpdate().Succeeded);
            }

            // Refused neighbour 0 (Gate 4 Minor #7): DAO recordset AddNew outside a SQL statement stays MutationOpen.CheckOrder.
            Assert.True(cFrame.AddNew().Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[0], I4(3)).Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[1], I4(9)).Succeeded);
            UpdateOutcome rsMissBoth = cFrame.Update();
            Assert.False(rsMissBoth.Succeeded);
            Assert.Equal(MutationOpen.CheckOrder, rsMissBoth.Open);
            Assert.True(cFrame.CancelUpdate().Succeeded);

            // Refused neighbour 1: UPDATE C SET PID = 9 WHERE ID = 1 (isEdit == true) stays MutationOpen.CheckOrder.
            using TableCursor cEditCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, cDef, s.Pages, 0, out _)!;
            using var cEditFrame = new EditFrame(cCtx, cEditCur, s.Workspace);
            Assert.Equal(MoveOutcome.Moved, cEditCur.MoveFirst());
            Assert.True(cEditFrame.Edit().Succeeded);
            Assert.True(cEditFrame.Assign(cDef.Columns[1], I4(9)).Succeeded);
            UpdateOutcome editMissBoth = cEditFrame.Update();
            Assert.False(editMissBoth.Succeeded);
            Assert.Equal(MutationOpen.CheckOrder, editMissBoth.Open);
            Assert.True(cEditFrame.CancelUpdate().Succeeded);
        }

        // Refused neighbour 2: two relations on DISTINCT FK columns both missing on INSERT stay MutationOpen.CheckOrder.
        using (var s2 = new TestSession(FreshAccdb()))
        {
            Assert.True(s2.OpenWriter().CreateTable(s2.Workspace, new CreateTableRequest("P1", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P1", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s2.SyncPages();
            Assert.True(s2.OpenWriter().CreateTable(s2.Workspace, new CreateTableRequest("P2", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P2", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s2.SyncPages();
            Assert.True(s2.OpenWriter().CreateTable(s2.Workspace, new CreateTableRequest("C2", [new NewField("ID", NewFieldType.Long), new NewField("A", NewFieldType.Long), new NewField("B", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_C2", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s2.SyncPages();
            Assert.True(s2.OpenWriter().AddForeignKey(s2.Workspace, new AddForeignKeyRequest("C2", new NewForeignKey("R1", ["A"], "P1", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s2.SyncPages();
            Assert.True(s2.OpenWriter().AddForeignKey(s2.Workspace, new AddForeignKeyRequest("C2", new NewForeignKey("R2", ["B"], "P2", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s2.SyncPages();

            CatalogSnapshot cat2 = s2.OpenCatalog();
            IReadOnlyList<Relationship> rels2 = RelationshipCatalog.Read(s2.Cache, D, cat2, s2.Pages, out _)!;
            Dictionary<string, TableEditContext> ctx2 = new(StringComparer.OrdinalIgnoreCase);
            CatalogRelationshipContext rc2 = new(s2.Cache, D, rels2, s2.Pages, n => ctx2.GetValueOrDefault(n));
            foreach (string tbl in new[] { "P1", "P2", "C2" })
            {
                TableDefinition td = s2.DecodeTable(cat2.LocalTables(D).Single(e => e.Name == tbl));
                ctx2[tbl] = new TableEditContext(MutationSemantics.Compile(tbl, td, null, NoRules.Instance, D.IndexDescriptor), new StoredUniqueProbe(s2.Cache, D, td, s2.Pages), 1033, true, new TableFootprints(s2.Cache, D, td, s2.Pages), rc2.ForTable(tbl, td));
            }
            try
            {
                TableDefinition c2Def = ctx2["C2"].Semantics.Table;
                using TableCursor cur2 = TableCursor.Open(new PageSource(s2.Cache, s2.Workspace), D, c2Def, s2.Pages, 0, out _)!;
                using var f2 = new EditFrame(ctx2["C2"], cur2, s2.Workspace);
                using (StatementScope stmt = s2.Workspace.BeginStatement())
                {
                    Assert.True(f2.AddNew().Succeeded);
                    Assert.True(f2.Assign(c2Def.Columns[0], I4(1)).Succeeded);
                    Assert.True(f2.Assign(c2Def.Columns[1], I4(9)).Succeeded);
                    Assert.True(f2.Assign(c2Def.Columns[2], I4(9)).Succeeded);
                    UpdateOutcome distinctFail = f2.Update();
                    Assert.Equal(MutationOpen.CheckOrder, distinctFail.Open);
                }
            }
            finally
            {
                foreach (TableEditContext ctx in ctx2.Values)
                {
                    ctx.Semantics.Dispose();
                }
            }
        }

        // Refused neighbour 3: creation order disagrees with alphabetical name order (Z_Rel created before A_Rel) -> MutationOpen.CheckOrder.
        using (var s3 = new TestSession(FreshAccdb()))
        {
            Assert.True(s3.OpenWriter().CreateTable(s3.Workspace, new CreateTableRequest("PZ", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_PZ", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s3.SyncPages();
            Assert.True(s3.OpenWriter().CreateTable(s3.Workspace, new CreateTableRequest("PA", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_PA", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s3.SyncPages();
            Assert.True(s3.OpenWriter().CreateTable(s3.Workspace, new CreateTableRequest("C3", [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_C3", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s3.SyncPages();
            Assert.True(s3.OpenWriter().AddForeignKey(s3.Workspace, new AddForeignKeyRequest("C3", new NewForeignKey("Z_Rel", ["PID"], "PZ", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s3.SyncPages();
            Assert.True(s3.OpenWriter().AddForeignKey(s3.Workspace, new AddForeignKeyRequest("C3", new NewForeignKey("A_Rel", ["PID"], "PA", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s3.SyncPages();

            CatalogSnapshot cat3 = s3.OpenCatalog();
            IReadOnlyList<Relationship> rels3 = RelationshipCatalog.Read(s3.Cache, D, cat3, s3.Pages, out _)!;
            Dictionary<string, TableEditContext> ctx3 = new(StringComparer.OrdinalIgnoreCase);
            CatalogRelationshipContext rc3 = new(s3.Cache, D, rels3, s3.Pages, n => ctx3.GetValueOrDefault(n));
            foreach (string tbl in new[] { "PZ", "PA", "C3" })
            {
                TableDefinition td = s3.DecodeTable(cat3.LocalTables(D).Single(e => e.Name == tbl));
                ctx3[tbl] = new TableEditContext(MutationSemantics.Compile(tbl, td, null, NoRules.Instance, D.IndexDescriptor), new StoredUniqueProbe(s3.Cache, D, td, s3.Pages), 1033, true, new TableFootprints(s3.Cache, D, td, s3.Pages), rc3.ForTable(tbl, td));
            }
            try
            {
                TableDefinition c3Def = ctx3["C3"].Semantics.Table;
                using TableCursor cur3 = TableCursor.Open(new PageSource(s3.Cache, s3.Workspace), D, c3Def, s3.Pages, 0, out _)!;
                using var f3 = new EditFrame(ctx3["C3"], cur3, s3.Workspace);
                using (StatementScope stmt = s3.Workspace.BeginStatement())
                {
                    Assert.True(f3.AddNew().Succeeded);
                    Assert.True(f3.Assign(c3Def.Columns[0], I4(1)).Succeeded);
                    Assert.True(f3.Assign(c3Def.Columns[1], I4(9)).Succeeded);
                    UpdateOutcome orderDisagree = f3.Update();
                    Assert.Equal(MutationOpen.CheckOrder, orderDisagree.Open);
                }
            }
            finally
            {
                foreach (TableEditContext ctx in ctx3.Values)
                {
                    ctx.Semantics.Dispose();
                }
            }
        }

        // Refused neighbour 4 (Gate 4 Major #4): 3rd failing relation to already-seen parent table P on another column
        // (R1: P->PID, R2: P2->PID, R3: P->OtherCol) MUST NOT be hidden by ParentTable deduplication -> MutationOpen.CheckOrder.
        using (var s4 = new TestSession(FreshAccdb()))
        {
            Assert.True(s4.OpenWriter().CreateTable(s4.Workspace, new CreateTableRequest("P", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();
            Assert.True(s4.OpenWriter().CreateTable(s4.Workspace, new CreateTableRequest("P2", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_P2", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();
            Assert.True(s4.OpenWriter().CreateTable(s4.Workspace, new CreateTableRequest("C4", [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long), new NewField("OtherCol", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_C4", ["ID"], PrimaryKey: true)]), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();
            Assert.True(s4.OpenWriter().AddForeignKey(s4.Workspace, new AddForeignKeyRequest("C4", new NewForeignKey("R1", ["PID"], "P", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();
            Assert.True(s4.OpenWriter().AddForeignKey(s4.Workspace, new AddForeignKeyRequest("C4", new NewForeignKey("R2", ["PID"], "P2", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();
            Assert.True(s4.OpenWriter().AddForeignKey(s4.Workspace, new AddForeignKeyRequest("C4", new NewForeignKey("R3", ["OtherCol"], "P", ["ID"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits).Succeeded);
            s4.SyncPages();

            CatalogSnapshot cat4 = s4.OpenCatalog();
            IReadOnlyList<Relationship> rels4 = RelationshipCatalog.Read(s4.Cache, D, cat4, s4.Pages, out _)!;
            Dictionary<string, TableEditContext> ctx4 = new(StringComparer.OrdinalIgnoreCase);
            CatalogRelationshipContext rc4 = new(s4.Cache, D, rels4, s4.Pages, n => ctx4.GetValueOrDefault(n));
            foreach (string tbl in new[] { "P", "P2", "C4" })
            {
                TableDefinition td = s4.DecodeTable(cat4.LocalTables(D).Single(e => e.Name == tbl));
                ctx4[tbl] = new TableEditContext(MutationSemantics.Compile(tbl, td, null, NoRules.Instance, D.IndexDescriptor), new StoredUniqueProbe(s4.Cache, D, td, s4.Pages), 1033, true, new TableFootprints(s4.Cache, D, td, s4.Pages), rc4.ForTable(tbl, td));
            }
            try
            {
                TableDefinition c4Def = ctx4["C4"].Semantics.Table;
                using TableCursor cur4 = TableCursor.Open(new PageSource(s4.Cache, s4.Workspace), D, c4Def, s4.Pages, 0, out _)!;
                using var f4 = new EditFrame(ctx4["C4"], cur4, s4.Workspace);
                using (StatementScope stmt = s4.Workspace.BeginStatement())
                {
                    Assert.True(f4.AddNew().Succeeded);
                    Assert.True(f4.Assign(c4Def.Columns[0], I4(1)).Succeeded);
                    Assert.True(f4.Assign(c4Def.Columns[1], I4(9)).Succeeded);
                    Assert.True(f4.Assign(c4Def.Columns[2], I4(9)).Succeeded);
                    UpdateOutcome threeRels = f4.Update();
                    Assert.Equal(MutationOpen.CheckOrder, threeRels.Open);
                }
            }
            finally
            {
                foreach (TableEditContext ctx in ctx4.Values)
                {
                    ctx.Semantics.Dispose();
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Item 5 (r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages 0509ce8de5.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void Item5_RefreshLink_Aligns0x00200000FlagAndReleasesChainedOleLvAtClose_WhileDropTableStaysRefused()
    {
        // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1):
        // p0 = before-open (r-enc-link-linked.accdb; LKP has Flags=0x20200000 and 2-page chained OLE Lv on pages 52, 53),
        // p1 = after-refresh-open (page 6 offset 3486: 3c -> 0c, page 1 offset 4038 stays c0, LKP Flags = 0x00200000),
        // p3 = after-attr0-close (page 1 offset 4038: c0 -> f0, LKP Flags = 0, Connect untouched).
        string rec = Path.Combine(
            "evidence",
            "r-q78-dao-inproc-ready-gate",
            "link-clear-savepwd-pages",
            "r-q78-dao-inproc-ready-gate.link-clear-savepwd-pages.0509ce8de5.a1.json");
        byte[] p0 = LoadKeptHandleBytes(rec, "p0");
        byte[] p1 = LoadKeptHandleBytes(rec, "p1");
        byte[] p3 = LoadKeptHandleBytes(rec, "p3");

        string expectedRefreshDbPath;
        ulong refreshCreateBits;
        ulong refreshUpdateBits;
        using (var oracleP1 = new TestSession(p1))
        {
            CatalogEntry expLkp1 = oracleP1.OpenCatalog().Entries.Single(e => e.Name == "LKP");
            Assert.Equal(0x00200000, expLkp1.Flags);
            Assert.Equal("MS Access;PWD=secret1;", expLkp1.Connect);
            expectedRefreshDbPath = expLkp1.Database!;
            refreshCreateBits = expLkp1.DateCreateBits!.Value;
            refreshUpdateBits = expLkp1.DateUpdateBits!.Value;
        }
        ulong attr0UpdateBits;
        using (var oracleP3 = new TestSession(p3))
        {
            CatalogEntry expLkp3 = oracleP3.OpenCatalog().Entries.Single(e => e.Name == "LKP");
            Assert.Equal(0, expLkp3.Flags);
            Assert.Equal("MS Access;PWD=secret1;", expLkp3.Connect);
            attr0UpdateBits = expLkp3.DateUpdateBits!.Value;
        }

        // Verify exact oracle pre-state on p0: page 6 +3486 == 0x3c, page 1 +4038 == 0xc0.
        Assert.Equal(0x3c, p0[6 * PageSize + 3486]);
        Assert.Equal(0xc0, p0[1 * PageSize + 4038]);
        Assert.Equal(0x0c, p1[6 * PageSize + 3486]);
        Assert.Equal(0xc0, p1[1 * PageSize + 4038]);
        Assert.Equal(0xf0, p3[1 * PageSize + 4038]);

        // 5a. Replay RefreshLink (call 12) + SetTableAttributes(0) (call 19) + Close (call 28) on p0.
        using (var s = new TestSession(p0))
        {
            SchemaOutcome refreshOut = s.OpenWriter().RefreshLink(
                s.Workspace,
                new RefreshLinkedTableRequest("LKP", expectedRefreshDbPath, Connect: "MS Access;PWD=secret1;", Route: SchemaRoute.Dao, SavePassword: true),
                refreshCreateBits,
                refreshUpdateBits);
            Assert.True(refreshOut.Succeeded, refreshOut.Refused?.NotWritten ?? refreshOut.Accepted.Detail);
            s.SyncPages();

            byte[] afterRefresh = s.File.Snapshot();
            // Chained Lv OLE pages 52 & 53 cleared from MSysObjects.Lv owned map (page 6 +3486: 3c -> 0c), NOT yet freed in page 1 (stays c0)!
            Assert.Equal(0x0c, afterRefresh[6 * PageSize + 3486]);
            Assert.Equal(0xc0, afterRefresh[1 * PageSize + 4038]);

            CatalogEntry lkpRefreshed = s.OpenCatalog().Entries.Single(e => e.Name == "LKP");
            Assert.Equal(0x00200000, lkpRefreshed.Flags);
            Assert.Equal("MS Access;PWD=secret1;", lkpRefreshed.Connect);
            Assert.Equal(expectedRefreshDbPath, lkpRefreshed.Database);

            // Same-session Attributes = 0 now succeeds because RefreshLink wrote MSysObjects.Flags == 0x00200000!
            SchemaOutcome clearAttrOut = s.OpenWriter().SetTableAttributes(
                s.Workspace,
                new SetTableAttributesRequest("LKP", 0, SchemaRoute.Dao),
                attr0UpdateBits);
            Assert.True(clearAttrOut.Succeeded, clearAttrOut.Refused?.NotWritten ?? clearAttrOut.Accepted.Detail);
            Assert.False(clearAttrOut.PublishedAny);
            Assert.Equal(afterRefresh, s.File.Snapshot());

            // Close flushes BOTH SetTableAttributes (Flags -> 0) AND ReleasedAtClose (pages 52 & 53 freed in page 1: c0 -> f0)!
            (MutationOpen closeOpen, string? closeDetail) = s.Workspace.PublishCloseCommit(s.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] afterClose = s.File.Snapshot();
            Assert.Equal(0x0c, afterClose[6 * PageSize + 3486]);
            Assert.Equal(0xf0, afterClose[1 * PageSize + 4038]);

            using var reloaded = new TestSession(afterClose);
            CatalogEntry lkpFinal = reloaded.OpenCatalog().Entries.Single(e => e.Name == "LKP");
            Assert.Equal(0, lkpFinal.Flags);
            Assert.Equal("MS Access;PWD=secret1;", lkpFinal.Connect);
            Assert.Equal(expectedRefreshDbPath, lkpFinal.Database);
            Assert.Empty(Inspector.Inspect(afterClose, D).Problems);
        }

        // 5b. Refused neighbour: DropTable on p0 LKP (chained OLE Lv, NOT RefreshLink) stays honestly refused!
        using (var dropSession = new TestSession(p0))
        {
            SchemaOutcome dropOut = dropSession.OpenWriter().DropTable(dropSession.Workspace, new DropTableRequest("LKP", SchemaRoute.Dao));
            Assert.False(dropOut.Succeeded);
            Assert.Equal(MutationOpen.Publication, dropOut.Accepted.Open);
            Assert.Contains("chained Long Binary (OLE)", dropOut.Accepted.Detail, StringComparison.Ordinal);
            Assert.Equal(p0, dropSession.File.Snapshot());
        }
    }
}
