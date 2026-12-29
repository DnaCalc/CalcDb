using System.IO.Compression;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 175 Track 1 (<c>PAR-ORDER</c>, <c>R-TXN-1</c>, <c>R-CAT-1</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>2-way self-comma-join <c>INSERT ... SELECT</c> right-to-left iteration order (<c>b</c> outer, <c>a</c> inner)
/// verified row-for-row and via <see cref="NativeImageComparison"/> (<c>0</c> findings) against kept ACCDB snapshot
/// <c>p1b-after-insert-allocnew</c> in
/// <c>evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb</c> (<c>9e5d6c7653.a1</c> calls 108..122).</item>
/// <item>Shared ACCDB ADO depth-1 <c>ALTER TABLE ADD COLUMN</c> nullable <c>TEXT(N)</c> (including LVAL-bearing tables
/// with <c>LongValueMaps.Count &gt; 0</c>) and same-session second <c>BeginTrans</c> <c>CREATE TABLE</c> + <c>INSERT</c> +
/// <c>ALTER TABLE</c> + <c>CommitTrans</c> after a first rolled-back <c>BeginTrans</c>, verified against
/// <c>evidence/r-oledb-odbc/txn-ddl-rollback</c> (<c>a6ef84f627.a1</c> 72-&gt;78 pages and <c>b6e0df0330.a1</c> 78-&gt;84 pages)
/// and <c>evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb</c> (<c>d02599cf7d.a1</c> calls 82..102).</item>
/// <item>Negative-boundary tests verifying unrecorded neighbours keep refusing by name.</item>
/// </list>
/// </summary>
public sealed class Wave175TwoWayJoinAndAdoTxnDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string ROledbOdbcAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string ROledbOdbcV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";

    // =========================================================================
    // 1. 2-way self-comma-join INSERT ... SELECT row order (r-q95 calls 108 & 111)
    // =========================================================================

    [Fact]
    public void R_q95_partB_two_way_comma_join_insert_select_matches_ace_row_order_and_kept_pages()
    {
        // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 108..123;
        // hbb2 = p1b-after-create-allocnew -> hbb3 = p1b-after-insert-allocnew, 280 pages).
        byte[] beforeInsert = ReadHandleBytes("r-q95-ready-gate", "btree-split-inner-and-interior-free-allocator-accdb", "hbb2");
        byte[] oracleAfter = ReadHandleBytes("r-q95-ready-gate", "btree-split-inner-and-interior-free-allocator-accdb", "hbb3");

        byte[] actual;
        using (var db = new WritableSqlFixture((byte[])beforeInsert.Clone()))
        {
            // Call 108: 2-way self-comma-join without ORDER BY.
            ActionOutcome ins1 = ActionExecutor.Execute(
                "INSERT INTO AllocNew (Id, V) SELECT a.N * 10 + b.N + 1, (a.N * 10 + b.N) * 10 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 20",
                db,
                DbFailOnError);
            Assert.True(ins1.Succeeded, $"call 108 failed: {ins1.Failure}");
            Assert.Equal(20, ins1.RecordsAffected);

            // Call 110: CREATE TABLE AllocNew2.
            ActionOutcome ct2 = ActionExecutor.Execute(
                "CREATE TABLE AllocNew2 (Id LONG CONSTRAINT PK_AllocNew2 PRIMARY KEY, Pad TEXT(255))",
                db,
                DbFailOnError);
            Assert.True(ct2.Succeeded, $"call 110 failed: {ct2.Failure}");

            // Call 111: 2-way self-comma-join without ORDER BY.
            ActionOutcome ins2 = ActionExecutor.Execute(
                "INSERT INTO AllocNew2 (Id, Pad) SELECT a.N * 10 + b.N + 1, String(250, ChrW(8364)) FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 30",
                db,
                DbFailOnError);
            Assert.True(ins2.Succeeded, $"call 111 failed: {ins2.Failure}");
            Assert.Equal(30, ins2.RecordsAffected);

            // Calls 113..119: SELECT COUNT(*) FROM AllocNew (= 20) & SELECT Id, V FROM Tail (= 1, 999).
            Assert.Equal("20", db.ReadSelect("SELECT COUNT(*) FROM AllocNew")[0][0].Integer);
            List<CapturedValue[]> tailRows = db.ReadSelect("SELECT Id, V FROM Tail");
            Assert.Single(tailRows);
            Assert.Equal("1", tailRows[0][0].Integer);
            Assert.Equal("999", tailRows[0][1].Integer);

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        Assert.Equal(oracleAfter.Length, actual.Length);
        Assert.Empty(Inspector.Inspect(actual, D).Problems);

        // Verify exact right-to-left (b outer, a inner) row order on AllocNew (1,11,2,12,...,10,20)
        // and AllocNew2 (1,11,21,2,12,22,...,10,20,30) matches ACE 16's kept snapshot row-for-row.
        AssertExactTableRowsMatch("AllocNew", oracleAfter, actual, "AllocNew");
        AssertExactTableRowsMatch("AllocNew2", oracleAfter, actual, "AllocNew2");

        List<(RowId Root, object?[] Values)> allocNewRows = ScanTableRows(actual, "AllocNew");
        Assert.Equal(20, allocNewRows.Count);
        int idx = 0;
        for (int b = 0; b <= 9; b++)
        {
            for (int a = 0; a < 2; a++)
            {
                Assert.Equal((long)((a * 10) + b + 1), allocNewRows[idx++].Values[0]);
            }
        }

        List<(RowId Root, object?[] Values)> allocNew2Rows = ScanTableRows(actual, "AllocNew2");
        Assert.Equal(30, allocNew2Rows.Count);
        idx = 0;
        for (int b = 0; b <= 9; b++)
        {
            for (int a = 0; a < 3; a++)
            {
                Assert.Equal((long)((a * 10) + b + 1), allocNew2Rows[idx++].Values[0]);
            }
        }

        AssertNativeImageMatched("r-q95 p1b-after-insert-allocnew", oracleAfter, actual);
    }

    [Fact]
    public void Two_way_comma_join_unrecorded_neighbours_refuse_as_NotModelled_RowOrder()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty);
        ExecSqlOk(db, "CREATE TABLE D (N LONG CONSTRAINT PK_D PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D2 (N LONG CONSTRAINT PK_D2 PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE DUnidx (N LONG)");
        ExecSqlOk(db, "CREATE TABLE DOut (N LONG CONSTRAINT PK_DOut PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D11 (N LONG CONSTRAINT PK_D11 PRIMARY KEY)");
        for (int n = 0; n <= 9; n++)
        {
            ExecSqlOk(db, $"INSERT INTO D VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO D2 VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO DUnidx VALUES ({n})");
            ExecSqlOk(db, $"INSERT INTO D11 VALUES ({n})");
        }
        ExecSqlOk(db, "INSERT INTO D11 VALUES (10)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (2)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (0)");
        ExecSqlOk(db, "INSERT INTO DOut VALUES (1)");
        ExecSqlOk(db, "CREATE TABLE OutTbl (Id LONG)");

        // Book v1.3 RC-66 (SemanticContract): 2-way comma-join SELECT, SELECT ... INTO, and INSERT ... SELECT
        // execute deterministically with exact row-multiset counts on both ACCDB and Jet 4 MDB.

        // 1. Standalone SELECT returns exact 20 rows (0..19).
        AssertSelectReadReturnsCount(
            db,
            "SELECT a.N * 10 + b.N + 1 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 20",
            ResultKind.Snapshot,
            20);

        // 2. SELECT ... INTO succeeds with exact 20 rows.
        ActionOutcome mk = ActionExecutor.Execute(
            "SELECT a.N * 10 + b.N + 1 AS Id INTO MkOut2 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 20",
            db,
            DbFailOnError);
        Assert.True(mk.Succeeded, mk.Failure?.ToString());
        Assert.Equal(20, mk.RecordsAffected);

        // 3. Previously refused 2-way INSERT ... SELECT shapes succeed with exact row counts.
        (string Sql, int ExpectedRows)[] insertCases =
        [
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) <= 20", 21),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) > 20", 79),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM D AS a, D AS b WHERE (a.N * 10 - b.N) < 20", 29),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM D AS a, D2 AS b WHERE (a.N * 10 + b.N) < 20", 20),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM DUnidx AS a, DUnidx AS b WHERE (a.N * 10 + b.N) < 20", 20),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM DOut AS a, DOut AS b WHERE (a.N * 10 + b.N) < 20", 6),
            ("INSERT INTO OutTbl (Id) SELECT a.N * 10 + b.N + 1 FROM D11 AS a, D11 AS b WHERE (a.N * 10 + b.N) < 20", 21),
        ];
        foreach ((string sql, int expectedRows) in insertCases)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(res.Succeeded, $"{sql}: {res.Failure}");
            Assert.Equal(expectedRows, res.RecordsAffected);
        }

        // 4. Jet 4 MDB 2-way self-comma-join INSERT ... SELECT succeeds with exact 20 rows.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var mdb = new WritableSqlFixture(emptyMdb);
        ExecSqlOk(mdb, "CREATE TABLE D (N LONG CONSTRAINT PK_D PRIMARY KEY)");
        for (int n = 0; n <= 9; n++)
        {
            ExecSqlOk(mdb, $"INSERT INTO D VALUES ({n})");
        }
        ExecSqlOk(mdb, "CREATE TABLE OutMdb (Id LONG)");
        ActionOutcome mdbRes = ActionExecutor.Execute(
            "INSERT INTO OutMdb (Id) SELECT a.N * 10 + b.N + 1 FROM D AS a, D AS b WHERE (a.N * 10 + b.N) < 20",
            mdb,
            DbFailOnError);
        Assert.True(mdbRes.Succeeded, mdbRes.Failure?.ToString());
        Assert.Equal(20, mdbRes.RecordsAffected);
    }

    // =========================================================================
    // 2. r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 & b6e0df0330.a1) + r-q63
    // =========================================================================

    [Theory]
    [InlineData(ROledbOdbcAccdbSha, 72, 78)]
    [InlineData(ROledbOdbcV2AccdbSha, 78, 84)]
    public void R_oledb_odbc_txn_ddl_rollback_and_commit_on_lval_items_match_oracle_sizes_and_inspect_clean(
        string fixtureSha,
        int inputPages,
        int expectedFinalPages)
    {
        // evidence/r-oledb-odbc/txn-ddl-rollback:
        // a6ef84f627.a1 (r-oledb-odbc-accdb, 72 -> 78 pages = 319,488B) and
        // b6e0df0330.a1 (r-oledb-odbc-v2-accdb, 78 -> 84 pages = 344,064B):
        // Phase 1: BeginTrans -> CREATE TABLE TxnDdl (ID LONG) -> INSERT INTO TxnDdl VALUES (1) ->
        //   ALTER TABLE Items ADD COLUMN Extra1 TEXT(5) -> verify in-txn visibility -> RollbackTrans ->
        //   verify TxnDdl gone & Items reverted to 16 columns.
        // Phase 2 (SAME session, no Close): BeginTrans -> CREATE TABLE TxnDdl (ID LONG) -> INSERT INTO TxnDdl VALUES (1) ->
        //   ALTER TABLE Items ADD COLUMN Extra2 TEXT(5) -> verify in-txn visibility -> CommitTrans ->
        //   verify TxnDdl persisted (1 row) & Items has 17 columns (Extra2) -> Close.
        byte[] inputBytes = LoadFrozenArtifact(fixtureSha);
        Assert.Equal(inputPages * D.PageSize, inputBytes.Length);

        byte[] finalBytes;
        using (var db = new WritableSqlFixture((byte[])inputBytes.Clone()))
        {
            TableDefinition itemsBefore = db.Table("Items")!;
            Assert.Equal(16, itemsBefore.Columns.Count);
            Assert.Equal(2, itemsBefore.LongValueMaps.Count); // M MEMO + B LONGBINARY

            // Phase 1: Rollback
            Assert.Null(db.Workspace.BeginTrans());
            ExecAdoOk(db, "CREATE TABLE TxnDdl (ID LONG)");
            ExecAdoOk(db, "INSERT INTO TxnDdl VALUES (1)");
            ExecAdoOk(db, "ALTER TABLE Items ADD COLUMN Extra1 TEXT(5)");

            // Zero bytes written to disk while inside BeginTrans.
            Assert.Equal(inputBytes, db.Image.Snapshot());
            Assert.Equal(17, db.Table("Items")!.Columns.Count);
            Assert.Contains(db.Table("Items")!.Columns, c => c.Name == "Extra1");
            Assert.Equal("1", db.ReadSelect("SELECT COUNT(*) AS Cnt FROM TxnDdl")[0][0].Integer);

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            db.OnSchemaPublished(db.PageCount);

            Assert.Null(db.Table("TxnDdl"));
            Assert.Equal(16, db.Table("Items")!.Columns.Count);
            Assert.DoesNotContain(db.Table("Items")!.Columns, c => c.Name == "Extra1");

            // Phase 2: Commit on the SAME session (without Close between Phase 1 and Phase 2)
            Assert.Null(db.Workspace.BeginTrans());
            ExecAdoOk(db, "CREATE TABLE TxnDdl (ID LONG)");
            ExecAdoOk(db, "INSERT INTO TxnDdl VALUES (1)");
            ExecAdoOk(db, "ALTER TABLE Items ADD COLUMN Extra2 TEXT(5)");

            Assert.Equal(17, db.Table("Items")!.Columns.Count);
            Assert.Contains(db.Table("Items")!.Columns, c => c.Name == "Extra2");
            Assert.Equal("1", db.ReadSelect("SELECT COUNT(*) AS Cnt FROM TxnDdl")[0][0].Integer);

            ResolutionOutcome cm = db.Workspace.CommitTrans();
            Assert.True(cm.Succeeded, $"{cm.Error} {cm.Open} {cm.Detail}");
            db.OnSchemaPublished(db.PageCount);

            Assert.Equal(17, db.Table("Items")!.Columns.Count);
            Assert.Equal("1", db.ReadSelect("SELECT COUNT(*) AS Cnt FROM TxnDdl")[0][0].Integer);

            FlushClose(db);
            finalBytes = db.Image.Snapshot();
        }

        Assert.Equal(expectedFinalPages * D.PageSize, finalBytes.Length);
        Assert.Empty(Inspector.Inspect(finalBytes, D).Problems);

        // Verify rolled-back gap pages [inputPages..inputPages+2] are all-zero and marked FREE on page 1,
        // while committed TxnDdl pages [inputPages+3..inputPages+5] are marked ALLOCATED on page 1.
        ReadOnlySpan<byte> page1 = finalBytes.AsSpan(D.PageSize, D.PageSize);
        for (int gap = inputPages; gap < inputPages + 3; gap++)
        {
            Assert.True(finalBytes.AsSpan(gap * D.PageSize, D.PageSize).IndexOfAnyExcept((byte)0) < 0, $"Gap page {gap} should be all-zero");
            Assert.True(IsGlobalMapPageFree(page1, gap), $"Gap page {gap} should be FREE on page 1");
        }
        for (int live = inputPages + 3; live < inputPages + 6; live++)
        {
            Assert.False(IsGlobalMapPageFree(page1, live), $"Committed TxnDdl page {live} should be ALLOCATED on page 1");
        }

        // Fresh reopen verifies persisted TxnDdl, Items.Extra2, and untouched LVAL Memo/LongBinary rows.
        using var verify = new WritableSqlFixture(finalBytes, readOnly: true);
        TableDefinition itemsFinal = verify.Table("Items")!;
        Assert.Equal(17, itemsFinal.Columns.Count);
        Assert.Contains(itemsFinal.Columns, c => c.Name == "Extra2");
        Assert.DoesNotContain(itemsFinal.Columns, c => c.Name == "Extra1");
        Assert.Equal(2, itemsFinal.LongValueMaps.Count);
        Assert.Equal("1", verify.ReadSelect("SELECT COUNT(*) AS Cnt FROM TxnDdl")[0][0].Integer);
        List<CapturedValue[]> itemsSample = verify.ReadSelect("SELECT ID, M, Extra2 FROM Items ORDER BY ID");
        Assert.True(itemsSample.Count >= 1);
        Assert.All(itemsSample, row => Assert.Equal("VT_NULL", row[2].VtName));
    }

    [Fact]
    public void R_q63_ado_depth1_alter_and_second_txn_commit_after_rollback_inspect_clean()
    {
        // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb (d02599cf7d.a1 calls 82..102;
        // kept snapshots pg0=after-seed 48p, pg1=after-ado-txn-ddl, pg2=after-ado-txn-ddl-rollback,
        // pg3=after-ado-txn-ddl-commit, pg4=after-ado-alter-t):
        // BeginTrans -> CREATE TABLE T_Txn -> ALTER TABLE T_Txn ADD COLUMN X TEXT(10) -> RollbackTrans ->
        // same-session BeginTrans -> CREATE TABLE T_Ado -> CommitTrans -> depth-0 ALTER TABLE T ADD COLUMN Extra LONG -> Close.
        byte[] afterSeed = ReadHandleBytes("r-q63-ready-gate", "ado-batch-and-cursor-visibility-accdb", "pg0");
        byte[] oraclePg3 = ReadHandleBytes("r-q63-ready-gate", "ado-batch-and-cursor-visibility-accdb", "pg3");
        Assert.Equal(48 * D.PageSize, afterSeed.Length);
        ulong objsBefore = D.TableDef.RowCount.Read(afterSeed.AsSpan(2 * D.PageSize, D.PageSize));
        ulong acesBefore = D.TableDef.RowCount.Read(afterSeed.AsSpan(3 * D.PageSize, D.PageSize));
        ulong oracleObjsAfterCommit = D.TableDef.RowCount.Read(oraclePg3.AsSpan(2 * D.PageSize, D.PageSize));
        ulong oracleAcesAfterCommit = D.TableDef.RowCount.Read(oraclePg3.AsSpan(3 * D.PageSize, D.PageSize));
        Assert.Equal(objsBefore + 2UL, oracleObjsAfterCommit);
        Assert.Equal(acesBefore + 4UL, oracleAcesAfterCommit);

        byte[] finalBytes;
        using (var db = new WritableSqlFixture((byte[])afterSeed.Clone()))
        {
            Assert.Null(db.Workspace.BeginTrans());
            ExecAdoOk(db, "CREATE TABLE T_Txn (ID LONG CONSTRAINT PK_TT PRIMARY KEY)");
            ExecAdoOk(db, "ALTER TABLE T_Txn ADD COLUMN X TEXT(10)");
            Assert.Contains(db.Table("T_Txn")!.Columns, c => c.Name == "X");
            // Zero bytes written to disk while inside depth-1 BeginTrans.
            Assert.Equal(afterSeed, db.Image.Snapshot());

            Assert.True(db.Workspace.Rollback().Succeeded);
            db.OnSchemaPublished(db.PageCount);
            Assert.Null(db.Table("T_Txn"));
            // After Rollback: still 48 pages on disk, page 1 has the 32-page extent [48..79] reserved.
            byte[] afterRb = db.Image.Snapshot();
            Assert.Equal(48 * D.PageSize, afterRb.Length);
            Assert.False(IsGlobalMapPageFree(afterRb.AsSpan(D.PageSize, D.PageSize), 48));

            Assert.Null(db.Workspace.BeginTrans());
            ExecAdoOk(db, "CREATE TABLE T_Ado (ID LONG CONSTRAINT PK_TA PRIMARY KEY, V TEXT(10))");
            Assert.True(db.Workspace.CommitTrans().Succeeded);
            db.OnSchemaPublished(db.PageCount);

            // After CommitTrans: 48 + 6 = 54 pages (3 all-zero FREE gap pages [48,49,50] + 3 committed T_Ado pages [51,52,53]),
            // matching oracle pg3's +6-page gap+live structure and exact MSysObjects (+2) / MSysACEs (+4) carry counts.
            byte[] afterCommit = db.Image.Snapshot();
            Assert.Equal(54 * D.PageSize, afterCommit.Length);
            Assert.Equal(oracleObjsAfterCommit, D.TableDef.RowCount.Read(afterCommit.AsSpan(2 * D.PageSize, D.PageSize)));
            Assert.Equal(oracleAcesAfterCommit, D.TableDef.RowCount.Read(afterCommit.AsSpan(3 * D.PageSize, D.PageSize)));
            for (int gap = 48; gap < 51; gap++)
            {
                Assert.True(afterCommit.AsSpan(gap * D.PageSize, D.PageSize).IndexOfAnyExcept((byte)0) < 0);
                Assert.True(IsGlobalMapPageFree(afterCommit.AsSpan(D.PageSize, D.PageSize), gap));
            }
            for (int live = 51; live < 54; live++)
            {
                Assert.False(IsGlobalMapPageFree(afterCommit.AsSpan(D.PageSize, D.PageSize), live));
            }

            ExecAdoOk(db, "ALTER TABLE T ADD COLUMN Extra LONG");
            Assert.Equal(54 * D.PageSize, db.Image.Snapshot().Length);
            FlushClose(db);
            finalBytes = db.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(finalBytes, D).Problems);
        using var verify = new WritableSqlFixture(finalBytes, readOnly: true);
        Assert.Null(verify.Table("T_Txn"));
        Assert.NotNull(verify.Table("T_Ado"));
        Assert.Contains(verify.Table("T")!.Columns, c => c.Name == "Extra");

        // Also verify two consecutive depth-1 ADO rollbacks followed by a depth-0 ALTER TABLE ADD COLUMN
        // (Wave45ComAdoDaoR63Tests.cs:173-193 shape) inspect with 0 findings.
        byte[] twoRbBytes;
        using (var db2 = new WritableSqlFixture((byte[])afterSeed.Clone()))
        {
            Assert.Null(db2.Workspace.BeginTrans());
            ExecAdoOk(db2, "CREATE TABLE T_Txn (ID LONG CONSTRAINT PK_TT PRIMARY KEY)");
            ExecAdoOk(db2, "ALTER TABLE T_Txn ADD COLUMN X TEXT(10)");
            Assert.True(db2.Workspace.Rollback().Succeeded);
            db2.OnSchemaPublished(db2.PageCount);

            Assert.Null(db2.Workspace.BeginTrans());
            ExecAdoOk(db2, "CREATE TABLE T_Ado (ID LONG CONSTRAINT PK_TA PRIMARY KEY, V TEXT(10))");
            Assert.True(db2.Workspace.Rollback().Succeeded);
            db2.OnSchemaPublished(db2.PageCount);

            ExecAdoOk(db2, "ALTER TABLE T ADD COLUMN Extra LONG");
            FlushClose(db2);
            twoRbBytes = db2.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(twoRbBytes, D).Problems);
        using var verify2 = new WritableSqlFixture(twoRbBytes, readOnly: true);
        Assert.Null(verify2.Table("T_Txn"));
        Assert.Null(verify2.Table("T_Ado"));
        Assert.Contains(verify2.Table("T")!.Columns, c => c.Name == "Extra");
    }

    [Fact]
    public void Depth1_ado_alter_and_second_txn_unrecorded_neighbours_refuse_by_name()
    {
        byte[] oledbAccdb = LoadFrozenArtifact(ROledbOdbcAccdbSha);

        // 1. ACCDB ADO depth-1 unrecorded AlterAddColumn types/flags/nesting/exclusivity & SQL route on LVAL table.
        using (var db = new WritableSqlFixture((byte[])oledbAccdb.Clone()))
        {
            Assert.Null(db.Workspace.BeginTrans());

            // ADO depth-1 LONG (unrecorded; only Text is recorded on ADO depth-1)
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraL LONG", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            // ADO depth-1 NOT NULL / DEFAULT
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraReq TEXT(5) NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraDef TEXT(5) DEFAULT 'a'", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            // SQL DAO depth-1 on LVAL-bearing table (only ACCDB ADO nullable Text is recorded on LVAL tables)
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraSql TEXT(5)", db, DbFailOnError, source: ActionErrorSource.Database).Failure?.NotModelled);

            // Depth-2 nested ADO ALTER TABLE ADD COLUMN
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraD2 TEXT(5)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);

            Assert.True(db.Workspace.Rollback().Succeeded);
        }

        // 2. Exclusive ACCDB ADO depth-1 ALTER TABLE ADD COLUMN stays refused.
        using (var excl = new WritableSqlFixture((byte[])oledbAccdb.Clone(), exclusive: true))
        {
            Assert.Null(excl.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE Items ADD COLUMN ExtraEx TEXT(5)", excl, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.True(excl.Workspace.Rollback().Succeeded);
        }

        // 3. Jet 4 MDB ADO depth-1 ALTER TABLE ADD COLUMN & same-session second BeginTrans CREATE TABLE stay refused.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var mdb = new WritableSqlFixture((byte[])emptyMdb.Clone()))
        {
            ExecSqlOk(mdb, "CREATE TABLE TBase (ID LONG CONSTRAINT PK_TB PRIMARY KEY)");
            FlushClose(mdb);
            emptyMdb = mdb.Image.Snapshot();
        }
        using (var mdb = new WritableSqlFixture((byte[])emptyMdb.Clone()))
        {
            Assert.Null(mdb.Workspace.BeginTrans());
            Assert.Equal("NotModelled.TransactionalDdlOverlay",
                ActionExecutor.Execute("ALTER TABLE TBase ADD COLUMN ExtraM TEXT(5)", mdb, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            ExecAdoOk(mdb, "CREATE TABLE T1 (ID LONG)");
            Assert.True(mdb.Workspace.Rollback().Succeeded);
            mdb.OnSchemaPublished(mdb.PageCount);

            // Second BeginTrans on Jet 4 MDB after rollback refuses cleanly (unrecorded on MDB).
            Assert.Null(mdb.Workspace.BeginTrans());
            ActionOutcome mdbSecond = ActionExecutor.Execute("CREATE TABLE T2 (ID LONG)", mdb, DbFailOnError, source: ActionErrorSource.Ado);
            Assert.False(mdbSecond.Succeeded);
            Assert.Equal("NotModelled.SchemaWriter", mdbSecond.Failure?.NotModelled);
            Assert.True(mdb.Workspace.Rollback().Succeeded);
        }

        // 4. ACCDB SQL DAO same-session second BeginTrans CREATE TABLE, depth-0 SQL CREATE TABLE, and depth-0
        // allocating DML INSERT after a first rolled-back depth-1 CREATE TABLE stay refused (no widening of
        // AllowNonContiguousReserved into DML or depth-0 SQL CREATE TABLE; r-q53 & r-q94 closed between rounds).
        using (var sqlSame = new WritableSqlFixture((byte[])oledbAccdb.Clone()))
        {
            Assert.Null(sqlSame.Workspace.BeginTrans());
            ExecSqlOk(sqlSame, "CREATE TABLE TSql1 (ID LONG)");
            Assert.True(sqlSame.Workspace.Rollback().Succeeded);
            sqlSame.OnSchemaPublished(sqlSame.PageCount);

            Assert.Null(sqlSame.Workspace.BeginTrans());
            ActionOutcome sqlSecond = ActionExecutor.Execute("CREATE TABLE TSql2 (ID LONG)", sqlSame, DbFailOnError, source: ActionErrorSource.Database);
            Assert.False(sqlSecond.Succeeded);
            Assert.Equal("NotModelled.SchemaAccept.Publication", sqlSecond.Failure?.NotModelled);
            Assert.True(sqlSame.Workspace.Rollback().Succeeded);

            // Depth-0 SQL CREATE TABLE across the rolled-back gap stays refused.
            ActionOutcome depth0Create = ActionExecutor.Execute("CREATE TABLE TSql0 (ID LONG)", sqlSame, DbFailOnError, source: ActionErrorSource.Database);
            Assert.False(depth0Create.Succeeded);
            Assert.Equal("NotModelled.SchemaAccept.Publication", depth0Create.Failure?.NotModelled);
        }
        using (var dmlGap = new WritableSqlFixture((byte[])oledbAccdb.Clone()))
        {
            ExecSqlOk(dmlGap, "CREATE TABLE EmptyT (ID LONG)");
            FlushClose(dmlGap);
            byte[] withEmpty = dmlGap.Image.Snapshot();

            using var dmlGap2 = new WritableSqlFixture(withEmpty);
            Assert.Null(dmlGap2.Workspace.BeginTrans());
            ExecSqlOk(dmlGap2, "CREATE TABLE TRb (ID LONG)");
            Assert.True(dmlGap2.Workspace.Rollback().Succeeded);
            dmlGap2.OnSchemaPublished(dmlGap2.PageCount);

            // Allocating first data page of EmptyT across the rolled-back gap must stay refused.
            ActionOutcome insGap = ActionExecutor.Execute("INSERT INTO EmptyT (ID) VALUES (1)", dmlGap2, DbFailOnError, source: ActionErrorSource.Database);
            Assert.False(insGap.Succeeded);
            Assert.Equal("NotModelled.Edit.Publication", insGap.Failure?.NotModelled);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void ExecSqlOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(r.Succeeded, $"{sql} failed: {r.Failure}");
    }

    private static void ExecAdoOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError, source: ActionErrorSource.Ado);
        Assert.True(r.Succeeded, $"ADO {sql} failed: {r.Failure}");
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
        }
    }

    private static bool IsGlobalMapPageFree(ReadOnlySpan<byte> page1, int pageNumber)
    {
        SlotView slot = DataPages.CheckedSlot(page1, 0, D, out string? fail)!.Value;
        Assert.Null(fail);
        int byteIndex = 5 + (pageNumber >> 3);
        return (page1[slot.Start + byteIndex] & (1 << (pageNumber & 7))) != 0;
    }

    private static byte[] LoadFrozenArtifact(string sha256)
    {
        string gzPath = Path.Combine(SqlFixture.Root(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] ReadHandleBytes(string folder, string question, string handleName)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        return Convert.FromHexString(ev.Bytes!);
    }

    private static void AssertSelectReadReturnsCount(WritableSqlFixture db, string sql, ResultKind kind, int expectedCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
        Assert.Null(openFail);
        int count = 0;
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out _, out SqlFailure? rf), rf?.ToString());
            count++;
        }
        Assert.Equal(expectedCount, count);
    }

    private static List<(RowId Root, object?[] Values)> ScanTableRows(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        var rows = new List<(RowId, object?[])>();
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, td, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var vals = new object?[td.Columns.Count];
            for (int i = 0; i < td.Columns.Count; i++)
            {
                FieldResult fr = cur.Read(td.Columns[i]);
                Assert.True(fr.Succeeded);
                vals[i] = fr.Value.Kind switch
                {
                    NativeKind.Null => null,
                    NativeKind.Long => fr.Value.Integer,
                    NativeKind.Text => fr.Value.Text,
                    _ => fr.Value.ToString(),
                };
            }
            rows.Add((cur.Current!.Value.Root, vals));
        }
        return rows;
    }

    private static byte[] CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static void AssertExactTableRowsMatch(string label, byte[] oracleImage, byte[] actualImage, string tableName)
    {
        List<(RowId Root, object?[] Values)> expected = ScanTableRows(oracleImage, tableName);
        List<(RowId Root, object?[] Values)> actual = ScanTableRows(actualImage, tableName);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Values.Length, actual[i].Values.Length);
            for (int c = 0; c < expected[i].Values.Length; c++)
            {
                Assert.True(
                    Equals(expected[i].Values[c], actual[i].Values[c]),
                    $"{label} row {i} col {c}: expected '{expected[i].Values[c]}', actual '{actual[i].Values[c]}'");
            }
        }
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }
}
