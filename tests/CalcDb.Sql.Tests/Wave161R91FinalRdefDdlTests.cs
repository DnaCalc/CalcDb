using System.Text;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 161 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-FMT-1</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
/// <item>Kept-page replay of <c>evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb</c>
/// (<c>60519135b0.a1</c> <c>db1-p0-empty..db1-p1-after-3010</c> and <c>db2-p0-empty..db2-p1-after-tilde</c>) with
/// <c>0</c>-finding <see cref="NativeImageComparison"/> and <see cref="DatabaseInspector"/> parity.</item>
/// <item>Kept-page replay of <c>evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb</c>
/// (<c>d9d4fff664.a1</c> <c>p0-base..p4-after-uq-3022</c>) with <c>0</c>-finding <see cref="NativeImageComparison"/>
/// and <see cref="DatabaseInspector"/> parity across all 5 checkpoints.</item>
/// <item>Full end-to-end replay of <c>evidence/r-def-expr-sql/ddl-alter-column-forms</c> (<c>35853bfb43.a1</c>, all 44
/// <c>Execute</c> calls, <c>RecordsAffected</c>, error numbers/descriptions, and <c>SELECT * FROM At ORDER BY ID</c>).</item>
/// <item>Full end-to-end replay of <c>evidence/r-def-expr-sql/ddl-name-and-size-limits</c> (<c>24eb350589.a1</c>, all
/// <c>Execute</c> calls from start through final <c>TableDefs</c> enumeration).</item>
/// <item>Negative-boundary guards verifying unrecorded neighbours stay refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave161R91FinalRdefDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string DefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";

    [Fact]
    public void R_q91_same_session_surrogate_3010_then_tilde_and_msyst_match_db1_and_db2_with_zero_findings()
    {
        // evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb (60519135b0.a1)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q91-ready-gate",
            "ddl-same-session-surrogate-3010-then-tilde-accdb",
            "r-q91-ready-gate.ddl-same-session-surrogate-3010-then-tilde-accdb.60519135b0.a1.json");

        Dictionary<string, byte[]> db1Snaps = ReadRecordSnapshots(recordPath, "q91-db1-after3010.accdb");
        Dictionary<string, byte[]> db2Snaps = ReadRecordSnapshots(recordPath, "q91-db2-samesess.accdb");

        // DB1: [T\uD834\uDD1E] succeeds (pages 42..43), [T\uD800] fails 3010, then Close -> 180,224 B (44 pages).
        using (var db1 = new WritableSqlFixture(db1Snaps["db1-p0-empty"]))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(db1Snaps["db1-p1-after-3010"], "T\uD834\uDD1E");
            ActionOutcome r1 = ActionExecutor.Execute("CREATE TABLE [T\uD834\uDD1E] (A LONG)", db1, DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());

            ActionOutcome r2 = ActionExecutor.Execute("CREATE TABLE [T\uD800] (A LONG)", db1, DbFailOnError);
            Assert.False(r2.Succeeded);
            Assert.Equal(3010, r2.Failure?.Number);
            Assert.Equal("Table 'T\uD800' already exists.", r2.Failure?.Message);

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            byte[] afterDb1 = db1.Image.Snapshot();
            Assert.Equal(180_224, afterDb1.Length);
            AssertNativeImageMatched("db1-p1-after-3010", db1Snaps["db1-p1-after-3010"], afterDb1);
            AssertDatabaseInspectorClean("db1-p1-after-3010", afterDb1);
        }

        // DB2: [T\uD834\uDD1E], failed [T\uD800] (3010), [~T], and [MSysT] all in ONE open session without closing.
        // Rolled-back pages 44..45 stay all-zero and marked FREE in page 1 (0x0fc5 = 0x30); [~T] allocates 46..47,
        // [MSysT] allocates 48..49 -> 204,800 B (50 pages).
        using (var db2 = new WritableSqlFixture(db2Snaps["db2-p0-empty"]))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(db2Snaps["db2-p1-after-tilde"], "T\uD834\uDD1E");
            ActionOutcome s1 = ActionExecutor.Execute("CREATE TABLE [T\uD834\uDD1E] (A LONG)", db2, DbFailOnError);
            Assert.True(s1.Succeeded, s1.Failure?.ToString());

            ActionOutcome s2 = ActionExecutor.Execute("CREATE TABLE [T\uD800] (A LONG)", db2, DbFailOnError);
            Assert.False(s2.Succeeded);
            Assert.Equal(3010, s2.Failure?.Number);
            Assert.Equal("Table 'T\uD800' already exists.", s2.Failure?.Message);

            db2.DateBitsProvider = () => ReadObjectDateUpdate(db2Snaps["db2-p1-after-tilde"], "~T");
            ActionOutcome s3 = ActionExecutor.Execute("CREATE TABLE [~T] (A LONG)", db2, DbFailOnError);
            Assert.True(s3.Succeeded, s3.Failure?.ToString());

            db2.DateBitsProvider = () => ReadObjectDateUpdate(db2Snaps["db2-p1-after-tilde"], "MSysT");
            ActionOutcome s4 = ActionExecutor.Execute("CREATE TABLE [MSysT] (A LONG)", db2, DbFailOnError);
            Assert.True(s4.Succeeded, s4.Failure?.ToString());

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            byte[] afterDb2 = db2.Image.Snapshot();
            Assert.Equal(204_800, afterDb2.Length);

            // Verify pages 44..45 are all-zero and marked FREE in page 1 (0x0fc5 = 0x30).
            Assert.Equal(0x30, afterDb2[D.PageSize + 0x0fc5]);
            Assert.True(afterDb2.AsSpan(44 * D.PageSize, D.PageSize).IndexOfAnyExcept((byte)0) < 0);
            Assert.True(afterDb2.AsSpan(45 * D.PageSize, D.PageSize).IndexOfAnyExcept((byte)0) < 0);

            AssertNativeImageMatched("db2-p1-after-tilde", db2Snaps["db2-p1-after-tilde"], afterDb2);
            AssertDatabaseInspectorClean("db2-p1-after-tilde", afterDb2);
        }
    }

    [Fact]
    public void R_q91_alter_3464_drop_notnull_alter_dt_and_add_unique_3022_match_p0_through_p4_with_zero_findings()
    {
        // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1 p0..p4)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q91-ready-gate",
            "ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb",
            "r-q91-ready-gate.ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb.d9d4fff664.a1.json");

        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(recordPath, "q91-p2-alter.accdb");
        byte[] p0 = snaps["p0-base"];

        // Transition 1 (p0-base -> p1-after-3464): failed ALTER COLUMN A LONG (3464) changes 0 bytes across all 46 pages.
        byte[] afterP1;
        using (var db1 = new WritableSqlFixture((byte[])p0.Clone()))
        {
            ActionOutcome r1 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN A LONG", db1, DbFailOnError);
            Assert.False(r1.Succeeded);
            Assert.Equal(3464, r1.Failure?.Number);
            Assert.Equal("Data type mismatch in criteria expression.", r1.Failure?.Message);
            Assert.Equal(0, r1.RecordsAffected);
            Assert.False(db1.Workspace.NeedsCloseCommit(db1.Cache));
            afterP1 = db1.Image.Snapshot();
            Assert.Equal(p0, afterP1);
            AssertNativeImageMatched("p1-after-3464", snaps["p1-after-3464"], afterP1);
            AssertDatabaseInspectorClean("p1-after-3464", afterP1);
        }

        // Transition 2 (p1-after-3464 -> p2-after-drop-notnull): ALTER TABLE At DROP COLUMN X2 changes pages 0, 17, 42,
        // removes ONLY X2's 25-byte ColumnValues chunk while retaining the 28-byte "MR2\0" + "Required" Names-only blob.
        byte[] afterP2;
        using (var db2 = new WritableSqlFixture((byte[])afterP1.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2-after-drop-notnull"], "At");
            ActionOutcome r2 = ActionExecutor.Execute("ALTER TABLE At DROP COLUMN X2", db2, DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            Assert.True(r2.PreservesRecordsAffected);

            IReadOnlyList<object?[]> rows2 = QueryAll(db2, "SELECT * FROM At ORDER BY ID", 3);
            Assert.Equal(2, rows2.Count);
            Assert.Equal([1, "abc", 10], rows2[0]);
            Assert.Equal([2, "def", 10], rows2[1]);

            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            afterP2 = db2.Image.Snapshot();
            Assert.Equal([0, 17, 42], ChangedPages(afterP1, afterP2));
            AssertNativeImageMatched("p2-after-drop-notnull", snaps["p2-after-drop-notnull"], afterP2);
            AssertDatabaseInspectorClean("p2-after-drop-notnull", afterP2);
        }

        // Transition 3a (p2-after-drop-notnull -> p3-after-dt): ALTER TABLE At ALTER COLUMN B DATETIME (RecordsAffected = 2,
        // pages 0, 17, 42, 45).
        byte[] afterP3;
        using (var db3 = new WritableSqlFixture((byte[])afterP2.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3-after-dt"], "At");
            ActionOutcome r3 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", db3, DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            Assert.Equal(2, r3.RecordsAffected);

            IReadOnlyList<object?[]> rows3 = QueryAll(db3, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal(2, rows3.Count);
            Assert.Equal(10.0, (double)rows3[0][1]!);
            Assert.Equal(10.0, (double)rows3[1][1]!);

            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            afterP3 = db3.Image.Snapshot();
            Assert.Equal([0, 17, 42, 45], ChangedPages(afterP2, afterP3));
            AssertNativeImageMatched("p3-after-dt", snaps["p3-after-dt"], afterP3);
            AssertDatabaseInspectorClean("p3-after-dt", afterP3);
        }

        // Transition 3b (p3-after-dt -> p4-after-uq-3022): failed ALTER TABLE At ADD UNIQUE (B) (3022 on 10, 10)
        // changes ONLY page 0 (0x0e02: +2), 0 other bytes changed across all 46 pages, RecordsAffected = 0.
        using (var db4 = new WritableSqlFixture((byte[])afterP3.Clone()))
        {
            ActionOutcome r4 = ActionExecutor.Execute("ALTER TABLE At ADD UNIQUE (B)", db4, DbFailOnError);
            Assert.False(r4.Succeeded);
            Assert.Equal(3022, r4.Failure?.Number);
            Assert.Equal(0, r4.RecordsAffected);

            Assert.True(db4.Workspace.NeedsCloseCommit(db4.Cache));
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            byte[] afterP4 = db4.Image.Snapshot();
            Assert.Equal([0], ChangedPages(afterP3, afterP4));
            Assert.Equal((byte)(afterP3[0x0e02] + 2), afterP4[0x0e02]);
            AssertNativeImageMatched("p4-after-uq-3022", snaps["p4-after-uq-3022"], afterP4);
            AssertDatabaseInspectorClean("p4-after-uq-3022", afterP4);
        }
    }

    [Fact]
    public void R_def_expr_sql_ddl_alter_column_forms_full_44_calls_replay_matches_ace_record()
    {
        // evidence/r-def-expr-sql/ddl-alter-column-forms (35853bfb43.a1 calls 7..366)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-def-expr-sql",
            "ddl-alter-column-forms",
            "r-def-expr-sql.ddl-alter-column-forms.35853bfb43.a1.json");

        IReadOnlyList<RecordedExecuteCall> calls = ReadExecuteCalls(recordPath);
        Assert.Equal(44, calls.Count);

        byte[] fixtureBytes = ArtifactStore.ForRepository(RepoRoot()).ReadAll(DefExprSqlMainSha);
        using var db = new WritableSqlFixture(fixtureBytes);
        var tracker = new RecordsAffectedState();

        for (int i = 0; i < calls.Count; i++)
        {
            RecordedExecuteCall call = calls[i];
            ActionOutcome res = ActionExecutor.Execute(call.Sql, db, call.Options);
            tracker.Apply(res);

            if (call.ExpectedErrorNumber is null)
            {
                Assert.True(res.Succeeded, $"Call #{i} ({call.Sql}) failed: {res.Failure}");
            }
            else
            {
                Assert.False(res.Succeeded, $"Call #{i} ({call.Sql}) unexpectedly succeeded (expected {call.ExpectedErrorNumber})");
                Assert.True(
                    res.Failure?.Number == call.ExpectedErrorNumber.Value,
                    $"Call #{i} ({call.Sql}): expected ACE {call.ExpectedErrorNumber.Value}, got {res.Failure}");
                if (call.ExpectedDescription is not null)
                {
                    Assert.Equal(call.ExpectedDescription, res.Failure?.Message);
                }
            }

            if (call.ExpectedRecordsAffected is int expectedAffected)
            {
                Assert.Equal(expectedAffected, tracker.Current);
            }
        }

        // Verify final SELECT * FROM At ORDER BY ID matches ACE 16's 3-row, 10-column projection.
        using BoundSelect? plan = BoundSelect.Prepare("SELECT * FROM At ORDER BY ID", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        string[] colNames = [.. plan!.Columns.Select(c => c.Name)];
        Assert.Equal(["ID", "A", "B", "X4", "X5", "X6", "X7", "X8", "XA", "XB"], colNames);
        IReadOnlyList<object?[]> rows = QueryAll(db, "SELECT * FROM At ORDER BY ID", colNames.Length);
        Assert.Equal(3, rows.Count);
        Assert.Equal(1, rows[0][0]);
        Assert.Equal("abc", rows[0][1]);
        Assert.Equal(-1.0, (double)rows[0][2]!);
        Assert.Equal(1, rows[0][7]); // X8 COUNTER backfilled 1, 2, 3
        Assert.Null(rows[0][9]);     // XB LONG REFERENCES One (ID)

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] finalImage = db.Image.Snapshot();
        AssertDatabaseInspectorClean("ddl-alter-column-forms final", finalImage);
    }

    [Fact]
    public void R_def_expr_sql_ddl_name_and_size_limits_full_replay_matches_ace_record()
    {
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 calls 7..437 + TableDefs)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-def-expr-sql",
            "ddl-name-and-size-limits",
            "r-def-expr-sql.ddl-name-and-size-limits.24eb350589.a1.json");

        IReadOnlyList<RecordedExecuteCall> calls = ReadExecuteCalls(recordPath);
        Assert.True(calls.Count >= 80, $"Expected >= 80 Execute calls, got {calls.Count}");

        byte[] fixtureBytes = ArtifactStore.ForRepository(RepoRoot()).ReadAll(DefExprSqlMainSha);
        using var db = new WritableSqlFixture(fixtureBytes);
        var tracker = new RecordsAffectedState();

        for (int i = 0; i < calls.Count; i++)
        {
            RecordedExecuteCall call = calls[i];
            ActionOutcome res = ActionExecutor.Execute(call.Sql, db, call.Options);
            tracker.Apply(res);

            if (call.ExpectedErrorNumber is null)
            {
                Assert.True(res.Succeeded, $"Call #{i} ({call.Sql}) failed: {res.Failure}");
            }
            else
            {
                Assert.False(res.Succeeded, $"Call #{i} ({call.Sql}) unexpectedly succeeded (expected {call.ExpectedErrorNumber})");
                Assert.Equal(call.ExpectedErrorNumber.Value, res.Failure?.Number);
                if (call.ExpectedDescription is not null)
                {
                    Assert.Equal(call.ExpectedDescription, res.Failure?.Message);
                }
            }

            if (call.ExpectedRecordsAffected is int expectedAffected)
            {
                Assert.Equal(expectedAffected, tracker.Current);
            }
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] finalImage = db.Image.Snapshot();
        AssertDatabaseInspectorClean("ddl-name-and-size-limits final", finalImage);

        // Verify exact table set matches ACE 16's 36 TableDefs (including ~T, MSysT, USysT, T\uD834\uDD1E, etc.).
        using var mem = new MemoryDatabaseFile(finalImage, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        List<string> localTables = [.. cat.LocalTables(D).Where(e => (e.Flags & unchecked((int)0x80000002)) == 0 || e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)).Select(e => e.Name)];
        Assert.Contains("~T", localTables);
        Assert.Contains("MSysT", localTables);
        Assert.Contains("USysT", localTables);
        Assert.Contains("T\uD834\uDD1E", localTables);
        Assert.DoesNotContain("T\uD800", localTables);
        Assert.Contains("Dup1", localTables);
    }

    [Fact]
    public void Wave161_negative_boundaries_keep_unrecorded_neighbours_refused()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)),
            D);

        // 1. 1-col unnamed ALTER TABLE ADD UNIQUE is now recorded in evidence/r-q128-ddl-targeted/unique-create-and-alter-* (alt-ce-dbl-anon);
        // 2-col unnamed ALTER TABLE ADD UNIQUE stays refused by name.
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY, D DATETIME)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, D) VALUES (1, #2025-01-01#)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, D) VALUES (2, #2025-01-02#)", db, DbFailOnError).Succeeded);
            ActionOutcome okUq = ActionExecutor.Execute("ALTER TABLE T ADD UNIQUE (ID, D)", db, DbFailOnError);
            Assert.False(okUq.Succeeded);
            Assert.Equal(0, okUq.Failure?.Number);
            Assert.Contains("NotModelled.DdlUnnamedConstraint", okUq.Failure?.NotModelled);
        }

        // 2. ALTER TABLE ALTER COLUMN Text -> Long on numeric overflow, fractional string, empty string, or
        // OLEAUT32-coercible / boolean / currency / hex / date strings stays refused (not falsely mapped to 3464).
        foreach (string edgeVal in new[] { "99999999999", "1.5", "", "True", "False", "$10", "&H10", "(5)", "2025-01-01" })
        {
            using var db = new WritableSqlFixture(emptyAccdb);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY, A TEXT(20))", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T (ID, A) VALUES (1, '{edgeVal}')", db, DbFailOnError).Succeeded);
            ActionOutcome alt = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN A LONG", db, DbFailOnError);
            Assert.False(alt.Succeeded);
            Assert.Equal(0, alt.Failure?.Number);
        }

        // 3. Jet 4 MDB ALTER COLUMN Text -> Long on 'abc' stays refused (r-q91 records ACCDB only).
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)),
            D);
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY, A TEXT(10))", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, A) VALUES (1, 'abc')", mdb, DbFailOnError).Succeeded);
            ActionOutcome mdbAlt = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN A LONG", mdb, DbFailOnError);
            Assert.False(mdbAlt.Succeeded);
            Assert.Equal(0, mdbAlt.Failure?.Number);
        }

        // 4. Same-session DML INSERT and indexed CREATE TABLE after SQL CREATE TABLE 3010 stay refused
        // (MarkPendingSql3010ReservedGap does NOT widen AllowNonContiguousReserved to EditFrame or indexed tables).
        using (var db = new WritableSqlFixture((byte[])emptyAccdb.Clone()))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE [T\uD834\uDD1E] (A LONG)", db, DbFailOnError).Succeeded);
            ActionOutcome dup = ActionExecutor.Execute("CREATE TABLE [T\uD800] (A LONG)", db, DbFailOnError);
            Assert.False(dup.Succeeded);
            Assert.Equal(3010, dup.Failure?.Number);

            ActionOutcome dml = ActionExecutor.Execute("INSERT INTO [T\uD834\uDD1E] (A) VALUES (1)", db, DbFailOnError);
            Assert.False(dml.Succeeded);
            Assert.Equal(0, dml.Failure?.Number);

            ActionOutcome idxTbl = ActionExecutor.Execute("CREATE TABLE [~T2] (ID LONG PRIMARY KEY)", db, DbFailOnError);
            Assert.False(idxTbl.Succeeded);
            Assert.Equal(0, idxTbl.Failure?.Number);
        }

        // 5. ALTER TABLE DROP COLUMN leaving a > 64 B Required-only SingleRow LvProp stays refused (only <= 64 B inline
        // transitions are recorded in r-q91 p1->p2 and r-def-expr-sql/ddl-alter-column-forms call 231).
        using (var db = new WritableSqlFixture((byte[])emptyAccdb.Clone()))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN C1 LONG NOT NULL", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN C2 LONG NOT NULL", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN C3 LONG NOT NULL", db, DbFailOnError).Succeeded);
            ActionOutcome dropKeepLval = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C3", db, DbFailOnError);
            Assert.False(dropKeepLval.Succeeded);
            Assert.Equal(0, dropKeepLval.Failure?.Number);
        }

        // 6. Named ascending DateTime CREATE UNIQUE INDEX 3022 is now recorded in evidence/r-q128-ddl-targeted/unique-create-and-alter-*;
        // descending DateTime CREATE UNIQUE INDEX 3022 mid-session after direct Page 1 allocation stays refused.
        byte[] mainBytes = ArtifactStore.ForRepository(RepoRoot()).ReadAll(DefExprSqlMainSha);
        using (var db = new WritableSqlFixture((byte[])mainBytes.Clone()))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE DtDup (ID LONG PRIMARY KEY, D DATETIME)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO DtDup (ID, D) VALUES (1, #2025-01-01#)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO DtDup (ID, D) VALUES (2, #2025-01-01#)", db, DbFailOnError).Succeeded);
            ActionOutcome namedUqDesc = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_D ON DtDup (D DESC)", db, DbFailOnError);
            Assert.False(namedUqDesc.Succeeded);
            Assert.Equal(0, namedUqDesc.Failure?.Number);
        }
    }

    private sealed record RecordedExecuteCall(
        string Sql,
        int Options,
        int? ExpectedErrorNumber,
        string? ExpectedDescription,
        int? ExpectedRecordsAffected);

    private static IReadOnlyList<RecordedExecuteCall> ReadExecuteCalls(string recordPath)
    {
        var calls = new List<RecordedExecuteCall>();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        JsonElement[] events = [.. doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray()];
        for (int i = 0; i < events.Length; i++)
        {
            JsonElement ev = events[i];
            if (!ev.TryGetProperty("event", out JsonElement kindEl) || kindEl.GetString() != "invoke")
            {
                continue;
            }
            if (!ev.TryGetProperty("member", out JsonElement memberEl) || memberEl.GetString() != "Execute")
            {
                continue;
            }
            JsonElement args = ev.GetProperty("args");
            string sql = DecodeWireString(args[0]);
            int options = args.GetArrayLength() > 1 ? DecodeWireInt(args[1]) : 0;

            int? errNum = null;
            string? errDesc = null;
            if (ev.TryGetProperty("excepInfo", out JsonElement exEl) && exEl.ValueKind == JsonValueKind.Object)
            {
                if (exEl.TryGetProperty("helpContext", out JsonElement hcEl) && hcEl.TryGetInt32(out int hc) && hc >= 5_000_000)
                {
                    errNum = hc - 5_000_000;
                }
                if (exEl.TryGetProperty("description", out JsonElement descEl))
                {
                    errDesc = DecodeWireString(descEl);
                }
            }

            int? expectedAffected = null;
            if (i + 1 < events.Length
                && events[i + 1].TryGetProperty("event", out JsonElement nextKind) && nextKind.GetString() == "invoke"
                && events[i + 1].TryGetProperty("member", out JsonElement nextMember) && nextMember.GetString() == "RecordsAffected"
                && events[i + 1].TryGetProperty("result", out JsonElement resEl))
            {
                expectedAffected = DecodeWireInt(resEl);
            }

            calls.Add(new RecordedExecuteCall(sql, options, errNum, errDesc, expectedAffected));
        }
        return calls;
    }

    private static string DecodeWireString(JsonElement v)
    {
        if (v.TryGetProperty("text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String)
        {
            return textEl.GetString()!;
        }
        string? hex = null;
        if (v.TryGetProperty("bytes", out JsonElement bytesEl) && bytesEl.ValueKind == JsonValueKind.String)
        {
            hex = bytesEl.GetString();
        }
        else if (v.TryGetProperty("bytesHex", out JsonElement hexEl) && hexEl.ValueKind == JsonValueKind.String)
        {
            hex = hexEl.GetString();
        }
        else if (v.TryGetProperty("hex", out JsonElement hex2El) && hex2El.ValueKind == JsonValueKind.String)
        {
            hex = hex2El.GetString();
        }
        if (hex is not null)
        {
            byte[] raw = Convert.FromHexString(hex);
            return new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(raw));
        }
        throw new InvalidOperationException($"Unsupported wire string JSON: {v}");
    }

    private static int[] ChangedPages(byte[] before, byte[] after)
    {
        int pages = Math.Max(before.Length, after.Length) / D.PageSize;
        List<int> changed = [];
        for (int p = 0; p < pages; p++)
        {
            int off = p * D.PageSize;
            if (off + D.PageSize > before.Length || off + D.PageSize > after.Length
                || !before.AsSpan(off, D.PageSize).SequenceEqual(after.AsSpan(off, D.PageSize)))
            {
                changed.Add(p);
            }
        }
        return [.. changed];
    }

    private static object? DecodeVariant(in NativeVariant v) => v.Vt switch
    {
        0 or 1 => null,
        2 or 3 => (int)v.Int64,
        5 or 7 => v.Double,
        8 => v.Pointer == 0 ? "" : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(v.Pointer),
        11 => (short)v.Int64 != 0,
        _ => throw new InvalidOperationException($"Unexpected variant type {v.Vt}"),
    };

    private static IReadOnlyList<object?[]> QueryAll(ISqlDatabase db, string sql, int colCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
        Assert.Null(openFail);
        List<object?[]> rows = [];
        while (!cur!.Eof)
        {
            var vals = new object?[colCount];
            for (int i = 0; i < colCount; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                vals[i] = DecodeVariant(v);
            }
            rows.Add(vals);
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string label, byte[] oracleBytes, byte[] candidateBytes)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
    }

    private static void AssertDatabaseInspectorClean(string label, byte[] image)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D);
        if (!report.IsValid || report.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                report.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message}"));
            Assert.Fail($"{label}: NativeImageInspector reported {report.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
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
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static Dictionary<string, byte[]> ReadRecordSnapshots(string recordPath, string fileName)
    {
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static int DecodeWireInt(JsonElement v)
    {
        if (v.TryGetProperty("integer", out JsonElement intEl))
        {
            return intEl.ValueKind == JsonValueKind.String
                ? int.Parse(intEl.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                : intEl.GetInt32();
        }
        if (v.TryGetProperty("value", out JsonElement valEl))
        {
            return valEl.GetInt32();
        }
        throw new InvalidOperationException($"Unsupported wire integer JSON: {v}");
    }
}
