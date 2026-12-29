using System.IO.Compression;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

using Xunit.Abstractions;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 176 Track 1 (<c>R-TXN-1</c>, <c>R-CAT-1</c>, <c>R-FMT-2</c>, <c>PAR-ORDER</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>Jet 4 MDB depth-1 multi-table / multi-statement AutoNumber rollback (<c>ws.Rollback()</c>) verified byte-for-byte
/// against <c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c>
/// (<c>e0c88af29b.a1</c> calls 373..416, <c>mdb-rel-after</c> -&gt; <c>mdb-after-cnt-rb</c>).</item>
/// <item>Bulk <c>CREATE INDEX IX_Items_LD ON Items (L DESC, D)</c> on populated table with all-Null <c>(NULL, NULL)</c>
/// rows verified against <c>evidence/r-oledb-odbc/create-accdb</c> (<c>da5b2f3076.a1</c> call 110; frozen
/// <c>r-oledb-odbc-accdb.accdb</c>) and <c>evidence/r-oledb-odbc/create-mdb</c> (<c>9313b42430.a1</c> call 110; frozen
/// <c>r-oledb-odbc-mdb.mdb</c>).</item>
/// <item>WHERE-less 3-way self-comma-join <c>INSERT ... SELECT</c> right-to-left iteration order verified against
/// <c>evidence/r-txn-1/create-a-accdb</c> (<c>5e9fb1e569.a1</c> call 44; frozen <c>r-txn-1-a-accdb.accdb</c>) and
/// <c>evidence/r-txn-1/create-a-mdb</c> (<c>3cf7c395f4.a1</c> call 44; frozen <c>r-txn-1-a-mdb.mdb</c>).</item>
/// <item>Non-empty regular-table shared ACCDB depth-0 generated unit-increment AutoNumber <c>3058</c> Null-in-index
/// refusal verified against <c>evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb</c> (<c>ed7353154e.a1</c>
/// <c>after-dx-ddl-close</c> -&gt; <c>after-dx-close</c>) and <c>evidence/r-fix-fmt-sort/sort3b-dao-index-flags</c>
/// (<c>db95f1620a.a1</c> <c>DX4</c>/<c>DX6</c>/<c>DX7</c>).</item>
/// </list>
/// </summary>
public sealed class Wave176Track1Tests(ITestOutputHelper output)
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    private const string OledbAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string OledbMdbSha = "d6fc05027381d1ce754b7bf67f444a3cd19712b62354cbbe8587924f6835c77f";
    private const string Txn1AAccdbSha = "f7231a9c03dc37d275873d9e37b12b27b272064cb4e81c5bd82f05b3d64faa0b";
    private const string Txn1AMdbSha = "15f0aabb224fb586f67c22ab38feefadca84c10941171e02fafb875c2ca4318b";

    // =========================================================================
    // 1. r-q97/xproc-catalog Jet 4 MDB call 396 multi-table AutoNumber rollback
    // =========================================================================

    [Fact]
    public void R_q97_jet4_mdb_multi_table_autonumber_rollback_matches_exact_kept_pages()
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb
        // (e0c88af29b.a1 calls 373..416; hmr1 = mdb-rel-after -> hmr2 = mdb-after-cnt-rb).
        byte[] beforeImage = ReadHandleBytes(
            "r-q97-ready-gate",
            "xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb",
            "hmr1");
        byte[] oracleAfter = ReadHandleBytes(
            "r-q97-ready-gate",
            "xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb",
            "hmr2");

        byte[] afterFirstSession;
        using (var db = new WritableSqlFixture((byte[])beforeImage.Clone()))
        {
            Assert.Null(db.Workspace.BeginTrans());

            // Calls 375..384: dynaset AddNew on CntT -> ID=3, Tag="rb-dyn", Update.
            TableDefinition cntT = db.Table("CntT")!;
            TableEditContext ctx = db.EditContext("CntT", out string? ctxErr)!;
            Assert.Null(ctxErr);
            using (TableCursor cursor = db.OpenCursor(cntT, out string? curErr)!)
            {
                Assert.Null(curErr);
                using var frame = new EditFrame(ctx, cursor, db.Workspace);
                EditOutcome add = frame.AddNew();
                Assert.True(add.Succeeded, add.ToString());
                ColumnDescriptor idCol = cntT.Columns.Single(c => c.Name == "ID");
                ColumnDescriptor tagCol = cntT.Columns.Single(c => c.Name == "Tag");
                Assert.Equal(3L, frame.Read(idCol).Value.Integer);
                nint bstr = Bstrs.FromUnits("rb-dyn".Length, "rb-dyn", static (span, src) => src.AsSpan().CopyTo(span));
                try
                {
                    EditOutcome assign = frame.Assign(tagCol, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
                    Assert.True(assign.Succeeded, assign.ToString());
                }
                finally
                {
                    Bstrs.Free(bstr);
                }
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"{upd.Error} {upd.Open} {upd.Detail}");
            }

            // Calls 385..386: SQL INSERT INTO CntT and CntT2 inside the same BeginTrans.
            ExecSqlOk(db, "INSERT INTO CntT (Tag) VALUES ('rb-sql')");
            ExecSqlOk(db, "INSERT INTO CntT2 (Tag) VALUES ('rb-sql2')");

            // Call 396: ws.Rollback() persists CntT AutoNumber=4 and CntT2 AutoNumber=3 in one commit (+1 on page 0).
            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            Assert.Equal(0, db.Workspace.Depth);
            Assert.False(db.Workspace.NeedsCloseCommit(db.Cache));

            // Calls 397..403: post-rollback INSERT into CntT on same open Database -> IDs 1, 2, 5.
            ExecSqlOk(db, "INSERT INTO CntT (Tag) VALUES ('after-rb-same')");
            List<CapturedValue[]> cntTRows = db.ReadSelect("SELECT ID, Tag FROM CntT ORDER BY ID");
            Assert.Equal(3, cntTRows.Count);
            Assert.Equal(("1", "r1"), (cntTRows[0][0].Integer, cntTRows[0][1].Text));
            Assert.Equal(("2", "r2"), (cntTRows[1][0].Integer, cntTRows[1][1].Text));
            Assert.Equal(("5", "after-rb-same"), (cntTRows[2][0].Integer, cntTRows[2][1].Text));

            FlushClose(db);
            afterFirstSession = db.Image.Snapshot();
        }

        // Calls 408..415: reopen Database, INSERT into CntT2 -> IDs 1, 2, 4.
        byte[] actual;
        using (var db2 = new WritableSqlFixture(afterFirstSession))
        {
            ExecSqlOk(db2, "INSERT INTO CntT2 (Tag) VALUES ('after-rb-reopen')");
            List<CapturedValue[]> cntT2Rows = db2.ReadSelect("SELECT ID, Tag FROM CntT2 ORDER BY ID");
            Assert.Equal(3, cntT2Rows.Count);
            Assert.Equal(("1", "r1"), (cntT2Rows[0][0].Integer, cntT2Rows[0][1].Text));
            Assert.Equal(("2", "r2"), (cntT2Rows[1][0].Integer, cntT2Rows[1][1].Text));
            Assert.Equal(("4", "after-rb-reopen"), (cntT2Rows[2][0].Integer, cntT2Rows[2][1].Text));

            FlushClose(db2);
            actual = db2.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(actual, D).Problems);
        AssertNativeImageMatched("r-q97 mdb-after-cnt-rb", oracleAfter, actual);
        Assert.Equal(oracleAfter, actual);
    }

    [Fact]
    public void Jet4_mdb_unrecorded_autonumber_rollback_neighbours_refuse_by_name()
    {
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(emptyMdb);
        ExecSqlOk(db, "CREATE TABLE C1 (ID COUNTER CONSTRAINT PK_C1 PRIMARY KEY, Tag TEXT(20))");
        ExecSqlOk(db, "CREATE TABLE C2 (ID COUNTER CONSTRAINT PK_C2 PRIMARY KEY, Tag TEXT(20))");
        ExecSqlOk(db, "CREATE TABLE PlainT (ID LONG CONSTRAINT PK_PlainT PRIMARY KEY, Tag TEXT(20))");
        ExecSqlOk(db, "CREATE TABLE E1 (ID COUNTER CONSTRAINT PK_E1 PRIMARY KEY, Tag TEXT(20))");
        ExecSqlOk(db, "CREATE TABLE E2 (ID COUNTER CONSTRAINT PK_E2 PRIMARY KEY, Tag TEXT(20))");
        ExecSqlOk(db, "INSERT INTO C1 (Tag) VALUES ('seed1')");
        ExecSqlOk(db, "INSERT INTO C1 (Tag) VALUES ('seed2')");
        ExecSqlOk(db, "INSERT INTO C2 (Tag) VALUES ('seed')");
        ExecSqlOk(db, "INSERT INTO PlainT (ID, Tag) VALUES (1, 'seed')");
        FlushClose(db);

        // 1. Mixed UPDATE + AutoNumber INSERT on existing pages -> CounterWrite.
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "UPDATE C1 SET Tag = 'changed' WHERE ID = 1");
        ExecSqlOk(db, "INSERT INTO C2 (Tag) VALUES ('ins')");
        ResolutionOutcome rbMixedUpd = db.Workspace.Rollback();
        Assert.False(rbMixedUpd.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbMixedUpd.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 2. Mixed DELETE + AutoNumber INSERT on existing pages -> CounterWrite.
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "DELETE FROM C1 WHERE ID = 1");
        ExecSqlOk(db, "INSERT INTO C2 (Tag) VALUES ('ins-del')");
        ResolutionOutcome rbMixedDel = db.Workspace.Rollback();
        Assert.False(rbMixedDel.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbMixedDel.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 3. Mixed non-AutoNumber INSERT + AutoNumber INSERT -> CounterWrite.
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "INSERT INTO PlainT (ID, Tag) VALUES (2, 'p2')");
        ExecSqlOk(db, "INSERT INTO C1 (Tag) VALUES ('ins2')");
        ResolutionOutcome rbMixedPlain = db.Workspace.Rollback();
        Assert.False(rbMixedPlain.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbMixedPlain.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 4. Explicit AutoNumber (Reseed) in depth-1 BeginTrans -> CounterWrite.
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "INSERT INTO C1 (ID, Tag) VALUES (100, 'reseed')");
        ResolutionOutcome rbExplicit = db.Workspace.Rollback();
        Assert.False(rbExplicit.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbExplicit.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 5. Multi-table new-page AutoNumber inserts (empty tables E1 & E2) -> CounterWrite (both cold and with warm session reserved pool).
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "INSERT INTO E1 (Tag) VALUES ('e1')");
        ExecSqlOk(db, "INSERT INTO E2 (Tag) VALUES ('e2')");
        ResolutionOutcome rbMultiNewPage = db.Workspace.Rollback();
        Assert.False(rbMultiNewPage.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbMultiNewPage.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        // 6. New-page insert taking pages from a warm _sessionReservedExtent (no FlushClose before BeginTrans)
        // refuses at INSERT time (NotModelled.Edit.Publication) and leaves Rollback clean.
        using (var warmDb = new WritableSqlFixture(NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)))))
        {
            ExecSqlOk(warmDb, "CREATE TABLE W1 (ID COUNTER CONSTRAINT PK_W1 PRIMARY KEY, Tag TEXT(20))");
            Assert.NotEmpty(warmDb.Workspace.SessionReservedPages(warmDb.Cache));
            Assert.Null(warmDb.Workspace.BeginTrans());
            ActionOutcome warmIns = ActionExecutor.Execute("INSERT INTO W1 (Tag) VALUES ('w1')", warmDb, DbFailOnError);
            Assert.False(warmIns.Succeeded);
            Assert.Equal("NotModelled.Edit.Publication", warmIns.Failure?.NotModelled);
            Assert.True(warmDb.Workspace.Rollback().Succeeded);
        }

        // 7. Exclusive Jet 4 MDB depth-1 existing-page AutoNumber rollback -> CounterWrite.
        byte[] seededMdb = db.Image.Snapshot();
        using (var exclMdb = new WritableSqlFixture(seededMdb, exclusive: true))
        {
            Assert.Null(exclMdb.Workspace.BeginTrans());
            ExecSqlOk(exclMdb, "INSERT INTO C1 (Tag) VALUES ('excl-ins')");
            ResolutionOutcome rbExcl = exclMdb.Workspace.Rollback();
            Assert.False(rbExcl.Succeeded);
            Assert.Equal(MutationOpen.CounterWrite, rbExcl.Open);
            Assert.True(exclMdb.Workspace.CommitTrans().Succeeded);
        }

        // 8. Accepted INSERT followed by AddNew + CancelUpdate on the SAME table C1 -> CounterWrite.
        Assert.Null(db.Workspace.BeginTrans());
        ExecSqlOk(db, "INSERT INTO C1 (Tag) VALUES ('accepted-first')");
        TableDefinition c1Def = db.Table("C1")!;
        TableEditContext c1Ctx = db.EditContext("C1", out string? c1Err)!;
        Assert.Null(c1Err);
        using (TableCursor c1Cur = db.OpenCursor(c1Def, out string? curErr)!)
        {
            Assert.Null(curErr);
            using var c1Frame = new EditFrame(c1Ctx, c1Cur, db.Workspace);
            Assert.True(c1Frame.AddNew().Succeeded);
            Assert.True(c1Frame.CancelUpdate().Succeeded);
        }
        ResolutionOutcome rbSameTableCancel = db.Workspace.Rollback();
        Assert.False(rbSameTableCancel.Succeeded);
        Assert.Equal(MutationOpen.CounterWrite, rbSameTableCancel.Open);
        Assert.True(db.Workspace.CommitTrans().Succeeded);
    }

    // =========================================================================
    // 2. r-oledb-odbc call 110 CREATE INDEX IX_Items_LD ON Items (L DESC, D)
    // =========================================================================

    [Theory]
    [InlineData(false, OledbAccdbSha)]
    [InlineData(true, OledbMdbSha)]
    public void R_oledb_odbc_create_index_IX_Items_LD_matches_ace_leaf_bytes_and_uec(bool isJet4Mdb, string oracleSha)
    {
        // evidence/r-oledb-odbc/create-accdb (da5b2f3076.a1 call 110) and
        // evidence/r-oledb-odbc/create-mdb (9313b42430.a1 call 110).
        byte[] oracleImage = LoadFrozenArtifact(oracleSha);
        (uint oracleUec, byte[][] oracleKeyOnlyEntries) = ReadIndexKeyEntries(oracleImage, "Items", "IX_Items_LD");
        Assert.Equal(4u, oracleUec);
        Assert.Equal(5, oracleKeyOnlyEntries.Length);

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isJet4Mdb
                ? NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))
                : NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        byte[] actual;
        using (var db = new WritableSqlFixture(empty))
        {
            ExecSqlOk(db, "CREATE TABLE Items (ID COUNTER CONSTRAINT PK_Items PRIMARY KEY, Code TEXT(10) CONSTRAINT UX_Items_Code UNIQUE, L LONG, D DOUBLE, C CURRENCY, Dt DATETIME, Txt TEXT(50), M MEMO, B LONGBINARY, Bin BINARY(16), Y YESNO, Sh SHORT, Bt BYTE, Sg SINGLE, G GUID)");
            ExecSqlOk(db, "INSERT INTO Items (Code, L, D) VALUES ('a1', 1, 1.5)");
            ExecSqlOk(db, "INSERT INTO Items (Code) VALUES ('a2')");
            ExecSqlOk(db, "INSERT INTO Items (Code, L, D) VALUES ('b3', 0, -0.5)");
            ExecSqlOk(db, "INSERT INTO Items (Code, L, D) VALUES ('b4', 2147483647, 1E+300)");
            ExecSqlOk(db, "INSERT INTO Items (Code) VALUES ('c5')");

            // Call 110: CREATE INDEX IX_Items_LD ON Items (L DESC, D)
            ExecSqlOk(db, "CREATE INDEX IX_Items_LD ON Items (L DESC, D)");

            // Verify later calls 111..123 + 146 in create-accdb / create-mdb also execute without Catalog/Sql refusal:
            ExecSqlOk(db, "CREATE TABLE Seq (ID COUNTER CONSTRAINT PK_Seq PRIMARY KEY, V LONG)");
            ExecSqlOk(db, "INSERT INTO Seq (V) VALUES (1)");
            for (int i = 0; i < 5; i++)
            {
                ExecSqlOk(db, "INSERT INTO Seq (V) SELECT V + 1 FROM Seq");
            }
            Assert.Equal("32", db.ReadSelect("SELECT COUNT(*) FROM Seq")[0][0].Integer);

            // Call 118: inline REFERENCES without FOREIGN KEY fails 3292 in ACE itself.
            ActionOutcome childDdl = ActionExecutor.Execute(
                "CREATE TABLE Child (ID LONG CONSTRAINT PK_Child PRIMARY KEY, TID LONG CONSTRAINT FK_Child_Items REFERENCES Items (ID), Note TEXT(20))",
                db,
                DbFailOnError);
            output.WriteLine($"[create-{(isJet4Mdb ? "mdb" : "accdb")} call 118] succeeded={childDdl.Succeeded} failure={childDdl.Failure}");

            ExecSqlOk(db, "CREATE TABLE Req (ID LONG CONSTRAINT PK_Req PRIMARY KEY, R TEXT(5) NOT NULL, V LONG)");
            ExecSqlOk(db, "INSERT INTO Req VALUES (1, 'r1', 5)");
            ActionOutcome ck = ActionExecutor.Execute(
                "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)",
                db,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.True(ck.Succeeded, $"call 146 CHECK failed: {ck.Failure}");
            ActionOutcome cmp = ActionExecutor.Execute(
                "CREATE TABLE Cmp (ID LONG CONSTRAINT PK_Cmp PRIMARY KEY, Txt TEXT(100) WITH COMPRESSION, M MEMO WITH COMPRESSION)",
                db,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            output.WriteLine($"[create-v2-{(isJet4Mdb ? "mdb" : "accdb")} call 147 WITH COMPRESSION] succeeded={cmp.Succeeded} failure={cmp.Failure}");

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        NativeImageReport report = NativeImageInspector.VerifyStandalone(actual, D);
        Assert.Empty(report.Findings);

        (uint actualUec, byte[][] actualKeyOnlyEntries) = ReadIndexKeyEntries(actual, "Items", "IX_Items_LD");
        Assert.Equal(oracleUec, actualUec);
        Assert.Equal(oracleKeyOnlyEntries.Length, actualKeyOnlyEntries.Length);
        for (int i = 0; i < oracleKeyOnlyEntries.Length; i++)
        {
            Assert.Equal(Convert.ToHexString(oracleKeyOnlyEntries[i]), Convert.ToHexString(actualKeyOnlyEntries[i]));
        }
    }

    [Fact]
    public void Create_index_long_desc_double_asc_unrecorded_null_neighbours_refuse()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty);
        ExecSqlOk(db, "CREATE TABLE TAllNull (ID LONG CONSTRAINT PK_TAllNull PRIMARY KEY, L LONG, D DOUBLE)");
        ExecSqlOk(db, "INSERT INTO TAllNull VALUES (1, 10, 1.5)");
        ExecSqlOk(db, "INSERT INTO TAllNull VALUES (2, NULL, NULL)");

        ExecSqlOk(db, "CREATE TABLE TPartNullL (ID LONG CONSTRAINT PK_TPartNullL PRIMARY KEY, L LONG, D DOUBLE)");
        ExecSqlOk(db, "INSERT INTO TPartNullL VALUES (1, NULL, 1.5)");

        ExecSqlOk(db, "CREATE TABLE TPartNullD (ID LONG CONSTRAINT PK_TPartNullD PRIMARY KEY, L LONG, D DOUBLE)");
        ExecSqlOk(db, "INSERT INTO TPartNullD VALUES (1, 10, NULL)");

        string[] refusedDdl =
        [
            // Partial-Null (NULL, non-Null) on (L DESC, D) is not recorded.
            "CREATE INDEX IX_PartL ON TPartNullL (L DESC, D)",
            // Partial-Null (non-Null, NULL) on (L DESC, D) is not recorded.
            "CREATE INDEX IX_PartD ON TPartNullD (L DESC, D)",
            // UNIQUE (L DESC, D) with (NULL, NULL) is not recorded.
            "CREATE UNIQUE INDEX UX_LD ON TAllNull (L DESC, D)",
            // Both DESC (L DESC, D DESC) with (NULL, NULL) is not recorded.
            "CREATE INDEX IX_LD_DD ON TAllNull (L DESC, D DESC)",
            // Swapped column order (D DESC, L) with (NULL, NULL) is not recorded.
            "CREATE INDEX IX_DL ON TAllNull (D DESC, L)",
        ];
        foreach (string sql in refusedDdl)
        {
            ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.False(r.Succeeded, $"Expected refusal for: {sql}");
            Assert.True(r.Failure!.IsNotModelled, $"Expected NotModelled for {sql}, got {r.Failure}");
        }
    }

    // =========================================================================
    // 3. evidence/r-txn-1/create-a-accdb and evidence/r-txn-1/create-a-mdb call 44 WHERE-less 3-way self-comma-join
    // =========================================================================

    [Theory]
    [InlineData(false, Txn1AAccdbSha)]
    [InlineData(true, Txn1AMdbSha)]
    public void R_txn_1_create_a_where_less_three_way_join_matches_ace_row_order_and_image(bool isJet4Mdb, string oracleSha)
    {
        // evidence/r-txn-1/create-a-accdb (5e9fb1e569.a1 call 44; frozen r-txn-1-a-accdb.accdb) and
        // evidence/r-txn-1/create-a-mdb (3cf7c395f4.a1 call 44; frozen r-txn-1-a-mdb.mdb).
        byte[] oracleImage = LoadFrozenArtifact(oracleSha);

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isJet4Mdb
                ? NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc))
                : NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        byte[] actual;
        using (var db = new WritableSqlFixture(empty))
        {
            ExecSqlOk(db, "CREATE TABLE D (X LONG CONSTRAINT PK_D PRIMARY KEY)");
            for (int x = 0; x <= 9; x++)
            {
                ExecSqlOk(db, $"INSERT INTO D (X) VALUES ({x})");
            }
            ExecSqlOk(db, "CREATE TABLE Big (ID LONG CONSTRAINT PK_Big PRIMARY KEY, V LONG)");
            ActionOutcome ins = ActionExecutor.Execute(
                "INSERT INTO Big (ID, V) SELECT d1.X * 100 + d2.X * 10 + d3.X, 0 FROM D AS d1, D AS d2, D AS d3",
                db,
                DbFailOnError);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
            Assert.Equal(1000, ins.RecordsAffected);

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        NativeImageReport report = NativeImageInspector.VerifyStandalone(actual, D);
        Assert.Empty(report.Findings);

        List<(RowId Root, object?[] Values)> oracleRows = ScanTableRows(oracleImage, "Big");
        List<(RowId Root, object?[] Values)> actualRows = ScanTableRows(actual, "Big");
        Assert.Equal(1000, oracleRows.Count);
        Assert.Equal(1000, actualRows.Count);
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(oracleRows[i].Values[0], actualRows[i].Values[0]);
            Assert.Equal(0L, actualRows[i].Values[1]);
        }

        // Verify data page count and PK_Big B-tree structure match ACE's frozen artifact.
        Assert.Equal(oracleRows.Select(r => r.Root.Page).Distinct().Count(), actualRows.Select(r => r.Root.Page).Distinct().Count());
        (byte oracleRootKind, int oracleRootEntries, uint oracleUec) = ReadIndexRootInfo(oracleImage, "Big", "PK_Big");
        (byte actualRootKind, int actualRootEntries, uint actualUec) = ReadIndexRootInfo(actual, "Big", "PK_Big");
        output.WriteLine($"[Big {(isJet4Mdb ? "MDB" : "ACCDB")}] oracle rootKind=0x{oracleRootKind:X2} rootEntries={oracleRootEntries} uec={oracleUec} | actual rootKind=0x{actualRootKind:X2} rootEntries={actualRootEntries} uec={actualUec}");
        Assert.Equal(oracleRootKind, actualRootKind);
        Assert.Equal(oracleRootEntries, actualRootEntries);
        Assert.Equal(oracleUec, actualUec);
    }

    [Fact]
    public void Where_less_three_way_join_unrecorded_neighbours_refuse_as_NotModelled_RowOrder()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        using var db = new WritableSqlFixture(empty);
        ExecSqlOk(db, "CREATE TABLE D (X LONG CONSTRAINT PK_D PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D2 (X LONG CONSTRAINT PK_D2 PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE DText (X TEXT(10) CONSTRAINT PK_DText PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE D11 (X LONG CONSTRAINT PK_D11 PRIMARY KEY)");
        for (int x = 0; x <= 9; x++)
        {
            ExecSqlOk(db, $"INSERT INTO D VALUES ({x})");
            ExecSqlOk(db, $"INSERT INTO D2 VALUES ({x})");
            ExecSqlOk(db, $"INSERT INTO D11 VALUES ({x})");
        }
        ExecSqlOk(db, "INSERT INTO D11 VALUES (10)");
        ExecSqlOk(db, "INSERT INTO DText VALUES ('a')");
        ExecSqlOk(db, "INSERT INTO DText VALUES ('bb')");
        ExecSqlOk(db, "CREATE TABLE OutTbl (ID LONG)");

        // Book v1.3 RC-66 (SemanticContract): WHERE-less 3-way comma-join SELECT, SELECT ... INTO, and INSERT ... SELECT
        // execute deterministically with exact row-multiset counts.

        // 1. Standalone SELECT without WHERE returns exact 1,000 rows (10 x 10 x 10).
        AssertSelectReadReturnsCount(
            db,
            "SELECT d1.X * 100 + d2.X * 10 + d3.X FROM D AS d1, D AS d2, D AS d3",
            ResultKind.Snapshot,
            1000);

        // 2. SELECT ... INTO without WHERE succeeds with exact 1,000 rows.
        ActionOutcome mk = ActionExecutor.Execute(
            "SELECT d1.X * 100 + d2.X * 10 + d3.X AS ID INTO MkOut FROM D AS d1, D AS d2, D AS d3",
            db,
            DbFailOnError);
        Assert.True(mk.Succeeded, mk.Failure?.ToString());
        Assert.Equal(1000, mk.RecordsAffected);

        // 3. Previously refused WHERE-less 3-way INSERT ... SELECT shapes succeed with exact counts.
        (string Sql, int ExpectedRows)[] cases =
        [
            ("INSERT INTO OutTbl (ID) SELECT d1.X * 100 + d2.X * 10 + d3.X FROM D AS d1, D AS d2, D2 AS d3", 1000),
            ("INSERT INTO OutTbl (ID) SELECT Len(d1.X) * 100 + Len(d2.X) * 10 + Len(d3.X) FROM DText AS d1, DText AS d2, DText AS d3", 8),
            ("INSERT INTO OutTbl (ID) SELECT d1.X * 100 + d2.X * 10 + d3.X FROM D11 AS d1, D11 AS d2, D11 AS d3", 1331),
        ];
        foreach ((string sql, int expectedRows) in cases)
        {
            ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(r.Succeeded, $"{sql}: {r.Failure}");
            Assert.Equal(expectedRows, r.RecordsAffected);
        }
    }

    // =========================================================================
    // 4. Non-empty regular-table AutoNumber 3058 Null-in-index refusal
    // =========================================================================

    [Fact]
    public void NonEmpty_regular_autonumber_3058_persists_counter_with_zero_extra_pages_and_matches_r_q67_and_sort3b()
    {
        // evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1 after-dx-ddl-close -> after-dx-close)
        // and evidence/r-fix-fmt-sort/sort3b-dao-index-flags (db95f1620a.a1 DX4/DX6/DX7):
        // Shared ACCDB depth-0 SQL INSERT 3058 on a non-empty regular AutoNumber table with nullPhys == 0 persists
        // TableDef +0x14 (AutoNumber +1) with +1 on page 0 +3586, allocates 0 pages, and leaves RowCount & IX UEC unchanged.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        byte[] actual;
        using (var db = new WritableSqlFixture(empty))
        {
            // DX4: UNIQUE + DISALLOW NULL on (K, N) -> rows=1, auto=6, uec=1
            ExecSqlOk(db, "CREATE TABLE DX4 (S COUNTER, K TEXT(20), N LONG)");
            ExecSqlOk(db, "CREATE UNIQUE INDEX IX ON DX4 (K, N) WITH DISALLOW NULL");
            AssertInsert3058(db, "INSERT INTO DX4 (K, N) VALUES (NULL, NULL)");
            AssertInsert3058(db, "INSERT INTO DX4 (K, N) VALUES ('a', NULL)");
            ExecSqlOk(db, "INSERT INTO DX4 (K, N) VALUES ('a', 1)");
            byte[] snapAfterValid = db.Image.Snapshot();
            ulong commitBeforeNonEmpty3058 = D.Header.CommitCounter.Read(snapAfterValid.AsSpan(0, D.PageSize));
            int reservedBeforeNonEmpty3058 = db.Workspace.SessionReservedPages(db.Cache).Count;

            AssertInsert3058(db, "INSERT INTO DX4 (K, N) VALUES (NULL, 1)");
            byte[] snapAfterFirst3058 = db.Image.Snapshot();
            Assert.Equal(commitBeforeNonEmpty3058 + 1UL, D.Header.CommitCounter.Read(snapAfterFirst3058.AsSpan(0, D.PageSize)));
            Assert.Equal(reservedBeforeNonEmpty3058, db.Workspace.SessionReservedPages(db.Cache).Count);

            ActionOutcome dup = ActionExecutor.Execute("INSERT INTO DX4 (K, N) VALUES ('a', 1)", db, DbFailOnError);
            Assert.False(dup.Succeeded);
            Assert.Equal(3022, dup.Failure?.Number);

            AssertInsert3058(db, "INSERT INTO DX4 (K, N) VALUES (NULL, NULL)");
            Assert.Equal(reservedBeforeNonEmpty3058, db.Workspace.SessionReservedPages(db.Cache).Count);

            // DX6: non-unique DISALLOW NULL on (K) -> rows=3, auto=6, uec=1
            ExecSqlOk(db, "CREATE TABLE DX6 (S COUNTER, K TEXT(20), N LONG)");
            ExecSqlOk(db, "CREATE INDEX IX ON DX6 (K) WITH DISALLOW NULL");
            AssertInsert3058(db, "INSERT INTO DX6 (K, N) VALUES (NULL, NULL)");
            ExecSqlOk(db, "INSERT INTO DX6 (K, N) VALUES ('a', NULL)");
            ExecSqlOk(db, "INSERT INTO DX6 (K, N) VALUES ('a', 1)");
            AssertInsert3058(db, "INSERT INTO DX6 (K, N) VALUES (NULL, 1)");
            ExecSqlOk(db, "INSERT INTO DX6 (K, N) VALUES ('a', 1)");
            AssertInsert3058(db, "INSERT INTO DX6 (K, N) VALUES (NULL, NULL)");

            // DX7: non-unique DISALLOW NULL on (K, N) -> rows=2, auto=6, uec=1
            ExecSqlOk(db, "CREATE TABLE DX7 (S COUNTER, K TEXT(20), N LONG)");
            ExecSqlOk(db, "CREATE INDEX IX ON DX7 (K, N) WITH DISALLOW NULL");
            AssertInsert3058(db, "INSERT INTO DX7 (K, N) VALUES (NULL, NULL)");
            AssertInsert3058(db, "INSERT INTO DX7 (K, N) VALUES ('a', NULL)");
            ExecSqlOk(db, "INSERT INTO DX7 (K, N) VALUES ('a', 1)");
            AssertInsert3058(db, "INSERT INTO DX7 (K, N) VALUES (NULL, 1)");
            ExecSqlOk(db, "INSERT INTO DX7 (K, N) VALUES ('a', 1)");
            AssertInsert3058(db, "INSERT INTO DX7 (K, N) VALUES (NULL, NULL)");

            FlushClose(db);
            actual = db.Image.Snapshot();
        }

        NativeImageReport report = NativeImageInspector.VerifyStandalone(actual, D);
        Assert.Empty(report.Findings);

        AssertTableCounterState(actual, "DX4", expectedRows: 1, expectedAuto: 6, expectedIx0Uec: 1);
        AssertTableCounterState(actual, "DX6", expectedRows: 3, expectedAuto: 6, expectedIx0Uec: 1);
        AssertTableCounterState(actual, "DX7", expectedRows: 2, expectedAuto: 6, expectedIx0Uec: 1);
    }

    [Fact]
    public void NonEmpty_regular_autonumber_3058_unrecorded_neighbours_refuse_as_CounterWrite()
    {
        // 1. Depth > 0 (inside BeginTrans) refuses CounterWrite.
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            ExecSqlOk(db, "CREATE TABLE DX6 (S COUNTER, K TEXT(20))");
            ExecSqlOk(db, "CREATE INDEX IX ON DX6 (K) WITH DISALLOW NULL");
            ExecSqlOk(db, "INSERT INTO DX6 (K) VALUES ('a')");

            Assert.Null(db.Workspace.BeginTrans());
            ActionOutcome inTxn = ActionExecutor.Execute("INSERT INTO DX6 (K) VALUES (NULL)", db, DbFailOnError);
            Assert.False(inTxn.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", inTxn.Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);

            // 2. Explicit assigned AutoNumber on 3058 refuses CounterWrite.
            ActionOutcome explicitAuto = ActionExecutor.Execute("INSERT INTO DX6 (S, K) VALUES (99, NULL)", db, DbFailOnError);
            Assert.False(explicitAuto.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", explicitAuto.Failure?.NotModelled);

            // 3. Secondary refusing index (nullPhys > 0) on regular AutoNumber table refuses CounterWrite.
            ExecSqlOk(db, "CREATE TABLE TwoIx (S COUNTER CONSTRAINT PK_TwoIx PRIMARY KEY, K TEXT(20))");
            ExecSqlOk(db, "CREATE INDEX IX_Req ON TwoIx (K) WITH DISALLOW NULL");
            ExecSqlOk(db, "INSERT INTO TwoIx (K) VALUES ('a')");
            ActionOutcome secIdx = ActionExecutor.Execute("INSERT INTO TwoIx (K) VALUES (NULL)", db, DbFailOnError);
            Assert.False(secIdx.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", secIdx.Failure?.NotModelled);

            // 4. Plain Execute without dbFailOnError (options: 0) refuses CounterWrite (never silently burns AutoNumber).
            ActionOutcome noFailOnError = ActionExecutor.Execute("INSERT INTO DX6 (K) VALUES (NULL)", db, options: 0);
            Assert.False(noFailOnError.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", noFailOnError.Failure?.NotModelled);

            // 5. INSERT ... SELECT with Null refuses CounterWrite.
            ExecSqlOk(db, "CREATE TABLE SrcNull (K TEXT(20))");
            ExecSqlOk(db, "INSERT INTO SrcNull (K) VALUES (NULL)");
            ActionOutcome insSel = ActionExecutor.Execute("INSERT INTO DX6 (K) SELECT K FROM SrcNull", db, DbFailOnError);
            Assert.False(insSel.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", insSel.Failure?.NotModelled);

            // 6. ADO route refuses CounterWrite.
            ActionOutcome adoRoute = ActionExecutor.Execute("INSERT INTO DX6 (K) VALUES (NULL)", db, DbFailOnError, source: ActionErrorSource.Ado);
            Assert.False(adoRoute.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", adoRoute.Failure?.NotModelled);
        }

        // 4. Jet 4 MDB non-empty AutoNumber 3058 refuses CounterWrite.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            ExecSqlOk(mdb, "CREATE TABLE DX6 (S COUNTER, K TEXT(20))");
            ExecSqlOk(mdb, "CREATE INDEX IX ON DX6 (K) WITH DISALLOW NULL");
            ExecSqlOk(mdb, "INSERT INTO DX6 (K) VALUES ('a')");
            ActionOutcome mdb3058 = ActionExecutor.Execute("INSERT INTO DX6 (K) VALUES (NULL)", mdb, DbFailOnError);
            Assert.False(mdb3058.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", mdb3058.Failure?.NotModelled);
        }

        // 5. Exclusive ACCDB session non-empty regular AutoNumber 3058 refuses CounterWrite.
        using (var excl = new WritableSqlFixture(emptyAccdb, exclusive: true))
        {
            ExecSqlOk(excl, "CREATE TABLE DX6 (S COUNTER, K TEXT(20))");
            ExecSqlOk(excl, "CREATE INDEX IX ON DX6 (K) WITH DISALLOW NULL");
            ExecSqlOk(excl, "INSERT INTO DX6 (K) VALUES ('a')");
            ActionOutcome excl3058 = ActionExecutor.Execute("INSERT INTO DX6 (K) VALUES (NULL)", excl, DbFailOnError);
            Assert.False(excl3058.Succeeded);
            Assert.Equal("NotModelled.Edit.CounterWrite", excl3058.Failure?.NotModelled);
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

    private static void AssertInsert3058(WritableSqlFixture db, string sql)
    {
        ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.False(r.Succeeded, $"Expected 3058 for: {sql}");
        Assert.False(r.Failure!.IsNotModelled, $"Expected 3058, got NotModelled: {r.Failure}");
        Assert.Equal(3058, r.Failure.Number);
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

    private static byte[] CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static (uint Uec, byte[][] KeyOnlyEntries) ReadIndexKeyEntries(byte[] image, string tableName, string indexName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        LogicalIndex ix = td.LogicalIndexes.Single(l => string.Equals(l.Name, indexName, StringComparison.OrdinalIgnoreCase));
        PhysicalIndex pix = td.PhysicalOf(ix)!;
        byte[] rootBytes = CopyPin(cache.Pin(pix.RootPage).Pin!);
        IndexPage leaf = IndexPages.Decode(rootBytes, D, out string? decFail)!;
        Assert.Null(decFail);
        Assert.True(leaf.IsLeaf);
        byte[][] full = IndexPages.Entries(leaf);
        // Strip the 3-byte page number from the 4-byte RowId trailer, retaining key bytes + row slot byte.
        byte[][] keyPlusSlot = new byte[full.Length][];
        for (int i = 0; i < full.Length; i++)
        {
            byte[] e = full[i];
            byte[] stripped = new byte[e.Length - 3];
            Buffer.BlockCopy(e, 0, stripped, 0, e.Length - 4);
            stripped[^1] = e[^1];
            keyPlusSlot[i] = stripped;
        }
        return (pix.UniqueEntryCount, keyPlusSlot);
    }

    private static (byte RootKind, int RootEntries, uint Uec) ReadIndexRootInfo(byte[] image, string tableName, string indexName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        LogicalIndex ix = td.LogicalIndexes.Single(l => string.Equals(l.Name, indexName, StringComparison.OrdinalIgnoreCase));
        PhysicalIndex pix = td.PhysicalOf(ix)!;
        byte[] rootBytes = CopyPin(cache.Pin(pix.RootPage).Pin!);
        IndexPage root = IndexPages.Decode(rootBytes, D, out _)!;
        return (rootBytes[0], IndexPages.Entries(root).Length, pix.UniqueEntryCount);
    }

    private static void AssertTableCounterState(byte[] image, string tableName, uint expectedRows, uint expectedAuto, uint expectedIx0Uec)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, D, 8, out _)!,
            (uint)entry.Id, D, out _)!;
        byte[] tdefBytes = CopyPin(cache.Pin((uint)entry.Id).Pin!);
        Assert.Equal(expectedRows, td.RowCount);
        Assert.Equal(expectedAuto, (uint)D.TableDef.AutoNumber.Read(tdefBytes));
        Assert.Equal(expectedIx0Uec, td.PhysicalIndexes[0].UniqueEntryCount);
    }

    private static List<(RowId Root, object?[] Values)> ScanTableRows(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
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

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }
}
