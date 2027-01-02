using System.Text.Json;
using System.Text.RegularExpressions;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using System.Runtime.InteropServices;
using CalcDb.Values.Scalar;
using CalcDb.Expressions;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 197 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>II-11 §28</c>):
/// <list type="bullet">
/// <item>Deliverable 1 (<c>evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb</c>
/// <c>193db78bf7.a1</c>): multiple FKs in one <c>CREATE TABLE</c>, unnamed inline and table-level FKs alongside PK
/// (<c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>), combined <c>PK + FK + UNIQUE + NOT NULL</c> on DAO and ADO,
/// self-referencing FK on DAO and ADO, DAO <c>ON DELETE/UPDATE CASCADE</c> -> ACE 3289, and ADO
/// <c>ON UPDATE CASCADE ON DELETE CASCADE</c> (<c>Attributes=4352</c> / <c>0x1100</c>) with cascading UPDATE/DELETE
/// enforcement across ACCDB and Jet 4 MDB (0 structural findings against all 6 post-parent kept snapshots).</item>
/// <item>Deliverable 2 (<c>evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb</c>
/// <c>12d4695c51.a1</c>): <c>ALTER TABLE ADD COLUMN</c> (DAO 3293 on DEFAULT/WITH COMPRESSION, DAO populated
/// <c>LONG NOT NULL</c>, empty <c>DOUBLE NOT NULL</c>, <c>LONG NULL</c>; ADO <c>DEFAULT 7 NOT NULL</c> and
/// <c>NOT NULL DEFAULT 7</c> leaving existing rows NULL), <c>ALTER COLUMN S TEXT(n)</c> (DAO widen/narrow/truncation,
/// explicit NULL preserving Required, same-size no-op; ADO widen and overflow narrowing -> ACE 3163),
/// <c>ALTER COLUMN N DOUBLE</c> (empty, populated, indexed empty, indexed populated, empty PK, ADO populated + no-op),
/// and <c>DROP CONSTRAINT</c> on both ADO and DAO (FK/UNIQUE/PK, referenced PK -> 3281, missing -> 3755) across
/// ACCDB and Jet 4 MDB (0 structural findings against all 10 post-setup kept snapshots).</item>
/// <item>Deliverable 3 (<c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c>
/// <c>db321fee93.a1</c> step 280): Jet 4 MDB ADO <c>CREATE TABLE FT (... VBin VARBINARY(32) ...)</c> matching
/// <c>mdb-seeded</c> with 0 structural findings.</item>
/// </list>
/// </summary>
public sealed partial class Wave197R107DdlFkAlterAndR104MdbTests
{
    private const int DbFailOnError = 128;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 26, 10, 0, 0, DateTimeKind.Unspecified);

    [GeneratedRegex("^Rel_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$")]
    private static partial Regex GeneratedRelationNameRegex();

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void R_q107_ddl_fk_multi_unnamed_notnull_self_and_cascade_match_accdb_and_mdb_with_zero_findings(string format)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q107-ready-gate",
            "ddl-fk-multi-unnamed-and-notnull-accdb-mdb");

        // Phase 1: DAO DDL starting from after-parents snapshot.
        byte[] afterDaoDdl;
        using (var db = new WritableSqlFixture(snaps[$"{format}-after-parents"]))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Multi_Dao (ID LONG CONSTRAINT PK_CMD PRIMARY KEY, P1 LONG CONSTRAINT FK_MD1 REFERENCES P(ID), P2 LONG CONSTRAINT FK_MD2 REFERENCES P2(ID))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_MultiT_Dao (ID LONG CONSTRAINT PK_CMTD PRIMARY KEY, P1 LONG, P2 LONG, CONSTRAINT FK_MTD1 FOREIGN KEY (P1) REFERENCES P(ID), CONSTRAINT FK_MTD2 FOREIGN KEY (P2) REFERENCES P2(ID))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_UnnIn_Dao (ID LONG CONSTRAINT PK_CUID PRIMARY KEY, P1 LONG REFERENCES P(ID))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_UnnTb_Dao (ID LONG CONSTRAINT PK_CUTD PRIMARY KEY, P1 LONG, FOREIGN KEY (P1) REFERENCES P(ID))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Comb_Dao (ID LONG CONSTRAINT PK_CCD PRIMARY KEY, P1 LONG NOT NULL CONSTRAINT FK_CCD REFERENCES P(ID), Code TEXT(20) NOT NULL CONSTRAINT UQ_CCD UNIQUE)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_FkNN_Dao (ID LONG CONSTRAINT PK_CFND PRIMARY KEY, P1 LONG NOT NULL CONSTRAINT FK_CFND REFERENCES P(ID))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_FkUq_Dao (ID LONG CONSTRAINT PK_CFUD PRIMARY KEY, P1 LONG CONSTRAINT FK_CFUD REFERENCES P(ID), Code TEXT(20) CONSTRAINT UQ_CFUD UNIQUE)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Self_Dao (ID LONG CONSTRAINT PK_CSD PRIMARY KEY, ParentID LONG CONSTRAINT FK_CSD REFERENCES C_Self_Dao(ID))", db, DbFailOnError));

            AssertAceFailure(
                ActionExecutor.Execute("CREATE TABLE C_CasDel_Dao (ID LONG CONSTRAINT PK_CCDD PRIMARY KEY, P1 LONG CONSTRAINT FK_CCDD REFERENCES P(ID) ON DELETE CASCADE)", db, DbFailOnError),
                3289,
                "Syntax error in CONSTRAINT clause.");
            AssertAceFailure(
                ActionExecutor.Execute("CREATE TABLE C_CasUpd_Dao (ID LONG CONSTRAINT PK_CCUD PRIMARY KEY, P1 LONG CONSTRAINT FK_CCUD REFERENCES P(ID) ON UPDATE CASCADE)", db, DbFailOnError),
                3289,
                "Syntax error in CONSTRAINT clause.");
            AssertAceFailure(
                ActionExecutor.Execute("CREATE TABLE C_CasBoth_Dao (ID LONG CONSTRAINT PK_CCBD PRIMARY KEY, P1 LONG CONSTRAINT FK_CCBD REFERENCES P(ID) ON UPDATE CASCADE ON DELETE CASCADE)", db, DbFailOnError),
                3289,
                "Syntax error in CONSTRAINT clause.");

            FlushClose(db);
            afterDaoDdl = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-dao-ddl"], afterDaoDdl, $"{format}-after-dao-ddl");

        // Phase 2: ADO DDL on a fresh session.
        byte[] afterAdoDdl;
        using (var db = new WritableSqlFixture(afterDaoDdl))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Multi_Ado (ID LONG CONSTRAINT PK_CMA PRIMARY KEY, P1 LONG CONSTRAINT FK_MA1 REFERENCES P(ID), P2 LONG CONSTRAINT FK_MA2 REFERENCES P2(ID))", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_UnnIn_Ado (ID LONG CONSTRAINT PK_CUIA PRIMARY KEY, P1 LONG REFERENCES P(ID))", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_UnnTb_Ado (ID LONG CONSTRAINT PK_CUTA PRIMARY KEY, P1 LONG, FOREIGN KEY (P1) REFERENCES P(ID))", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Comb_Ado (ID LONG CONSTRAINT PK_CCA PRIMARY KEY, P1 LONG NOT NULL CONSTRAINT FK_CCA REFERENCES P(ID), Code TEXT(20) NOT NULL CONSTRAINT UQ_CCA UNIQUE)", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_Self_Ado (ID LONG CONSTRAINT PK_CSA PRIMARY KEY, ParentID LONG CONSTRAINT FK_CSA REFERENCES C_Self_Ado(ID))", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("CREATE TABLE C_CasBoth_Ado (ID LONG CONSTRAINT PK_CCBA PRIMARY KEY, P1 LONG CONSTRAINT FK_CCBA REFERENCES P(ID) ON UPDATE CASCADE ON DELETE CASCADE)", db, DbFailOnError, source: ActionErrorSource.Ado));

            FlushClose(db);
            afterAdoDdl = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-ado-ddl"], afterAdoDdl, $"{format}-after-ado-ddl");

        // Verify unnamed FK generated names and C_CasBoth_Ado Attributes=4352 (0x1100) in catalog metadata.
        using (var checkDb = new WritableSqlFixture(afterAdoDdl))
        {
            IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(checkDb.Cache, D, checkDb.Catalog, checkDb.PageCount, out _) ?? [];
            foreach (string tbl in new[] { "C_UnnIn_Dao", "C_UnnTb_Dao", "C_UnnIn_Ado", "C_UnnTb_Ado" })
            {
                Relationship rel = Assert.Single(rels, r => string.Equals(r.ForeignTable, tbl, StringComparison.OrdinalIgnoreCase));
                Assert.Matches(GeneratedRelationNameRegex(), rel.Name);
                TableDefinition td = checkDb.Table(tbl)!;
                LogicalIndex fkIdx = Assert.Single(td.LogicalIndexes, li => li.IndexType == 2 && li.RelatedTableType == 0x02);
                Assert.Equal(rel.Name, fkIdx.Name);
            }
            Relationship casRel = Assert.Single(rels, r => string.Equals(r.Name, "FK_CCBA", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(4352, casRel.Attributes);
        }

        // Phase 3: DML / RI / Cascade enforcement on a fresh session.
        byte[] afterDml;
        using (var db = new WritableSqlFixture(afterAdoDdl))
        {
            AssertOk(ActionExecutor.Execute("INSERT INTO C_Multi_Dao VALUES (1, 1, 10)", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Multi_Dao VALUES (2, 99, 10)", db, DbFailOnError), 3201);
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Multi_Dao VALUES (3, 1, 99)", db, DbFailOnError), 3201);

            AssertOk(ActionExecutor.Execute("INSERT INTO C_UnnIn_Dao VALUES (1, 1)", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_UnnIn_Dao VALUES (2, 99)", db, DbFailOnError), 3201);

            if (format == "accdb")
            {
                // 193db78bf7.a1 calls 102-103 run C_UnnTb_Dao DML on ACCDB only (MDB calls 203-225 skip C_UnnTb_Dao).
                AssertOk(ActionExecutor.Execute("INSERT INTO C_UnnTb_Dao VALUES (1, 1)", db, DbFailOnError));
                AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_UnnTb_Dao VALUES (2, 99)", db, DbFailOnError), 3201);
            }

            AssertOk(ActionExecutor.Execute("INSERT INTO C_Comb_Dao VALUES (1, 1, 'u1')", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Comb_Dao VALUES (2, 99, 'u2')", db, DbFailOnError), 3201);
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Comb_Dao VALUES (3, 1, 'u1')", db, DbFailOnError), 3022);
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Comb_Dao VALUES (4, NULL, 'u4')", db, DbFailOnError), 3314);

            AssertOk(ActionExecutor.Execute("INSERT INTO C_Self_Dao VALUES (1, NULL)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO C_Self_Dao VALUES (2, 1)", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Self_Dao VALUES (3, 99)", db, DbFailOnError), 3201);

            AssertOk(ActionExecutor.Execute("INSERT INTO C_Self_Ado VALUES (1, NULL)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO C_Self_Ado VALUES (2, 1)", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_Self_Ado VALUES (3, 99)", db, DbFailOnError), 3201);

            AssertOk(ActionExecutor.Execute("INSERT INTO C_CasBoth_Ado VALUES (1, 2)", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("INSERT INTO C_CasBoth_Ado VALUES (2, 99)", db, DbFailOnError), 3201);

            AssertOk(ActionExecutor.Execute("UPDATE P SET ID = 22 WHERE ID = 2", db, DbFailOnError));
            List<object?[]> casAfterUpd = QueryRows(db, "SELECT ID, P1 FROM C_CasBoth_Ado ORDER BY ID");
            Assert.Single(casAfterUpd);
            Assert.Equal(1, casAfterUpd[0][0]);
            Assert.Equal(22, casAfterUpd[0][1]);

            AssertOk(ActionExecutor.Execute("DELETE FROM P WHERE ID = 22", db, DbFailOnError));
            List<object?[]> casAfterDel = QueryRows(db, "SELECT COUNT(*) FROM C_CasBoth_Ado");
            Assert.Equal(0, casAfterDel[0][0]);

            FlushClose(db);
            afterDml = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-dml"], afterDml, $"{format}-after-dml");
    }

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void R_q107_ddl_alter_column_and_drop_constraint_match_accdb_and_mdb_with_zero_findings(string format)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q107-ready-gate",
            "ddl-alter-column-and-constraint-edges-accdb-mdb");

        // Group 1: ADD COLUMN (DAO + ADO).
        byte[] afterG1Dao;
        using (var db = new WritableSqlFixture(snaps[$"{format}-after-setup"]))
        {
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE TAddEmp_Dao ADD COLUMN C2 LONG DEFAULT 7 NOT NULL", db, DbFailOnError), 3293, "Syntax error in ALTER TABLE statement.");
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE TAddPop_Dao ADD COLUMN C2 LONG DEFAULT 7 NOT NULL", db, DbFailOnError), 3293, "Syntax error in ALTER TABLE statement.");
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddPop_Dao ADD COLUMN C3 LONG NOT NULL", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddEmp_Dao ADD COLUMN C4 DOUBLE NOT NULL", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE TAddEmp_Dao ADD COLUMN C5 TEXT(20) WITH COMPRESSION", db, DbFailOnError), 3293, "Syntax error in ALTER TABLE statement.");
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddEmp_Dao ADD COLUMN C6 LONG NULL", db, DbFailOnError));

            FlushClose(db);
            afterG1Dao = db.Image.Snapshot();
        }

        byte[] afterG1;
        using (var db = new WritableSqlFixture(afterG1Dao))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddEmp_Ado ADD COLUMN C2 LONG DEFAULT 7 NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddPop_Ado ADD COLUMN C2 LONG DEFAULT 7 NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TAddEmp_Ado ADD COLUMN C2b LONG NOT NULL DEFAULT 7", db, DbFailOnError, source: ActionErrorSource.Ado));

            List<object?[]> popRows = QueryRows(db, "SELECT ID, X, C2 FROM TAddPop_Ado ORDER BY ID");
            Assert.Equal(2, popRows.Count);
            Assert.Null(popRows[0][2]);
            Assert.Null(popRows[1][2]);

            FlushClose(db);
            afterG1 = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-g1-addcol"], afterG1, $"{format}-after-g1-addcol");

        // Group 2: ALTER COLUMN TEXT(n) (DAO + ADO).
        byte[] afterG2Dao;
        using (var db = new WritableSqlFixture(afterG1))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_NoNull ALTER COLUMN S TEXT(80) NOT NULL", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_NoNull ALTER COLUMN S TEXT(20) NOT NULL", db, DbFailOnError));
            List<object?[]> trunc20 = QueryRows(db, "SELECT ID, S FROM TTxt_NoNull ORDER BY ID");
            Assert.Equal("hello", trunc20[0][1]);
            Assert.Equal("12345678901234567890", trunc20[1][1]);

            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_NoNull ALTER COLUMN S TEXT(10) NULL", db, DbFailOnError));
            List<object?[]> trunc10 = QueryRows(db, "SELECT ID, S FROM TTxt_NoNull ORDER BY ID");
            Assert.Equal("1234567890", trunc10[1][1]);

            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_WithNull ALTER COLUMN S TEXT(80) NOT NULL", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_WithNull ALTER COLUMN S TEXT(40) NOT NULL", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_WithNull ALTER COLUMN S TEXT(20)", db, DbFailOnError));

            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_Emp ALTER COLUMN S TEXT(40)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_Emp ALTER COLUMN S TEXT(80) NOT NULL", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_Emp ALTER COLUMN S TEXT(20) NOT NULL", db, DbFailOnError));

            FlushClose(db);
            afterG2Dao = db.Image.Snapshot();
        }

        byte[] afterG2;
        using (var db = new WritableSqlFixture(afterG2Dao))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_Ado ALTER COLUMN S TEXT(80) NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertAceFailure(
                ActionExecutor.Execute("ALTER TABLE TTxt_Ado ALTER COLUMN S TEXT(20) NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado),
                3163,
                "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
            AssertAceFailure(
                ActionExecutor.Execute("ALTER TABLE TTxt_Ado ALTER COLUMN S TEXT(20) NULL", db, DbFailOnError, source: ActionErrorSource.Ado),
                3163,
                "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
            AssertOk(ActionExecutor.Execute("ALTER TABLE TTxt_WithNull ALTER COLUMN S TEXT(80) NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado));

            List<object?[]> adoIntact = QueryRows(db, "SELECT ID, S FROM TTxt_Ado ORDER BY ID");
            Assert.Equal("1234567890123456789012345", adoIntact[1][1]);

            FlushClose(db);
            afterG2 = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-g2-text"], afterG2, $"{format}-after-g2-text");

        // Group 3: ALTER COLUMN LONG -> DOUBLE (DAO + ADO).
        byte[] afterG3Dao;
        using (var db = new WritableSqlFixture(afterG2))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_Emp ALTER COLUMN N DOUBLE", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_Pop ALTER COLUMN N DOUBLE", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_IdxEmp ALTER COLUMN N DOUBLE", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_Idx ALTER COLUMN N DOUBLE", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_Pk ALTER COLUMN ID DOUBLE", db, DbFailOnError));

            List<object?[]> numPop = QueryRows(db, "SELECT ID, N FROM TNum_Pop ORDER BY ID");
            Assert.Equal(3, numPop.Count);
            Assert.Equal(42.0, numPop[0][1]);
            Assert.Equal(-100.0, numPop[1][1]);
            Assert.Null(numPop[2][1]);

            FlushClose(db);
            afterG3Dao = db.Image.Snapshot();
        }

        byte[] afterG3;
        using (var db = new WritableSqlFixture(afterG3Dao))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_AdoPop ALTER COLUMN N DOUBLE", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TNum_Idx ALTER COLUMN N DOUBLE", db, DbFailOnError, source: ActionErrorSource.Ado));

            FlushClose(db);
            afterG3 = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-g3-num"], afterG3, $"{format}-after-g3-num");

        // Group 4: DROP CONSTRAINT via ADO.
        byte[] afterG4;
        using (var db = new WritableSqlFixture(afterG3))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Ado DROP CONSTRAINT FK_TDA", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Ado DROP CONSTRAINT UQ_TDA", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Ado DROP CONSTRAINT PK_TDA", db, DbFailOnError, source: ActionErrorSource.Ado));
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE DParent_AdoRef DROP CONSTRAINT PK_DPAR", db, DbFailOnError, source: ActionErrorSource.Ado), 3281);
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE TDrop_Ado DROP CONSTRAINT NoSuchCon", db, DbFailOnError, source: ActionErrorSource.Ado), 3755);

            FlushClose(db);
            afterG4 = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-g4-ado-dropcon"], afterG4, $"{format}-after-g4-ado-dropcon");

        // Group 5: DROP CONSTRAINT via DAO.
        byte[] afterG5;
        using (var db = new WritableSqlFixture(afterG4))
        {
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Dao DROP CONSTRAINT FK_TDD", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Dao DROP CONSTRAINT UQ_TDD", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDrop_Dao DROP CONSTRAINT PK_TDD", db, DbFailOnError));
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE DParent_DaoRef DROP CONSTRAINT PK_DPDR", db, DbFailOnError), 3281);
            AssertAceFailure(ActionExecutor.Execute("ALTER TABLE TDrop_Dao DROP CONSTRAINT NoSuchCon", db, DbFailOnError), 3755);

            Assert.Empty(db.Table("TDrop_Ado")!.LogicalIndexes);
            Assert.Empty(db.Table("TDrop_Dao")!.LogicalIndexes);
            IReadOnlyList<Relationship> remRels = RelationshipCatalog.Read(db.Cache, D, db.Catalog, db.PageCount, out _) ?? [];
            string[] relNames = [.. remRels.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal)];
            Assert.Equal(["FK_TCAR", "FK_TCDR"], relNames);

            FlushClose(db);
            afterG5 = db.Image.Snapshot();
        }
        AssertZeroFindingsAndValid(snaps[$"{format}-after-g5-dao-dropcon"], afterG5, $"{format}-after-g5-dao-dropcon");
    }

    [Fact]
    public void R_q104_jet4_mdb_ado_create_table_with_varbinary_matches_mdb_seeded_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb");
        byte[] oracleSnap = snaps["mdb-seeded"];

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);
        byte[] afterDaoSetup;
        using (var db = new WritableSqlFixture(empty, exclusive: true))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TFail (ID LONG CONSTRAINT PK_TFail PRIMARY KEY, S TEXT(20))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TFail VALUES (1, '10')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TFail VALUES (2, 'bad')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TFail VALUES (3, '30')", db, DbFailOnError));
            FlushClose(db);
            afterDaoSetup = db.Image.Snapshot();
        }

        byte[] afterAdoCreate;
        using (var db = new WritableSqlFixture(afterDaoSetup))
        {
            AssertOk(ActionExecutor.Execute(
                "CREATE TABLE FT (ID LONG CONSTRAINT PK_FT PRIMARY KEY, G GUID, Bin16 BINARY(16), VBin VARBINARY(32), LBin LONGBINARY, Dec18 DECIMAL(18,4), M MEMO)",
                db,
                DbFailOnError,
                source: ActionErrorSource.Ado));
            FlushClose(db);
            afterAdoCreate = db.Image.Snapshot();
        }

        byte[] afterSeed;
        using (var db = new WritableSqlFixture(afterAdoCreate))
        {
            TableDefinition ft = db.Table("FT")!;
            TableEditContext ctx = db.EditContext("FT", out string? ctxErr)!;
            Assert.Null(ctxErr);
            using TableCursor cur = db.OpenCursor(ft, out string? curErr)!;
            Assert.Null(curErr);
            using var frame = new EditFrame(ctx, cur, db.Workspace);

            byte[] guidBytes = new Guid("11111111-2222-3333-4444-555555555555").ToByteArray();
            byte[] bin16 = Convert.FromHexString("02000000000000000000000000000001");
            byte[] vbin = Convert.FromHexString("bb02");
            byte[] lbin = Convert.FromHexString("deadbeef");

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[0], new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[1], new NativeValue(NativeKind.Guid) { Bytes = guidBytes }).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[2], new NativeValue(NativeKind.Binary) { Bytes = bin16 }).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[3], new NativeValue(NativeKind.Binary) { Bytes = vbin }).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[4], new NativeValue(NativeKind.Binary) { Bytes = lbin }).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[5], NativeValue.Of(new NativeDecimal(false, 1234567, 4))).Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[6], new NativeValue(NativeKind.Text) { Text = "memo-1" }).Succeeded);
            UpdateOutcome ins1 = frame.Update();
            Assert.True(ins1.Succeeded, ins1.Detail ?? ins1.Error?.Describe());

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(ft.Columns[0], new NativeValue(NativeKind.Long) { Integer = 2 }).Succeeded);
            UpdateOutcome ins2 = frame.Update();
            Assert.True(ins2.Succeeded, ins2.Detail ?? ins2.Error?.Describe());

            FlushClose(db);
            afterSeed = db.Image.Snapshot();
        }

        AssertZeroFindingsAndValid(oracleSnap, afterSeed, "r-q104-mdb-seeded");
    }

    [Fact]
    public void R_q107_and_r_q104_unrecorded_neighbours_stay_refused_by_name()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE P1 (ID LONG CONSTRAINT PK_P1 PRIMARY KEY)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE P2 (ID LONG CONSTRAINT PK_P2 PRIMARY KEY)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE P3 (ID LONG CONSTRAINT PK_P3 PRIMARY KEY)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE P3C (A LONG, B LONG, C LONG, CONSTRAINT PK_P3C PRIMARY KEY (A, B, C))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TAl (ID LONG CONSTRAINT PK_TAl PRIMARY KEY, S TEXT(40), M MEMO)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TAl VALUES (1, 'short', 'm1')", db, DbFailOnError));

            // 3 FKs in one CREATE TABLE -> NotModelled.DdlForeignKey.
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE C3Fk (ID LONG CONSTRAINT PK_C3 PRIMARY KEY, A LONG CONSTRAINT FK1 REFERENCES P1(ID), B LONG CONSTRAINT FK2 REFERENCES P2(ID), C LONG CONSTRAINT FK3 REFERENCES P3(ID))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");

            // 2 FKs referencing the same parent table -> NotModelled.DdlForeignKey.
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CSameP (ID LONG CONSTRAINT PK_CSP PRIMARY KEY, A LONG CONSTRAINT FK_SP1 REFERENCES P1(ID), B LONG CONSTRAINT FK_SP2 REFERENCES P1(ID))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");

            // 2-column FK without PK -> NotModelled.DdlForeignKey (3-column FK with PK is now recorded in evidence/r-q128-ddl-targeted/fk-create-and-alter-*).
            AssertOk(ActionExecutor.Execute("CREATE TABLE P2K (A LONG, B LONG, CONSTRAINT PK_P2K PRIMARY KEY (A, B))", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CNoPk2 (A LONG, B LONG, CONSTRAINT FK_NP2 FOREIGN KEY (A, B) REFERENCES P2K(A, B))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");

            // SET NULL / RESTRICT on ADO -> NotModelled.DdlForeignKeyAction.
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CSetNull (ID LONG CONSTRAINT PK_CSN PRIMARY KEY, A LONG CONSTRAINT FK_CSN REFERENCES P1(ID) ON DELETE SET NULL)", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.DdlForeignKeyAction");
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CRestrict (ID LONG CONSTRAINT PK_CR PRIMARY KEY, A LONG CONSTRAINT FK_CR REFERENCES P1(ID) ON DELETE RESTRICT)", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.DdlForeignKeyAction");

            // Overlapping UNIQUE + FK 1-to-1 -> NotModelled.DdlForeignKey.
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE COverlap (ID LONG CONSTRAINT PK_CO PRIMARY KEY, P LONG CONSTRAINT UQ_CO UNIQUE CONSTRAINT FK_CO REFERENCES P1(ID))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");

            // Duplicate constraint names (PK+FK and FK+FK) -> NotModelled.DdlForeignKey.
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CDupPkFk (ID LONG CONSTRAINT DUP_CON PRIMARY KEY, P LONG CONSTRAINT DUP_CON REFERENCES P1(ID))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE CDupFkFk (ID LONG CONSTRAINT PK_DF PRIMARY KEY, A LONG CONSTRAINT DUP_FK REFERENCES P1(ID), B LONG CONSTRAINT DUP_FK REFERENCES P2(ID))", db, DbFailOnError),
                "NotModelled.DdlForeignKey");

            // TEXT widen with explicit NULL -> NotModelled.DdlAlterTable.
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TAl ALTER COLUMN S TEXT(80) NULL", db, DbFailOnError),
                "NotModelled.DdlAlterTable");

            // Same-type MEMO no-op -> NotModelled.DdlAlterTable.
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TAl ALTER COLUMN M MEMO", db, DbFailOnError),
                "NotModelled.DdlAlterTable");

            // ADO non-overflowing TEXT narrow -> NotModelled.SchemaWriter (only overflowing 3163 is recorded on ADO).
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TAl ALTER COLUMN S TEXT(20) NOT NULL", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.SchemaWriter");

            // Gate 4 boundary checks: IgnoreNull indexed LONG -> DOUBLE, empty non-PK UNIQUE LONG -> DOUBLE,
            // ADO same-type DOUBLE on PK, non-last physical index ADO DROP CONSTRAINT, and SQL 2-col FK + NOT NULL.
            AssertOk(ActionExecutor.Execute("CREATE TABLE TIgn (ID LONG CONSTRAINT PK_TIgn PRIMARY KEY, N LONG)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_TIgn ON TIgn (N) WITH IGNORE NULL", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TIgn ALTER COLUMN N DOUBLE", db, DbFailOnError),
                "NotModelled.SchemaWriter");

            AssertOk(ActionExecutor.Execute("CREATE TABLE TUqEmp (ID LONG CONSTRAINT PK_TUqEmp PRIMARY KEY, N LONG CONSTRAINT UQ_TUqEmp UNIQUE)", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TUqEmp ALTER COLUMN N DOUBLE", db, DbFailOnError),
                "NotModelled.SchemaWriter");
            // evidence/r-q128-ddl-targeted/drop-constraint-ado-{accdb,mdb} now records non-last ADO DROP CONSTRAINT on PK/UNIQUE;
            // ADO DROP CONSTRAINT on a plain non-unique index stays refused by name.
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_TUqEmp_N ON TUqEmp (N)", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TUqEmp DROP CONSTRAINT IX_TUqEmp_N", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.SchemaWriter");

            AssertOk(ActionExecutor.Execute("CREATE TABLE TDblPk (ID LONG CONSTRAINT PK_TDblPk PRIMARY KEY)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("ALTER TABLE TDblPk ALTER COLUMN ID DOUBLE", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TDblPk ALTER COLUMN ID DOUBLE", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.SchemaWriter");
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TDblPk ALTER COLUMN ID DOUBLE NULL", db, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.SchemaWriter");

            AssertOk(ActionExecutor.Execute("CREATE TABLE P2C (A LONG, B LONG, CONSTRAINT PK_P2C PRIMARY KEY (A, B))", db, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE C2FkNN (ID LONG CONSTRAINT PK_C2NN PRIMARY KEY, A LONG NOT NULL, B LONG, CONSTRAINT FK_C2NN FOREIGN KEY (A, B) REFERENCES P2C(A, B))", db, DbFailOnError),
                "NotModelled.SchemaWriter");
        }

        // Jet 4 MDB ADO VARBINARY with Required or index (unrecorded neighbours of db321fee93.a1 step 280),
        // plus exclusive Jet 4 MDB populated SQL ADD COLUMN LONG NOT NULL (Gate 4 Finding 6).
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            AssertNotModelled(
                ActionExecutor.Execute("CREATE TABLE TBinReq (ID LONG CONSTRAINT PK_TBR PRIMARY KEY, B VARBINARY(32) NOT NULL)", mdb, DbFailOnError, source: ActionErrorSource.Ado),
                "NotModelled.DdlColumnNotNull");
            SchemaWriter mdbWriter = mdb.OpenSchemaWriter(out _)!;
            Assert.NotNull(mdbWriter.Check(new("TBinReq", [new("B", NewFieldType.VarBinary, Size: 32, Required: true)], SchemaRoute.Ado))?.NotWritten);
            Assert.Contains("Jet 4 MDB", mdbWriter.Check(new("TBinIdx", [new("B", NewFieldType.VarBinary, Size: 32)], SchemaRoute.Ado, Indexes: [new("IX_B", ["B"], PrimaryKey: false, Unique: true)]))?.NotWritten);
        }
        using (var mdbExcl = new WritableSqlFixture(emptyMdb, exclusive: true))
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TPopEx (ID LONG CONSTRAINT PK_TPopEx PRIMARY KEY)", mdbExcl, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TPopEx VALUES (1)", mdbExcl, DbFailOnError));
            AssertNotModelled(
                ActionExecutor.Execute("ALTER TABLE TPopEx ADD COLUMN X LONG NOT NULL", mdbExcl, DbFailOnError),
                "NotModelled.SchemaWriter");
        }
    }

    private static List<object?[]> QueryRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.NotNull(cur);

        int count = cur!.Columns.Count;
        var rows = new List<object?[]>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var r = new object?[count];
            for (int i = 0; i < count; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                r[i] = (VarType)v.Vt switch
                {
                    VarType.Null => null,
                    VarType.I4 => (int)v.Int64,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.R8 => BitConverter.Int64BitsToDouble(v.Int64),
                    VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
                    _ => v.ToString(),
                };
            }
            rows.Add(r);
        }
        return rows;
    }

    private static void AssertOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString() ?? "Action failed");

    private static void AssertAceFailure(ActionOutcome outcome, int expectedError, string? expectedMessage = null)
    {
        Assert.False(outcome.Succeeded, $"Expected ACE {expectedError} failure, but action succeeded.");
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, $"Expected ACE {expectedError}, got NotModelled: {outcome.Failure}");
        Assert.Equal(expectedError, outcome.Failure.Number);
        if (expectedMessage is not null)
        {
            Assert.Equal(expectedMessage, outcome.Failure.Message);
        }
    }

    private static void AssertNotModelled(ActionOutcome outcome, string expectedCode)
    {
        Assert.False(outcome.Succeeded, $"Expected {expectedCode}, but action succeeded.");
        Assert.NotNull(outcome.Failure);
        Assert.True(outcome.Failure!.IsNotModelled, $"Expected {expectedCode}, got ACE failure: {outcome.Failure}");
        Assert.Equal(expectedCode, outcome.Failure.NotModelled);
    }

    private static void AssertZeroFindingsAndValid(byte[] oracleImage, byte[] candidateImage, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Findings.Count == 0,
            $"{label}: {verdict.Findings.Count} structural finding(s):\n" + string.Join("\n", verdict.Findings.Select(f => f.ToString())));

        InspectionReport inspection = Inspector.Inspect(candidateImage);
        Assert.True(
            inspection.Refusal == ProfileRefusal.None && inspection.Problems.Count == 0,
            $"{label}: Inspector refusal={inspection.Refusal}, {inspection.Problems.Count} problem(s):\n" + string.Join("\n", inspection.Problems.Select(e => e.ToString())));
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

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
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

    private static string RepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (cur is not null && !File.Exists(Path.Combine(cur, "CalcDb.slnx")))
        {
            cur = Path.GetDirectoryName(cur);
        }
        return cur ?? throw new InvalidOperationException("CalcDb.slnx not found.");
    }
}
