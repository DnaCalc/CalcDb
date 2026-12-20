using System.Buffers.Binary;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using System.Runtime.InteropServices;
using CalcDb.Values;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 156 Track 1 (<c>R-CAT-1</c>, <c>R-CALC-1</c>, <c>R-COMPLEX-1</c>):
/// <list type="bullet">
/// <item>Kept-page replay of <c>evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb</c>
/// (<c>862886c39b.a1</c>, <c>p0..p5</c>) and cross-check of <c>evidence/r-cplx-rebuild/calc-schema-change</c>
/// (<c>c1a2d8eff3.a1</c> calls 43, 62, 92, 112, 120): dropping plain/calculated columns, renaming a dependency,
/// appending a calculated <c>Long</c> column onto a populated table with dropped columns (clearing bit <c>0x80</c>
/// on broken existing calculated columns <c>0xC0 -&gt; 0x40</c>, assigning <c>PhysicalNumber = MaxColumns</c>,
/// backfilling existing rows preserving dropped bytes), and <c>INSERT</c> storing raw <c>NULL</c> (<c>0</c> bytes,
/// null-bitmap bit <c>0</c>) for invalidated (<c>0x40</c>) calculated columns, with <c>0</c>-finding
/// <see cref="NativeImageComparison"/> on every kept snapshot.</item>
/// <item>Kept-page replay of <c>evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb</c>
/// (<c>a2871bf4f5.a1</c>, <c>p0..p4-compact</c>): SQL <c>ALTER TABLE T2 DROP COLUMN</c> on empty ComplexLong
/// (<c>104</c>) and populated ComplexText (<c>109</c>) columns (deleting <c>MSysComplexColumns</c> row, dropping
/// hidden <c>f_*</c> backing table, clearing host complex index map bit &amp; deleting map slot, updating host
/// <c>MSysObjects.DateUpdate</c> &amp; clearing <c>0x00040000</c> when the last complex column drops, deferring
/// page frees to Close, and compacting cleanly) with <c>0</c>-finding <see cref="NativeImageComparison"/> on
/// every kept snapshot.</item>
/// <item>Negative-boundary tests verifying unrecorded neighbours refuse honestly by name with <c>0</c> bytes
/// written.</item>
/// </list>
/// </summary>
public sealed class Wave156R88CalcAndDropComplexTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string CalcRebuildAccdbSha = "da6db6ad8b79a461db18ca2d4392132713ea644815152641ef6193290c5fdfd5";
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void R_q88_calc_append_after_drop_and_broken_insert_accdb_matches_ace_p0_to_p5_with_zero_findings()
    {
        // evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb (862886c39b.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q88-ready-gate", "calc-append-after-drop-and-broken-insert-accdb");
        byte[] p0 = snaps["p0"];
        uint c0 = ReadCommitCounter(p0);

        using var db = new WritableSqlFixture((byte[])p0.Clone());

        // p0 -> p1: ALTER TABLE T DROP COLUMN D; ALTER TABLE T DROP COLUMN C_text; pause 1500ms (+2 on 0xE02)
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "T");
        ActionOutcome dropD = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN D", db, DbFailOnError);
        Assert.True(dropD.Succeeded, dropD.Failure?.ToString());
        ActionOutcome dropCText = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C_text", db, DbFailOnError);
        Assert.True(dropCText.Succeeded, dropCText.Failure?.ToString());
        byte[] actualP1 = db.Image.Snapshot();
        Assert.Equal(c0 + 2u, ReadCommitCounter(actualP1));
        AssertNativeImageMatched("r-q88 calc p1 (DROP D, DROP C_text)", snaps["p1"], actualP1);

        // p1 -> p2: T.Fields("A").Name = "A2"; pause 1500ms (+2 on 0xE02 including deferred close/burst flush)
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "T");
        SchemaWriter sw2 = db.OpenSchemaWriter(out string? sw2Fail)!;
        Assert.Null(sw2Fail);
        SchemaOutcome renameA = sw2.RenameColumn(db.Workspace, new RenameColumnRequest("T", "A", "A2", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(renameA.Succeeded, renameA.Refused?.ToString() ?? renameA.Accepted.Detail);
        db.OnSchemaPublished(renameA.ExtentPages);
        if (db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        }
        byte[] actualP2 = db.Image.Snapshot();
        Assert.Equal((byte)0xC0, db.Table("T")!.Columns.Single(c => c.Name == "C_long").ExtendedFlags);
        AssertNativeImageMatched("r-q88 calc p2 (Rename A -> A2)", snaps["p2"], actualP2);

        // p2 -> p3: T.Fields.Append(C_new: Long, Expression="[A2]+1"); pause 1500ms (+4 on 0xE02)
        uint cBeforeP3 = ReadCommitCounter(actualP2);
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3"], "T");
        SchemaWriter sw3 = db.OpenSchemaWriter(out string? sw3Fail)!;
        Assert.Null(sw3Fail);
        SchemaOutcome appendCNew = sw3.AddField(
            db.Workspace,
            new AddFieldRequest(
                "T",
                new NewField("C_new", NewFieldType.Long, Expression: "[A2]+1"),
                SchemaRoute.Dao,
                RuleBinder: new ExpressionRuleBinder(db.Context)),
            db.NowDateBits());
        Assert.True(appendCNew.Succeeded, appendCNew.Refused?.ToString() ?? appendCNew.Accepted.Detail);
        db.OnSchemaPublished(appendCNew.ExtentPages);
        if (db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        }
        byte[] actualP3 = db.Image.Snapshot();
        Assert.Equal(cBeforeP3 + 4u, ReadCommitCounter(actualP3));
        TableDefinition tAtP3 = db.Table("T")!;
        Assert.Equal(8, tAtP3.MaxColumns);
        Assert.Equal(4, tAtP3.VariableColumns);
        Assert.Equal(["ID", "A2", "B", "S", "C_long", "C_new"], tAtP3.Columns.Select(c => c.Name).ToArray());
        ColumnDescriptor cLongAtP3 = tAtP3.Columns.Single(c => c.Name == "C_long");
        ColumnDescriptor cNewAtP3 = tAtP3.Columns.Single(c => c.Name == "C_new");
        Assert.Equal((byte)0x40, cLongAtP3.ExtendedFlags);
        Assert.Equal((byte)0xC0, cNewAtP3.ExtendedFlags);
        Assert.Equal(7, cNewAtP3.PhysicalNumber);
        Assert.Equal(3, cNewAtP3.VariableIndex);
        Assert.Equal(6, cNewAtP3.ColumnId);
        AssertNativeImageMatched("r-q88 calc p3 (Append C_new + backfill)", snaps["p3"], actualP3);

        // Verify SELECT omitting broken C_long reads backfilled C_new values (11, NULL, -4, 8).
        List<object?[]> rowsAtP3 = RunSelectRows(db, "SELECT ID, A2, B, S, C_new FROM T ORDER BY ID");
        Assert.Equal(4, rowsAtP3.Count);
        Assert.Equal([1L, 10L, 20L, "abc", 11L], rowsAtP3[0]);
        Assert.Equal([2L, null, null, null, null], rowsAtP3[1]);
        Assert.Equal([3L, -5L, 0L, "", -4L], rowsAtP3[2]);
        Assert.Equal([4L, 7L, -2L, "x", 8L], rowsAtP3[3]);

        // p3 -> p4: INSERT INTO T (A2, S) VALUES (1, 'new'); pause 1500ms (+1 on 0xE02)
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO T (A2, S) VALUES (1, 'new')", db);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(1, ins.RecordsAffected);
        byte[] actualP4 = db.Image.Snapshot();
        Assert.Equal(cBeforeP3 + 5u, ReadCommitCounter(actualP4));
        AssertNativeImageMatched("r-q88 calc p4 (INSERT with invalidated C_long)", snaps["p4"], actualP4);

        List<object?[]> rowsAtP4 = RunSelectRows(db, "SELECT ID, A2, B, S, C_new FROM T ORDER BY ID");
        Assert.Equal(5, rowsAtP4.Count);
        Assert.Equal([5L, 1L, null, "new", 2L], rowsAtP4[4]);

        // p4 -> p5: Close (no deferred commits left; 0xE02 unchanged)
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        byte[] actualP5 = db.Image.Snapshot();
        Assert.Equal(cBeforeP3 + 5u, ReadCommitCounter(actualP5));
        AssertNativeImageMatched("r-q88 calc p5 (Close)", snaps["p5"], actualP5);
    }

    [Fact]
    public void R_q88_ddl_drop_complex_empty_and_populated_accdb_matches_ace_p0_to_p4_compact_with_zero_findings()
    {
        // evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb (a2871bf4f5.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q88-ready-gate", "ddl-drop-complex-empty-and-populated-accdb");
        byte[] p0 = snaps["p0"];
        uint c0 = ReadCommitCounter(p0);

        byte[] p3Image;
        using (var db = new WritableSqlFixture((byte[])p0.Clone()))
        {
            // p0 -> p1: ALTER TABLE T2 DROP COLUMN Extra (empty ComplexLong 104, +1 on 0xE02, Flags stays 0x00040000)
            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "T2");
            ActionOutcome dropExtra = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", db);
            Assert.True(dropExtra.Succeeded, dropExtra.Failure?.ToString());
            byte[] actualP1 = db.Image.Snapshot();
            Assert.Equal(c0 + 1u, ReadCommitCounter(actualP1));
            Assert.Equal(["ID", "Name", "Tags2"], db.Table("T2")!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(0x00040000, ReadObjectFlags(actualP1, "T2"));
            AssertNativeImageMatched("r-q88 drop-complex p1 (DROP COLUMN Extra)", snaps["p1"], actualP1, allowOpenDeferredFree: true);

            // p1 -> p2: ALTER TABLE T2 DROP COLUMN Tags2 (populated ComplexText 109, +1 on 0xE02, Flags cleared to 0)
            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "T2");
            ActionOutcome dropTags2 = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Tags2", db);
            Assert.True(dropTags2.Succeeded, dropTags2.Failure?.ToString());
            byte[] actualP2 = db.Image.Snapshot();
            Assert.Equal(c0 + 2u, ReadCommitCounter(actualP2));
            Assert.Equal(["ID", "Name"], db.Table("T2")!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(0, ReadObjectFlags(actualP2, "T2"));
            AssertNativeImageMatched("r-q88 drop-complex p2 (DROP COLUMN Tags2)", snaps["p2"], actualP2, allowOpenDeferredFree: true);

            // p2 -> p3: Close frees all 13 released pages on Page 1 (+1 on 0xE02)
            Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            p3Image = db.Image.Snapshot();
            Assert.Equal(c0 + 3u, ReadCommitCounter(p3Image));
            AssertNativeImageMatched("r-q88 drop-complex p3 (Close freeing released pages)", snaps["p3"], p3Image);
        }

        // Reopen p3 and verify SELECT * FROM T2 ORDER BY ID returns both rows cleanly.
        using (var reopened = new WritableSqlFixture((byte[])p3Image.Clone()))
        {
            Assert.Equal(["ID", "Name"], reopened.Table("T2")!.Columns.Select(c => c.Name).ToArray());
            List<object?[]> rows = RunSelectRows(reopened, "SELECT * FROM T2 ORDER BY ID");
            Assert.Equal(2, rows.Count);
            Assert.Equal([1L, "p1"], rows[0]);
            Assert.Equal([2L, "p2"], rows[1]);
        }

        // p3 -> p4-compact: CompactDatabase matches ACE p4-compact (46 pages) with 0 findings.
        CompactResult compacted = DatabaseCompactor.Compact(
            p3Image,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: ReadObjectDateUpdate(snaps["p4-compact"], "T2")),
            D);
        Assert.True(compacted.Succeeded, compacted.Detail);
        Assert.Equal(snaps["p4-compact"].Length, compacted.Image!.Length);
        AssertNativeImageMatched("r-q88 drop-complex p4-compact", snaps["p4-compact"], compacted.Image!);
    }

    [Fact]
    public void Calc_schema_change_calls_112_and_120_succeed_on_r_cplx_rebuild_fixture()
    {
        // evidence/r-cplx-rebuild/calc-schema-change (c1a2d8eff3.a1 calls 43, 62, 92, 112, 120)
        using var db = new WritableSqlFixture(CalcRebuildAccdbSha);

        SchemaWriter sw1 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome renA = sw1.RenameColumn(db.Workspace, new RenameColumnRequest("T", "A", "A2", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(renA.Succeeded, renA.Refused?.ToString() ?? renA.Accepted.Detail);
        db.OnSchemaPublished(renA.ExtentPages);

        Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN D", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C_text", db).Succeeded);

        // Call 112: append C_new ([A2]+1) on populated table with multiple broken calculated columns
        SchemaWriter sw2 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome addCNew = sw2.AddField(
            db.Workspace,
            new AddFieldRequest(
                "T",
                new NewField("C_new", NewFieldType.Long, Expression: "[A2]+1"),
                SchemaRoute.Dao,
                RuleBinder: new ExpressionRuleBinder(db.Context)),
            db.NowDateBits());
        Assert.True(addCNew.Succeeded, addCNew.Refused?.ToString() ?? addCNew.Accepted.Detail);
        db.OnSchemaPublished(addCNew.ExtentPages);

        TableDefinition tAfter = db.Table("T")!;
        Assert.Equal((byte)0x40, tAfter.Columns.Single(c => c.Name == "C_long").ExtendedFlags);
        Assert.Equal((byte)0xC0, tAfter.Columns.Single(c => c.Name == "C_double").ExtendedFlags);
        Assert.Equal((byte)0x40, tAfter.Columns.Single(c => c.Name == "C_div").ExtendedFlags);
        Assert.Equal((byte)0x40, tAfter.Columns.Single(c => c.Name == "C_bool").ExtendedFlags);
        Assert.Equal((byte)0x40, tAfter.Columns.Single(c => c.Name == "C_dec").ExtendedFlags);
        Assert.Equal((byte)0x40, tAfter.Columns.Single(c => c.Name == "C_iif").ExtendedFlags);
        Assert.Equal((byte)0xC0, tAfter.Columns.Single(c => c.Name == "C_new").ExtendedFlags);

        // Call 120: INSERT INTO T (A2, S) VALUES (1, 'new') succeeds; valid C_new=2, C_double=NULL.
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO T (A2, S) VALUES (1, 'new')", db);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        List<object?[]> rows = RunSelectRows(db, "SELECT ID, A2, S, C_double, C_new FROM T ORDER BY ID");
        Assert.Equal(5, rows.Count);
        Assert.Equal([5L, 1L, "new", null, 2L], rows[4]);
    }

    [Fact]
    public void Wave156_negative_boundaries_refuse_unrecorded_neighbours_honestly_with_zero_bytes_written()
    {
        // --- Target 1 negative boundaries ---
        Dictionary<string, byte[]> calcSnaps = ReadAllLabelSnapshots("r-q88-ready-gate", "calc-append-after-drop-and-broken-insert-accdb");

        // 1a. Exclusive session populated/after-drop calculated append -> NotModelled.CalculatedAppendExclusive, 0 B written.
        using (var exclCalc = new WritableSqlFixture((byte[])calcSnaps["p2"].Clone(), exclusive: true))
        {
            byte[] before = exclCalc.Image.Snapshot();
            SchemaOutcome r = exclCalc.OpenSchemaWriter(out _)!.AddField(
                exclCalc.Workspace,
                new AddFieldRequest("T", new NewField("C_new", NewFieldType.Long, Expression: "[A2]+1"), SchemaRoute.Dao, RuleBinder: new ExpressionRuleBinder(exclCalc.Context)),
                exclCalc.NowDateBits());
            Assert.False(r.Succeeded);
            Assert.Null(r.Refused?.Error);
            Assert.StartsWith("NotModelled.CalculatedAppendExclusive:", r.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, exclCalc.Image.Snapshot());
        }

        // 1b. Non-Long calculated append on populated table (Text / Memo) -> NotModelled.CalculatedAppendBackfillType, 0 B written.
        using (var sharedCalc = new WritableSqlFixture((byte[])calcSnaps["p2"].Clone()))
        {
            byte[] before = sharedCalc.Image.Snapshot();
            foreach (NewField f in new[]
            {
                new NewField("C_s", NewFieldType.Text, Size: 50, Expression: "[S] & 'x'"),
                new NewField("C_m", NewFieldType.Memo, Expression: "[S] & 'x'"),
            })
            {
                SchemaOutcome r = sharedCalc.OpenSchemaWriter(out _)!.AddField(
                    sharedCalc.Workspace,
                    new AddFieldRequest("T", f, SchemaRoute.Dao, RuleBinder: new ExpressionRuleBinder(sharedCalc.Context)),
                    sharedCalc.NowDateBits());
                Assert.False(r.Succeeded);
                Assert.Null(r.Refused?.Error);
                Assert.StartsWith("NotModelled.CalculatedAppendBackfillType:", r.Refused?.NotWritten, StringComparison.Ordinal);
                Assert.Equal(before, sharedCalc.Image.Snapshot());
            }

            // 1c. INSERT before C_long is invalidated (ExtendedFlags still 0xC0 at p2) still fails ACE 3883.
            ActionOutcome insAtP2 = ActionExecutor.Execute("INSERT INTO T (A2, S) VALUES (1, 'new')", sharedCalc);
            Assert.False(insAtP2.Succeeded);
            Assert.False(insAtP2.Failure!.IsNotModelled);
            Assert.Equal(3883, insAtP2.Failure.Number);
            Assert.Equal(before, sharedCalc.Image.Snapshot());

            // 1d. Non-calculated AddField after DROP COLUMN (MaxColumns > Columns.Count) stays refused, 0 B written.
            SchemaOutcome nonCalcAfterDrop = sharedCalc.OpenSchemaWriter(out _)!.AddField(
                sharedCalc.Workspace,
                new AddFieldRequest("T", new NewField("PlainNew", NewFieldType.Long), SchemaRoute.Dao),
                sharedCalc.NowDateBits());
            Assert.False(nonCalcAfterDrop.Succeeded);
            Assert.Null(nonCalcAfterDrop.Refused?.Error);
            Assert.Equal(before, sharedCalc.Image.Snapshot());
        }

        // 1e. UPDATE on a table with an invalidated (ExtendedFlags 0x40) calculated column -> NotModelled.UpdateInvalidatedCalculatedColumn, 0 B written.
        // 1f. Subsequent Fields.Append after restoring dependency A2 -> A on an invalidated (0x40) column -> NotModelled.RevalidatedCalculatedColumn, 0 B written.
        using (var p3Db = new WritableSqlFixture((byte[])calcSnaps["p3"].Clone()))
        {
            byte[] before = p3Db.Image.Snapshot();
            ActionOutcome upd = ActionExecutor.Execute("UPDATE T SET S = 'changed' WHERE ID = 1", p3Db);
            Assert.False(upd.Succeeded);
            Assert.True(upd.Failure!.IsNotModelled);
            Assert.Contains("NotModelled.UpdateInvalidatedCalculatedColumn", upd.Failure.Message, StringComparison.Ordinal);
            Assert.Equal(before, p3Db.Image.Snapshot());

            // Rename A2 back to A so C_long (ExtendedFlags 0x40) binds cleanly again; appending another calculated column must refuse honestly.
            SchemaOutcome restoreA = p3Db.OpenSchemaWriter(out _)!.RenameColumn(
                p3Db.Workspace,
                new RenameColumnRequest("T", "A2", "A", SchemaRoute.Dao),
                p3Db.NowDateBits());
            Assert.True(restoreA.Succeeded, restoreA.Refused?.ToString() ?? restoreA.Accepted.Detail);
            p3Db.OnSchemaPublished(restoreA.ExtentPages);
            byte[] beforeAppendRestored = p3Db.Image.Snapshot();
            SchemaOutcome appendRestored = p3Db.OpenSchemaWriter(out _)!.AddField(
                p3Db.Workspace,
                new AddFieldRequest("T", new NewField("C_after_restore", NewFieldType.Long, Expression: "[A]+2"), SchemaRoute.Dao, RuleBinder: new ExpressionRuleBinder(p3Db.Context)),
                p3Db.NowDateBits());
            Assert.False(appendRestored.Succeeded);
            Assert.Null(appendRestored.Refused?.Error);
            Assert.StartsWith("NotModelled.RevalidatedCalculatedColumn:", appendRestored.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(beforeAppendRestored, p3Db.Image.Snapshot());
        }

        // 1g. Empty-table calculated append referencing a broken calculated column -> NotModelled.CalculatedAppendBrokenDependency, 0 B written.
        using (var emptyBroken = new WritableSqlFixture((byte[])calcSnaps["p2"].Clone()))
        {
            Assert.True(ActionExecutor.Execute("DELETE FROM T", emptyBroken, DbFailOnError).Succeeded);
            byte[] beforeEmptyBroken = emptyBroken.Image.Snapshot();
            SchemaOutcome depBroken = emptyBroken.OpenSchemaWriter(out _)!.AddField(
                emptyBroken.Workspace,
                new AddFieldRequest("T", new NewField("C_chain_broken", NewFieldType.Long, Expression: "[C_long]+1"), SchemaRoute.Dao, RuleBinder: new ExpressionRuleBinder(emptyBroken.Context)),
                emptyBroken.NowDateBits());
            Assert.False(depBroken.Succeeded);
            Assert.Null(depBroken.Refused?.Error);
            Assert.StartsWith("NotModelled.CalculatedAppendBrokenDependency:", depBroken.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(beforeEmptyBroken, emptyBroken.Image.Snapshot());
        }

        // --- Target 2 negative boundaries ---
        Dictionary<string, byte[]> cxSnaps = ReadAllLabelSnapshots("r-q88-ready-gate", "ddl-drop-complex-empty-and-populated-accdb");

        // 2a. Non-trailing complex column (DROP COLUMN Tags2 while Extra is still trailing) -> NotModelled.DdlDropComplexColumn, 0 B written.
        // 2b. ADO route, DAO route, multi-column DROP COLUMN, BeginTrans -> NotModelled.DdlDropComplexColumn / BeginTrans refusal, 0 B written.
        using (var cxDb = new WritableSqlFixture((byte[])cxSnaps["p0"].Clone()))
        {
            byte[] before = cxDb.Image.Snapshot();

            ActionOutcome nonTrailing = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Tags2", cxDb);
            Assert.False(nonTrailing.Succeeded);
            Assert.True(nonTrailing.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.DdlDropComplexColumn", nonTrailing.Failure.NotModelled);
            Assert.Equal(before, cxDb.Image.Snapshot());

            ActionOutcome adoDrop = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", cxDb, source: ActionErrorSource.Ado);
            Assert.False(adoDrop.Succeeded);
            Assert.True(adoDrop.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.DdlDropComplexColumn", adoDrop.Failure.NotModelled);
            Assert.Equal(before, cxDb.Image.Snapshot());

            ActionOutcome multiDrop = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Name, Extra", cxDb);
            Assert.False(multiDrop.Succeeded);
            Assert.True(multiDrop.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.DdlDropComplexColumn", multiDrop.Failure.NotModelled);
            Assert.Equal(before, cxDb.Image.Snapshot());

            SchemaOutcome daoDrop = cxDb.OpenSchemaWriter(out _)!.AlterDropColumn(
                cxDb.Workspace,
                new AlterDropColumnRequest("T2", "Extra", SchemaRoute.Dao),
                cxDb.NowDateBits());
            Assert.False(daoDrop.Succeeded);
            Assert.Null(daoDrop.Refused?.Error);
            Assert.StartsWith("NotModelled.DdlDropComplexColumn:", daoDrop.Refused?.NotWritten, StringComparison.Ordinal);
            Assert.Equal(before, cxDb.Image.Snapshot());

            cxDb.Workspace.BeginTrans();
            ActionOutcome inTxn = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", cxDb);
            Assert.False(inTxn.Succeeded);
            Assert.True(inTxn.Failure!.IsNotModelled);
            cxDb.Workspace.Rollback();
            Assert.Equal(before, cxDb.Image.Snapshot());
        }

        // 2c. Exclusive session DROP COLUMN on complex column -> NotModelled.DdlDropComplexColumn, 0 B written.
        using (var exclCx = new WritableSqlFixture((byte[])cxSnaps["p0"].Clone(), exclusive: true))
        {
            byte[] before = exclCx.Image.Snapshot();
            ActionOutcome exclDrop = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", exclCx);
            Assert.False(exclDrop.Succeeded);
            Assert.True(exclDrop.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.DdlDropComplexColumn", exclDrop.Failure.NotModelled);
            Assert.Equal(before, exclCx.Image.Snapshot());
        }

        // 2d. Attachment (101) complex column DROP COLUMN -> NotModelled.DdlDropComplexColumn, 0 B written.
        using (var attDb = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TA (ID COUNTER CONSTRAINT PK_TA PRIMARY KEY, Title TEXT(20))", attDb, DbFailOnError).Succeeded);
            SchemaOutcome addAtt = attDb.OpenSchemaWriter(out _)!.AddField(
                attDb.Workspace,
                new AddFieldRequest("TA", new NewField("Files", NewFieldType.Attachment), SchemaRoute.Dao),
                attDb.NowDateBits());
            Assert.True(addAtt.Succeeded, addAtt.Refused?.ToString() ?? addAtt.Accepted.Detail);
            attDb.OnSchemaPublished(addAtt.ExtentPages);
            if (attDb.Workspace.TryPeekDeferredCatalogCommit(attDb.Cache, out _))
            {
                Assert.Equal(MutationOpen.None, attDb.Workspace.FlushDeferredCatalogCommit(attDb.Cache).Open);
            }
            byte[] beforeAtt = attDb.Image.Snapshot();
            ActionOutcome dropAtt = ActionExecutor.Execute("ALTER TABLE TA DROP COLUMN Files", attDb);
            Assert.False(dropAtt.Succeeded);
            Assert.True(dropAtt.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.DdlDropComplexColumn", dropAtt.Failure.NotModelled);
            Assert.Equal(beforeAtt, attDb.Image.Snapshot());
        }
    }

    private static List<object?[]> RunSelectRows(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        using SelectCursor cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail)!;
        Assert.Null(openFail);
        List<object?[]> rows = [];
        for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            object?[] row = new object?[plan!.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = ToClr(v);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static object? ToClr(in NativeVariant v) => v.Type switch
    {
        VarType.Null or VarType.Empty => null,
        VarType.Bool => (short)v.Int64 != 0,
        VarType.UI1 => (long)(byte)v.Int64,
        VarType.I2 => (long)(short)v.Int64,
        VarType.I4 => (long)(int)v.Int64,
        VarType.I8 => v.Int64,
        VarType.R8 => v.Double,
        VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
        _ => v.Type.ToString(),
    };

    private static uint ReadCommitCounter(byte[] image) =>
        BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(0xE02, 2));

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage, bool allowOpenDeferredFree = false)
    {
        NativeImageInspectionOptions? options = allowOpenDeferredFree
            ? new NativeImageInspectionOptions { AllowDeferredGlobalFreeOnOpenDatabase = true }
            : null;
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D, options: options);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.Ordinal))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static int ReadObjectFlags(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.Entries.Single(e => e.Type == 1 && string.Equals(e.Name, objectName, StringComparison.Ordinal));
        return entry.Flags;
    }
}
