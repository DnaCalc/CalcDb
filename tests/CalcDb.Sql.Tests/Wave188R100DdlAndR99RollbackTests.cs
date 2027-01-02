using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 188 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-TXN-1</c>, <c>R-COMPLEX-1</c>):
/// kept-snapshot replays and negative-boundary proofs for:
/// <list type="number">
///   <item><c>evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb</c> (<c>d63ac5c958.a1</c>):
///     all 10 kept ACCDB and Jet 4 MDB snapshots across <c>CREATE TABLE</c> clause ordering (DAO vs ADO),
///     <c>ALTER COLUMN</c> numeric widen/narrow/banker's rounding/3464 overflow, text/memo silent truncation,
///     <c>NOT NULL</c>/<c>NULL</c>/omitted nullability, <c>ADD</c>/<c>DROP CONSTRAINT</c> <c>UNIQUE</c> &amp;
///     <c>FOREIGN KEY</c> (3022/3379/3289/ADO CASCADE 4352), and multi-table <c>DROP TABLE D1, D2</c>.</item>
///   <item><c>evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb</c> (<c>b54d52d4a0.a1</c>):
///     ACCDB call 77 and Jet 4 MDB call 170 depth-1 <c>ws.Rollback()</c> combining disjoint DML <c>INSERT INTO U</c> +
///     <c>ALTER TABLE U2 ADD COLUMN</c> + allocating <c>CREATE INDEX IX_U2N ON U2 (N)</c>, matching kept
///     <c>accdb-after-close</c> and <c>mdb-after-close</c> with 0 findings and exact page 0 <c>0xE02</c> / page 1 parity.</item>
///   <item><c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c> (<c>c0d0f99ec8.a1</c>):
///     SQL <c>DELETE</c> single-row (<c>dbFailOnError=128</c>), multi-row (<c>option=0</c>), all-rows (<c>option=0</c>),
///     and empty-table (<c>option=128</c>) + <see cref="DatabaseCompactor.Compact"/> matching kept snapshots with 0 findings.</item>
/// </list>
/// </summary>
public sealed class Wave188R100DdlAndR99RollbackTests
{
    private const int DbFailOnError = 128;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("accdb", FileFormat.Ace2007)]
    [InlineData("mdb", FileFormat.Jet4)]
    public void R_q100_ddl_alter_and_multidrop_replays_all_10_kept_snapshots_with_zero_findings(string prefix, FileFormat format)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q100-ready-gate",
            "ddl-alter-and-multidrop-edges-accdb-mdb");

        byte[] oracleG1 = snaps[$"{prefix}-after-g1-create"];
        byte[] oracleG2 = snaps[$"{prefix}-after-g2-alter"];
        byte[] oracleG3Add = snaps[$"{prefix}-after-g3-addcon"];
        byte[] oracleG3Drop = snaps[$"{prefix}-after-g3-dropcon"];
        byte[] oracleG4 = snaps[$"{prefix}-after-g4-drop"];

        byte[] working = format == FileFormat.Ace2007
            ? NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D)
            : NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);

        // ---- Group 1: CREATE TABLE clause ordering & DAO vs ADO admission ----
        using (var db1 = new WritableSqlFixture(working))
        {
            AssertAce(ActionExecutor.Execute(
                "CREATE TABLE C1 (ID LONG CONSTRAINT PK_C1 PRIMARY KEY, S1 TEXT(20) WITH COMPRESSION, S2 TEXT(20) NOT NULL WITH COMPRESSION, M1 MEMO WITH COMPRESSION)",
                db1, DbFailOnError), 3290);
            AssertAce(ActionExecutor.Execute(
                "CREATE TABLE C1_Ord (ID LONG CONSTRAINT PK_C1O PRIMARY KEY, S1 TEXT(20) WITH COMPRESSION NOT NULL)",
                db1, DbFailOnError), 3290);
            AssertAce(ActionExecutor.Execute(
                "CREATE TABLE C_Def_Dao (ID LONG CONSTRAINT PK_CDD PRIMARY KEY, N LONG DEFAULT 7)",
                db1, DbFailOnError), 3290);
            FlushClose(db1);
            working = db1.Image.Snapshot();
        }
        using (var cn1 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute(
                "CREATE TABLE C_Ado_Ok (ID LONG CONSTRAINT PK_CAO PRIMARY KEY, N LONG DEFAULT 7 NOT NULL, S1 TEXT(20) WITH COMPRESSION, S2 TEXT(20) WITH COMPRESSION NOT NULL, S3 TEXT(20) WITH COMPRESSION DEFAULT 'hi', S4 TEXT(20) WITH COMPRESSION DEFAULT 'hi' NOT NULL, M1 MEMO WITH COMPRESSION DEFAULT 'memo')",
                cn1, DbFailOnError, source: ActionErrorSource.Ado));
            AssertAce(ActionExecutor.Execute(
                "CREATE TABLE C_Ado_Bad1 (ID LONG CONSTRAINT PK_CAB1 PRIMARY KEY, S1 TEXT(20) NOT NULL WITH COMPRESSION)",
                cn1, DbFailOnError, source: ActionErrorSource.Ado), 3290);
            AssertOk(ActionExecutor.Execute(
                "CREATE TABLE C_Ado_Bad2 (ID LONG CONSTRAINT PK_CAB2 PRIMARY KEY, N LONG NOT NULL DEFAULT 7)",
                cn1, DbFailOnError, source: ActionErrorSource.Ado));
            AssertAce(ActionExecutor.Execute(
                "CREATE TABLE C_Ado_Bad3 (ID LONG CONSTRAINT PK_CAB3 PRIMARY KEY, S1 TEXT(20) DEFAULT 'ok' WITH COMPRESSION)",
                cn1, DbFailOnError, source: ActionErrorSource.Ado), 3290);
            FlushClose(cn1);
            working = cn1.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-g1-create", oracleG1, working);

        // ---- Group 2: ALTER COLUMN numeric/text/memo/NOT NULL edges ----
        using (var db2 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TNum (ID LONG CONSTRAINT PK_TN PRIMARY KEY, V BYTE)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNum (ID, V) VALUES (1, 10)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNum (ID, V) VALUES (2, 200)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNum (ID, V) VALUES (3, Null)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V SHORT", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V LONG", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V DOUBLE", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNum (ID, V) VALUES (4, 70000.5)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V LONG", db2, DbFailOnError));
            AssertAce(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V SHORT", db2, DbFailOnError), 3464);
            AssertAce(ActionExecutor.Execute("ALTER TABLE TNum ALTER COLUMN V BYTE", db2, DbFailOnError), 3464);

            // Banker's rounding verified: 70000.5 -> 70000.
            Assert.Equal([10, 200, null, 70000], QueryInts(db2, "SELECT V FROM TNum ORDER BY ID"));

            if (format == FileFormat.Ace2007)
            {
                AssertOk(ActionExecutor.Execute("CREATE TABLE TNum2 (ID LONG CONSTRAINT PK_TN2 PRIMARY KEY, V DOUBLE)", db2, DbFailOnError));
                AssertOk(ActionExecutor.Execute("INSERT INTO TNum2 (ID, V) VALUES (1, 12.6)", db2, DbFailOnError));
                AssertOk(ActionExecutor.Execute("INSERT INTO TNum2 (ID, V) VALUES (2, 200.4)", db2, DbFailOnError));
                AssertOk(ActionExecutor.Execute("ALTER TABLE TNum2 ALTER COLUMN V LONG", db2, DbFailOnError));
                AssertOk(ActionExecutor.Execute("ALTER TABLE TNum2 ALTER COLUMN V SHORT", db2, DbFailOnError));
                AssertOk(ActionExecutor.Execute("ALTER TABLE TNum2 ALTER COLUMN V BYTE", db2, DbFailOnError));
                Assert.Equal([13, 200], QueryInts(db2, "SELECT V FROM TNum2 ORDER BY ID"));
            }

            AssertOk(ActionExecutor.Execute("CREATE TABLE TTxtPop (ID LONG CONSTRAINT PK_TTP PRIMARY KEY, S TEXT(10))", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TTxtPop (ID, S) VALUES (1, 'abcdefghij')", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TTxtPop (ID, S) VALUES (2, Null)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtPop ALTER COLUMN S TEXT(50)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtPop ALTER COLUMN S TEXT(5)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtPop ALTER COLUMN S MEMO", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TTxtPop (ID, S) VALUES (3, String(100, 'z'))", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtPop ALTER COLUMN S TEXT(50)", db2, DbFailOnError));
            string?[] actualTexts = QueryTexts(db2, "SELECT S FROM TTxtPop ORDER BY ID");
            Assert.Equal(3, actualTexts.Length);
            Assert.Equal("abcde", actualTexts[0]);
            Assert.Null(actualTexts[1]);
            Assert.Equal(new string('z', 50), actualTexts[2]);

            AssertOk(ActionExecutor.Execute("CREATE TABLE TTxtEmp (ID LONG CONSTRAINT PK_TTE PRIMARY KEY, S TEXT(10))", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtEmp ALTER COLUMN S TEXT(50)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtEmp ALTER COLUMN S TEXT(5)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtEmp ALTER COLUMN S MEMO", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxtEmp ALTER COLUMN S TEXT(50)", db2, DbFailOnError));

            AssertOk(ActionExecutor.Execute("CREATE TABLE TNN (ID LONG CONSTRAINT PK_TNN PRIMARY KEY, V LONG)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNN (ID, V) VALUES (1, 10)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNN (ID, V) VALUES (2, 20)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNN ALTER COLUMN V LONG NOT NULL", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNN ALTER COLUMN V LONG NULL", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNN ALTER COLUMN V LONG", db2, DbFailOnError));

            AssertOk(ActionExecutor.Execute("CREATE TABLE TNN_Null (ID LONG CONSTRAINT PK_TNNN PRIMARY KEY, V LONG)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNN_Null (ID, V) VALUES (1, 10)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TNN_Null (ID, V) VALUES (2, Null)", db2, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNN_Null ALTER COLUMN V LONG NOT NULL", db2, DbFailOnError));
            AssertAce(ActionExecutor.Execute("INSERT INTO TNN_Null (ID, V) VALUES (3, Null)", db2, DbFailOnError), 3314);
            FlushClose(db2);
            working = db2.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-g2-alter", oracleG2, working);

        // ---- Group 3a: ADD CONSTRAINT UNIQUE & FOREIGN KEY (DAO & ADO CASCADE) ----
        using (var db3 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY, Code TEXT(10))", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO P (ID, Code) VALUES (1, 'A')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO P (ID, Code) VALUES (2, 'B')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE CE (ID LONG CONSTRAINT PK_CE PRIMARY KEY, PID LONG, U TEXT(10))", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE CP (ID LONG CONSTRAINT PK_CP PRIMARY KEY, PID LONG, U TEXT(10))", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP (ID, PID, U) VALUES (1, 1, 'x')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP (ID, PID, U) VALUES (2, 2, 'y')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE CP_Dup (ID LONG CONSTRAINT PK_CPD PRIMARY KEY, PID LONG, U TEXT(10))", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP_Dup (ID, PID, U) VALUES (1, 1, 'x')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP_Dup (ID, PID, U) VALUES (2, 1, 'x')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE CP_Orph (ID LONG CONSTRAINT PK_CPO PRIMARY KEY, PID LONG, U TEXT(10))", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP_Orph (ID, PID, U) VALUES (1, 99, 'x')", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CE ADD CONSTRAINT UQ_CE_U UNIQUE (U)", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP ADD CONSTRAINT UQ_CP_U UNIQUE (U)", db3, DbFailOnError));
            AssertAce(ActionExecutor.Execute("ALTER TABLE CP_Dup ADD CONSTRAINT UQ_CPD_U UNIQUE (U)", db3, DbFailOnError), 3022);
            AssertOk(ActionExecutor.Execute("ALTER TABLE CE ADD CONSTRAINT FK_CE_P FOREIGN KEY (PID) REFERENCES P (ID)", db3, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP ADD CONSTRAINT FK_CP_P FOREIGN KEY (PID) REFERENCES P (ID)", db3, DbFailOnError));
            AssertAce(ActionExecutor.Execute("ALTER TABLE CP_Orph ADD CONSTRAINT FK_CPO_P FOREIGN KEY (PID) REFERENCES P (ID)", db3, DbFailOnError), 3379);
            AssertAce(ActionExecutor.Execute("ALTER TABLE CE ADD CONSTRAINT FK_CE_CAS FOREIGN KEY (PID) REFERENCES P (ID) ON DELETE CASCADE ON UPDATE CASCADE", db3, DbFailOnError), 3289);
            FlushClose(db3);
            working = db3.Image.Snapshot();
        }
        using (var cn3 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE CE_Cas (ID LONG CONSTRAINT PK_CEC PRIMARY KEY, PID LONG)", cn3, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE CP_Cas (ID LONG CONSTRAINT PK_CPC PRIMARY KEY, PID LONG)", cn3, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("INSERT INTO CP_Cas (ID, PID) VALUES (1, 1)", cn3, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CE_Cas ADD CONSTRAINT FK_CEC_P FOREIGN KEY (PID) REFERENCES P (ID) ON DELETE CASCADE ON UPDATE CASCADE", cn3, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP_Cas ADD CONSTRAINT FK_CPC_P FOREIGN KEY (PID) REFERENCES P (ID) ON DELETE CASCADE ON UPDATE CASCADE", cn3, DbFailOnError, source: ActionErrorSource.Ado));
            FlushClose(cn3);
            working = cn3.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-g3-addcon", oracleG3Add, working);

        // ---- Group 3b: DROP CONSTRAINT UNIQUE & FOREIGN KEY (including CASCADE) ----
        using (var db3d = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE CE DROP CONSTRAINT UQ_CE_U", db3d, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP DROP CONSTRAINT UQ_CP_U", db3d, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CE DROP CONSTRAINT FK_CE_P", db3d, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP DROP CONSTRAINT FK_CP_P", db3d, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE CP_Cas DROP CONSTRAINT FK_CPC_P", db3d, DbFailOnError));
            FlushClose(db3d);
            working = db3d.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-g3-dropcon", oracleG3Drop, working);

        // ---- Group 4: Multi-table DROP TABLE D1, D2 (DAO & ADO) ----
        using (var db4 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE D1 (ID LONG)", db4, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE D2 (ID LONG)", db4, DbFailOnError));
            AssertOk(ActionExecutor.Execute("DROP TABLE D1, D2", db4, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE D3 (ID LONG)", db4, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE D4 (ID LONG)", db4, DbFailOnError));
            FlushClose(db4);
            working = db4.Image.Snapshot();
        }
        using (var cn4 = new WritableSqlFixture(working))
        {
            AssertOk(ActionExecutor.Execute("DROP TABLE D3, D4", cn4, DbFailOnError, source: ActionErrorSource.Ado));
            FlushClose(cn4);
            working = cn4.Image.Snapshot();
        }
        using (var db4c = new WritableSqlFixture(working))
        {
            AssertAce(ActionExecutor.Execute("DROP TABLE D1", db4c, DbFailOnError), 3376);
            AssertAce(ActionExecutor.Execute("DROP TABLE D3", db4c, DbFailOnError), 3376);
            FlushClose(db4c);
            working = db4c.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-g4-drop", oracleG4, working);
    }

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void R_q99_depth1_disjoint_dml_insert_plus_addcol_and_createindex_rollback_matches_kept_snapshots(string prefix)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q99-ready-gate",
            "lock-xproc-pessimistic-seechanges-ddl-accdb-mdb");

        byte[] openBeforeRb = snaps[$"{prefix}-txn-ddl-open"];
        byte[] oracleAfterClose = snaps[$"{prefix}-after-close"];

        byte[] actualAfterClose;
        using (var db = new WritableSqlFixture((byte[])openBeforeRb.Clone(), exclusive: false))
        {
            Assert.Null(db.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("INSERT INTO U (ID, N, W) VALUES (10, 100, 'txn')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE U2 ADD COLUMN Za LONG", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", db, DbFailOnError));

            // In-txn visibility: U sees row 10, U2 sees Za and IX_U2N, 0 bytes written on disk.
            Assert.Equal(openBeforeRb, db.Image.Snapshot());

            // Call 77 (ACCDB) / call 170 (MDB): ws.Rollback() succeeds and rolls back DML + ALTER + CREATE INDEX.
            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            db.OnSchemaPublished(db.PageCount);

            Assert.Equal([1, 2], QueryInts(db, "SELECT ID FROM U ORDER BY ID"));
            Assert.Equal(["ID", "N", "W"], db.Table("U2")!.Columns.Select(c => c.Name).ToArray());
            Assert.DoesNotContain(db.Table("U2")!.LogicalIndexes, ix => ix.Name == "IX_U2N");

            // Calls 85-88 (ACCDB) / 178-181 (MDB): post-rollback DDL on H and H2, then Close.
            AssertOk(ActionExecutor.Execute("DROP INDEX IX_HK ON H", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE H ADD COLUMN Z1 LONG", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE H DROP COLUMN W", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("DROP TABLE H2", db, DbFailOnError));
            FlushClose(db);
            actualAfterClose = db.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(actualAfterClose, D).Problems);
        AssertNativeImageMatched($"{prefix}-after-close", oracleAfterClose, actualAfterClose);
        // Verify exact page-0 session commit counter delta (0x01 -> 0x07 = +6 commits: Rollback + 4 DDL + Close).
        Assert.Equal(oracleAfterClose[3586], actualAfterClose[3586]);
        // Verify exact page-1 global usage map bitmap parity.
        Assert.Equal(
            oracleAfterClose[(D.PageSize + 0xFC0)..(D.PageSize + 0xFD0)],
            actualAfterClose[(D.PageSize + 0xFC0)..(D.PageSize + 0xFD0)]);
    }

    [Fact]
    public void R_q99_rollback_negative_boundaries_stay_refused_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q99-ready-gate",
            "lock-xproc-pessimistic-seechanges-ddl-accdb-mdb");
        byte[] accdbOpen = snaps["accdb-txn-ddl-open"];

        // 1. Disjoint DML UPDATE + ALTER ADD COLUMN + CREATE INDEX stays refused by name.
        using (var dbUpd = new WritableSqlFixture((byte[])accdbOpen.Clone(), exclusive: false))
        {
            Assert.Null(dbUpd.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("UPDATE U SET N = 999 WHERE ID = 1", dbUpd, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE U2 ADD COLUMN Za LONG", dbUpd, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", dbUpd, DbFailOnError));
            ResolutionOutcome rb = dbUpd.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }

        // 2. Disjoint DML DELETE + ALTER ADD COLUMN + CREATE INDEX stays refused by name.
        using (var dbDel = new WritableSqlFixture((byte[])accdbOpen.Clone(), exclusive: false))
        {
            Assert.Null(dbDel.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("DELETE FROM U WHERE ID = 2", dbDel, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE U2 ADD COLUMN Za LONG", dbDel, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", dbDel, DbFailOnError));
            ResolutionOutcome rb = dbDel.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }

        // 3. Disjoint DML INSERT + CREATE INDEX WITHOUT ALTER ADD COLUMN stays refused by name.
        using (var dbNoAdd = new WritableSqlFixture((byte[])accdbOpen.Clone(), exclusive: false))
        {
            Assert.Null(dbNoAdd.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("INSERT INTO U (ID, N, W) VALUES (10, 100, 'txn')", dbNoAdd, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", dbNoAdd, DbFailOnError));
            ResolutionOutcome rb = dbNoAdd.Workspace.Rollback();
            Assert.False(rb.Succeeded);
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }
    }

    [Fact]
    public void R_q101_sql_delete_and_compact_match_kept_snapshots_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q101-ready-gate",
            "edit-complex-row-delete-accdb");

        byte[] startAfterDao = snaps["after-dao-deletes"];
        byte[] oracleAfterSqlSingle = snaps["after-sql-single-delete"];
        byte[] oracleAfterSqlMultiAll = snaps["after-sql-multi-and-all-delete"];
        byte[] oracleAfterCompact = snaps["after-compact"];

        byte[] working = (byte[])startAfterDao.Clone();

        using (var db3 = new WritableSqlFixture(working))
        {
            ActionOutcome del3 = ActionExecutor.Execute("DELETE FROM TMix WHERE ID = 3", db3, DbFailOnError);
            AssertOk(del3);
            Assert.Equal(1, del3.RecordsAffected);
            FlushClose(db3);
            working = db3.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched("sql-single-delete", oracleAfterSqlSingle, working);

        using (var db4 = new WritableSqlFixture(working))
        {
            ActionOutcome del45 = ActionExecutor.Execute("DELETE FROM TMix WHERE ID IN (4, 5)", db4, options: 0);
            AssertOk(del45);
            Assert.Equal(2, del45.RecordsAffected);

            ActionOutcome delAll1 = ActionExecutor.Execute("DELETE FROM TAll", db4, options: 0);
            AssertOk(delAll1);
            Assert.Equal(2, delAll1.RecordsAffected);

            ActionOutcome delAll2 = ActionExecutor.Execute("DELETE FROM TAll", db4, DbFailOnError);
            AssertOk(delAll2);
            Assert.Equal(0, delAll2.RecordsAffected);

            FlushClose(db4);
            working = db4.Image.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched("sql-multi-and-all-delete", oracleAfterSqlMultiAll, working);

        CompactResult compacted = DatabaseCompactor.Compact(working, new CompactRequest(TargetFormat: FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag}: {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);
        AssertNativeImageMatched("sql-after-compact", oracleAfterCompact, compacted.Image!);
    }

    [Fact]
    public void Wave188_negative_boundaries_refuse_unrecorded_neighbours_cleanly()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);

        // Finding 1: unrecorded numeric ALTER COLUMN successes & 3464 overflow arms stay refused by name.
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TN (ID LONG CONSTRAINT PK_TN PRIMARY KEY, L LONG, S SHORT, D DOUBLE)", db));
            AssertOk(ActionExecutor.Execute("INSERT INTO TN (ID, L, S, D) VALUES (1, 10, 1000, 1000000000000)", db));
            byte[] snap = db.Image.Snapshot();

            // In-range LONG -> BYTE (ACCDB): never recorded (only 3464 overflow was recorded).
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TN ALTER COLUMN L BYTE", db).Failure?.NotModelled);
            // Overflow SHORT -> BYTE (ACCDB): 3464 is not recorded for Short -> Byte.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TN ALTER COLUMN S BYTE", db).Failure?.NotModelled);
            // Overflow DOUBLE -> LONG (ACCDB): 3464 is not recorded for Double -> Long.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TN ALTER COLUMN D LONG", db).Failure?.NotModelled);
            Assert.Equal(snap, db.Image.Snapshot());
        }

        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TMN (ID LONG CONSTRAINT PK_TMN PRIMARY KEY, L LONG, S SHORT, V LONG)", mdb));
            AssertOk(ActionExecutor.Execute("INSERT INTO TMN (ID, L, S, V) VALUES (1, 10, 10, 5)", mdb));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TMNEmpty (ID LONG CONSTRAINT PK_TMNE PRIMARY KEY, V LONG)", mdb));
            byte[] snap = mdb.Image.Snapshot();

            // MDB in-range LONG -> SHORT, in-range LONG -> BYTE, and SHORT -> BYTE are not recorded.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TMN ALTER COLUMN L SHORT", mdb).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TMN ALTER COLUMN L BYTE", mdb).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TMN ALTER COLUMN S BYTE", mdb).Failure?.NotModelled);
            // Finding 4: empty MDB ClearRequiredNoOp and omitted-nullability on nullable column stay refused.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TMNEmpty ALTER COLUMN V LONG NULL", mdb).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE TMN ALTER COLUMN V LONG", mdb).Failure?.NotModelled);
            Assert.Equal(snap, mdb.Image.Snapshot());
        }

        // Finding 2 & Finding 3: fresh-session / exclusive SQL orphan FK 3379, exclusive ADO FK, and 1-to-1 PK-overlapping ADO FK stay refused.
        byte[] orphanSeed;
        using (var setup = new WritableSqlFixture(emptyAccdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", setup));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG)", setup));
            AssertOk(ActionExecutor.Execute("INSERT INTO C (ID, PID) VALUES (1, 99)", setup));
            FlushClose(setup);
            orphanSeed = setup.Image.Snapshot();
        }
        using (var fresh = new WritableSqlFixture(orphanSeed))
        {
            byte[] snap = fresh.Image.Snapshot();
            // Fresh shared session (no prior page-1 reservation) SQL orphan FK stays refused by name.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE C ADD CONSTRAINT FK_C_P FOREIGN KEY (PID) REFERENCES P (ID)", fresh).Failure?.NotModelled);
            // 1-to-1 PK-overlapping ADO CASCADE FK stays refused by name.
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE C ADD CONSTRAINT FK_C_PK FOREIGN KEY (ID) REFERENCES P (ID) ON DELETE CASCADE ON UPDATE CASCADE", fresh, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal(snap, fresh.Image.Snapshot());
        }
        using (var excl = new WritableSqlFixture(orphanSeed, exclusive: true))
        {
            byte[] snap = excl.Image.Snapshot();
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE C ADD CONSTRAINT FK_C_P FOREIGN KEY (PID) REFERENCES P (ID)", excl).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE C ADD CONSTRAINT FK_C_ADO FOREIGN KEY (PID) REFERENCES P (ID) ON DELETE CASCADE ON UPDATE CASCADE", excl, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal(snap, excl.Image.Snapshot());
        }

        // Finding 5: shared Jet 4 MDB non-last DROP CONSTRAINT on PK/UNIQUE is now recorded in evidence/r-q128-ddl-targeted/drop-constraint-*-mdb;
        // shared Jet 4 MDB non-last DROP INDEX on a plain non-unique index stays refused by name.
        using (var mdbPk = new WritableSqlFixture(emptyMdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TPk (ID LONG CONSTRAINT PK_TPk PRIMARY KEY, X LONG, Y LONG)", mdbPk));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_X ON TPk (X)", mdbPk));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_Y ON TPk (Y)", mdbPk));
            byte[] snap = mdbPk.Image.Snapshot();
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("DROP INDEX IX_X ON TPk", mdbPk).Failure?.NotModelled);
            Assert.Equal(snap, mdbPk.Image.Snapshot());
        }

        // Finding 6: r-q99 rollback rejects DML INSERT + ALTER DROP COLUMN + CREATE INDEX and 2-table DML INSERT + ALTER ADD COLUMN + CREATE INDEX.
        byte[] r99Seed;
        using (var setup = new WritableSqlFixture(emptyAccdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, V LONG)", setup));
            AssertOk(ActionExecutor.Execute("CREATE TABLE U2 (ID LONG CONSTRAINT PK_U2 PRIMARY KEY, N LONG, W LONG)", setup));
            AssertOk(ActionExecutor.Execute("CREATE TABLE U3 (ID LONG CONSTRAINT PK_U3 PRIMARY KEY, V LONG)", setup));
            FlushClose(setup);
            r99Seed = setup.Image.Snapshot();
        }
        using (var rbNoAddCol = new WritableSqlFixture(r99Seed))
        {
            Assert.Null(rbNoAddCol.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("INSERT INTO U (ID, V) VALUES (1, 10)", rbNoAddCol));
            Assert.Equal("NotModelled.TransactionalDdlOverlay", ActionExecutor.Execute("ALTER TABLE U2 DROP COLUMN W", rbNoAddCol).Failure?.NotModelled);
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", rbNoAddCol));
            ResolutionOutcome rb = rbNoAddCol.Workspace.Rollback();
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }
        using (var rbTwoDml = new WritableSqlFixture(r99Seed))
        {
            Assert.Null(rbTwoDml.Workspace.BeginTrans());
            AssertOk(ActionExecutor.Execute("INSERT INTO U (ID, V) VALUES (1, 10)", rbTwoDml));
            AssertOk(ActionExecutor.Execute("INSERT INTO U3 (ID, V) VALUES (1, 20)", rbTwoDml));
            AssertOk(ActionExecutor.Execute("ALTER TABLE U2 ADD COLUMN Z LONG", rbTwoDml));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_U2N ON U2 (N)", rbTwoDml));
            ResolutionOutcome rb = rbTwoDml.Workspace.Rollback();
            Assert.Equal(MutationOpen.Publication, rb.Open);
        }
    }

    private static void AssertOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString() ?? "Action failed");

    private static void AssertAce(ActionOutcome outcome, int expectedNumber)
    {
        Assert.False(outcome.Succeeded, $"Expected ACE {expectedNumber}, but succeeded.");
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, $"Expected ACE {expectedNumber}, got NotModelled: {outcome.Failure.NotModelled} ({outcome.Failure.Message})");
        Assert.Equal(expectedNumber, outcome.Failure.Number);
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.PageCount);
        }
    }

    private static int?[] QueryInts(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? openFail)!;
        Assert.Null(openFail);
        var values = new List<int?>();
        for (; !cur.Eof; cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail));
            Assert.Null(readFail);
            values.Add(v.Vt is 0 or 1 ? null : (int)v.Int64);
        }
        return [.. values];
    }

    private static string?[] QueryTexts(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? openFail)!;
        Assert.Null(openFail);
        var values = new List<string?>();
        for (; !cur.Eof; cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail));
            Assert.Null(readFail);
            values.Add(v.Vt is 0 or 1 ? null : (v.Pointer == 0 ? "" : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(v.Pointer)));
        }
        return [.. values];
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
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
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }
}
