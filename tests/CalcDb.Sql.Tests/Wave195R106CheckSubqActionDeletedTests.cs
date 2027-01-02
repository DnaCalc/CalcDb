using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Expressions;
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
/// Wave 195 Track 1 regression tests grounded in the three sealed <c>r-q106-ready-gate</c> records:
/// <list type="bullet">
///   <item>Target 1: <c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c> (<c>09167f3967.a1</c>) —
///     ADO/DAO CHECK syntax &amp; error codes (3765, 3290, 3292, 3289, 3755, 3317), unnamed and two-column CHECK
///     constraints, DAO <c>ALTER TABLE ... DROP CONSTRAINT</c>, MDB <c>UPDATE</c> CHECK enforcement (call 234), and
///     0-finding structural snapshot verification across ACCDB and Jet 4 MDB.</item>
///   <item>Target 2: <c>evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb</c> (<c>a3cf534d2f.a1</c>) —
///     derived tables in INNER/LEFT/comma/derived-to-derived joins, <c>SELECT d.*, T2.*</c> and <c>SELECT *</c>
///     collision qualification (<c>"d.ID"</c>, <c>"T2.ID"</c>), and action subqueries (<c>INSERT VALUES</c> 3067,
///     <c>UPDATE SET</c> 3073, <c>INSERT SELECT</c>, <c>UPDATE WHERE</c>, <c>DELETE WHERE</c>) on ACCDB and Jet 4 MDB.</item>
///   <item>Target 3: <c>evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb</c> (<c>c25c5afc7d.a1</c>) —
///     SQL <c>UPDATE</c>, <c>DELETE</c>, <c>INSERT INTO ... SELECT</c>, and <c>SELECT ... INTO</c> cleanly skipping
///     committed peer-deleted rows (0 <c>3167</c>, 0 <c>NotModelled.ActionDeletedRecord</c>) while uncommitted peer
///     <c>BeginTrans DELETE</c> blocks <c>UPDATE</c>/<c>DELETE</c> and lets <c>INSERT SELECT</c>/<c>SELECT INTO</c> read
///     committed rows on ACCDB and Jet 4 MDB.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave195R106CheckSubqActionDeletedTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private const int DbFailOnError = 128;

    // =========================================================================
    // Target 1: r-q106/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1)
    // =========================================================================

    [Fact]
    public void Target1_DdlCheckSyntax_and_DaoAdo_error_codes_match_09167f3967()
    {
        // Calls 11-16 (ACCDB) & 175-178 (MDB): DAO ANSI-89 CHECK syntax errors.
        AssertDdlParseAce("CREATE TABLE CDao1 (ID LONG CONSTRAINT PK_CD1 PRIMARY KEY, Age LONG CONSTRAINT CK_Dao1 CHECK (Age >= 0))", allowAdoCheck: false, 3289, SqlMessages.ConstraintSyntaxError);
        AssertDdlParseAce("CREATE TABLE CDao1T (ID LONG CONSTRAINT PK_CD1T PRIMARY KEY, Age LONG, CONSTRAINT CK_Dao1T CHECK (Age >= 0))", allowAdoCheck: false, 3289, SqlMessages.ConstraintSyntaxError);
        AssertDdlParseAce("ALTER TABLE CDao2 ADD CONSTRAINT CK_Dao2 CHECK (X > 0)", allowAdoCheck: false, 3289, SqlMessages.ConstraintSyntaxError);
        AssertDdlParseAce("CREATE TABLE CBadD1 (ID LONG, X LONG, CONSTRAINT CK_BD1 CHECK X > 0)", allowAdoCheck: false, 3289, SqlMessages.ConstraintSyntaxError);
        AssertDdlParseAce("CREATE TABLE CBadD2 (ID LONG, X LONG, CHECK ())", allowAdoCheck: false, 3292, SqlMessages.FieldDefinitionSyntaxError);

        // Calls 27-28 (ACCDB) & 189 (MDB): ADO column-level CHECK (named & unnamed) -> 3292.
        AssertDdlParseAce("CREATE TABLE C1Col (ID LONG CONSTRAINT PK_C1Col PRIMARY KEY, Age LONG CONSTRAINT CK_C1Col CHECK (Age >= 0))", allowAdoCheck: true, 3292, SqlMessages.FieldDefinitionSyntaxError);
        AssertDdlParseAce("CREATE TABLE C1ColU (ID LONG CONSTRAINT PK_C1ColU PRIMARY KEY, Score LONG CHECK (Score > 0))", allowAdoCheck: true, 3292, SqlMessages.FieldDefinitionSyntaxError);

        // Calls 62-70, 72-76 (ACCDB) & 217-222 (MDB): all 7 ADO CHECK syntax errors -> 3765.
        string[] bad3765 =
        [
            "CREATE TABLE CBad1 (ID LONG, X LONG, CONSTRAINT CK_B1 CHECK X > 0)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad1 CHECK Lo > 0",
            "CREATE TABLE CBad2 (ID LONG, X LONG, CONSTRAINT CK_B2 CHECK ())",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad2 CHECK (   )",
            "CREATE TABLE CBad3 (ID LONG, S TEXT(10), CONSTRAINT CK_B3 CHECK (S = 'abc))",
            "CREATE TABLE CBad4 (ID LONG, S TEXT(10), CONSTRAINT CK_B4 CHECK (S = \"abc))",
            "CREATE TABLE CBad5 (ID LONG, X LONG, CONSTRAINT CK_B5 CHECK ([X > 0))",
            "CREATE TABLE CBad6 (ID LONG, X LONG, CONSTRAINT CK_B6 CHECK (`X > 0))",
            "CREATE TABLE CBad7 (ID LONG, D DATETIME, CONSTRAINT CK_B7 CHECK (D > #2025-01-01))",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad3 CHECK (Lo = 'abc)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad5 CHECK ([Lo > 0)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad6 CHECK (`Lo > 0)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad7 CHECK (Lo > #2025-01-01)",
            "ALTER TABLE C2 ADD CONSTRAINT CK_Bad8 CHECK (Lo > 0",
        ];
        foreach (string sql in bad3765)
        {
            AssertDdlParseAce(sql, allowAdoCheck: true, 3765, SqlMessages.CheckConstraintSyntaxError);
        }

        // Calls 71 (ACCDB) & 223 (MDB): missing outer ')' of CREATE TABLE after valid CHECK (...) -> 3290.
        AssertDdlParseAce("CREATE TABLE CBad8 (ID LONG, X LONG, CONSTRAINT CK_B8 CHECK (X > 0)", allowAdoCheck: true, 3290, SqlMessages.CreateTableSyntaxError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Target1_CheckConstraints_lifecycle_and_kept_snapshots_match_09167f3967_with_zero_structural_findings(bool isMdb)
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("r-q106-ready-gate", "ddl-check-constraints-and-syntax-accdb-mdb");
        string prefix = isMdb ? "mdb" : "accdb";
        byte[] current = snaps[$"{prefix}-empty"];

        // Session 1 (DAO): CREATE TABLE CDao2 (and DAO CHECK refusals 3289/3292).
        using (var db = new WritableSqlFixture(current))
        {
            AssertActionAce(db, "CREATE TABLE CDao1 (ID LONG CONSTRAINT PK_CD1 PRIMARY KEY, Age LONG CONSTRAINT CK_Dao1 CHECK (Age >= 0))", 3289);
            AssertActionAce(db, "CREATE TABLE CDao1T (ID LONG CONSTRAINT PK_CD1T PRIMARY KEY, Age LONG, CONSTRAINT CK_Dao1T CHECK (Age >= 0))", 3289);
            ExecOk(db, "CREATE TABLE CDao2 (ID LONG CONSTRAINT PK_CD2 PRIMARY KEY, X LONG)");
            AssertActionAce(db, "ALTER TABLE CDao2 ADD CONSTRAINT CK_Dao2 CHECK (X > 0)", 3289);
            CloseSession(db);
            current = db.Image.Snapshot();
        }

        // Verify unnamed CHECK constraint syntax generates Check_XXXXXXXX_XXXX_XXXX and enforces 3317 (calls 31, 52, 129, 192, 210).
        using (var unnamedDb = new WritableSqlFixture(snaps[$"{prefix}-empty"]))
        {
            ExecOk(unnamedDb, "CREATE TABLE C2U (ID LONG CONSTRAINT PK_C2U PRIMARY KEY, A LONG, B LONG, CHECK (A <> B))", ActionErrorSource.Ado);
            CatalogSnapshot cat = CatalogBootstrap.Open(unnamedDb.Cache, D, unnamedDb.PageCount, out CatalogFailure? cf)!;
            Assert.Null(cf);
            IReadOnlyList<CheckConstraintCatalogEntry>? checks = CheckConstraintCatalog.Read(unnamedDb.Cache, D, cat, unnamedDb.PageCount, out string? rf);
            Assert.Null(rf);
            CheckConstraintCatalogEntry c2uCheck = Assert.Single(checks!, c => c.TableName == "C2U");
            Assert.Matches(@"^Check_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", c2uCheck.Name);
            Assert.Equal("A <> B", c2uCheck.Expression);
            ExecOk(unnamedDb, "INSERT INTO C2U VALUES (1, 1, 2)", ActionErrorSource.Ado);
            AssertActionAce(unnamedDb, "INSERT INTO C2U VALUES (2, 3, 3)", 3317, ActionErrorSource.Ado);
        }

        // Session 2 (ADO): CREATE TABLE C1 (compound AND), C2 (Lo <= Hi), C2U (A <> B using ACE's recorded Check_ name for exact B-tree key parity).
        string aceC2UName = isMdb ? "Check_E2759D32_A8A8_41A5" : "Check_0572ACDE_0902_4860";
        using (var db = new WritableSqlFixture(current))
        {
            AssertActionAce(db, "CREATE TABLE C1Col (ID LONG CONSTRAINT PK_C1Col PRIMARY KEY, Age LONG CONSTRAINT CK_C1Col CHECK (Age >= 0))", 3292, ActionErrorSource.Ado);
            AssertActionAce(db, "CREATE TABLE C1ColU (ID LONG CONSTRAINT PK_C1ColU PRIMARY KEY, Score LONG CHECK (Score > 0))", 3292, ActionErrorSource.Ado);
            ExecOk(db, "CREATE TABLE C1 (ID LONG CONSTRAINT PK_C1 PRIMARY KEY, Age LONG, Tag TEXT(20), CONSTRAINT CK_C1_Age CHECK (Age >= 0 AND Age <= 150))", ActionErrorSource.Ado);
            ExecOk(db, "CREATE TABLE C2 (ID LONG CONSTRAINT PK_C2 PRIMARY KEY, Lo LONG, Hi LONG, CONSTRAINT CK_C2_Range CHECK (Lo <= Hi))", ActionErrorSource.Ado);
            ExecOk(db, $"CREATE TABLE C2U (ID LONG CONSTRAINT PK_C2U PRIMARY KEY, A LONG, B LONG, CONSTRAINT {aceC2UName} CHECK (A <> B))", ActionErrorSource.Ado);
            CloseSession(db);
            current = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings($"{prefix}-after-create", snaps[$"{prefix}-after-create"], current);

        // Session 3 (ADO): ALTER TABLE C2 ADD CONSTRAINT CK_C2_Pos, ALTER TABLE CDao2 ADD CONSTRAINT CK_Dao2_Pos.
        using (var db = new WritableSqlFixture(current))
        {
            ExecOk(db, "ALTER TABLE C2 ADD CONSTRAINT CK_C2_Pos CHECK (Lo >= 0)", ActionErrorSource.Ado);
            ExecOk(db, "ALTER TABLE CDao2 ADD CONSTRAINT CK_Dao2_Pos CHECK (X > 0)", ActionErrorSource.Ado);
            AssertActionAce(db, "CREATE TABLE CBad1 (ID LONG, X LONG, CONSTRAINT CK_B1 CHECK X > 0)", 3765, ActionErrorSource.Ado);
            AssertActionAce(db, "CREATE TABLE CBad8 (ID LONG, X LONG, CONSTRAINT CK_B8 CHECK (X > 0)", 3290, ActionErrorSource.Ado);
            CloseSession(db);
            current = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings($"{prefix}-after-alter-add", snaps[$"{prefix}-after-alter-add"], current);

        // Session 4 (DAO DML) + ACCDB Session 5 (ADO DML) / MDB DAO DROP C2.
        using (var db = new WritableSqlFixture(current))
        {
            ExecOk(db, "INSERT INTO C1 VALUES (1, 25, 'ok')");
            ExecOk(db, "INSERT INTO C1 VALUES (2, NULL, 'null')");
            AssertActionAce(db, "INSERT INTO C1 VALUES (3, -1, 'bad')", 3317);
            if (!isMdb)
            {
                AssertActionAce(db, "INSERT INTO C1 VALUES (4, 151, 'bad')", 3317);
            }
            AssertActionAce(db, "UPDATE C1 SET Age = 200 WHERE ID = 1", 3317);
            if (!isMdb)
            {
                ExecOk(db, "UPDATE C1 SET Age = 30 WHERE ID = 1");
            }
            ExecOk(db, "INSERT INTO C2 VALUES (1, 5, 10)");
            ExecOk(db, "INSERT INTO C2 VALUES (2, NULL, 10)");
            AssertActionAce(db, "INSERT INTO C2 VALUES (3, 20, 10)", 3317);
            AssertActionAce(db, "INSERT INTO C2 VALUES (4, -5, 10)", 3317);
            if (!isMdb)
            {
                AssertActionAce(db, "UPDATE C2 SET Hi = 1 WHERE ID = 1", 3317);
                ExecOk(db, "INSERT INTO CDao2 VALUES (1, 5)");
                AssertActionAce(db, "INSERT INTO CDao2 VALUES (2, 0)", 3317);
            }
            else
            {
                // Call 239 (MDB): DAO ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos in mdb2 before mdb-after-dml.
                ExecOk(db, "ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos");
            }
            CloseSession(db);
            current = db.Image.Snapshot();
        }

        if (!isMdb)
        {
            // ACCDB Session 5 (ADO DML): calls 123-129.
            using (var db = new WritableSqlFixture(current))
            {
                ExecOk(db, "INSERT INTO C1 VALUES (5, 50, 'ado')", ActionErrorSource.Ado);
                AssertActionAce(db, "INSERT INTO C1 VALUES (6, -5, 'adobad')", 3317, ActionErrorSource.Ado);
                ExecOk(db, "INSERT INTO C2U VALUES (1, 1, 2)", ActionErrorSource.Ado);
                AssertActionAce(db, "INSERT INTO C2U VALUES (2, 3, 3)", 3317, ActionErrorSource.Ado);
                CloseSession(db);
                current = db.Image.Snapshot();
            }
        }
        AssertZeroStructuralFindings($"{prefix}-after-dml", snaps[$"{prefix}-after-dml"], current);

        if (!isMdb)
        {
            // ACCDB Session 6 (DAO DROP): call 137 adb3.Execute("ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos", 128).
            using (var db = new WritableSqlFixture(current))
            {
                ExecOk(db, "ALTER TABLE C2 DROP CONSTRAINT CK_C2_Pos");
                CloseSession(db);
                current = db.Image.Snapshot();
            }
        }

        // Final ADO session: DROP C1 CK_C1_Age, missing drop -> 3755, post-drop inserts.
        using (var db = new WritableSqlFixture(current))
        {
            ExecOk(db, "ALTER TABLE C1 DROP CONSTRAINT CK_C1_Age", ActionErrorSource.Ado);
            AssertActionAce(db, "ALTER TABLE C2 DROP CONSTRAINT NoSuchCheck", 3755, ActionErrorSource.Ado);
            ExecOk(db, "INSERT INTO C2 VALUES (10, -5, 10)", ActionErrorSource.Ado);
            AssertActionAce(db, "INSERT INTO C2 VALUES (11, 20, 10)", 3317, ActionErrorSource.Ado);
            ExecOk(db, "INSERT INTO C1 VALUES (10, -99, 'afterdrop')", ActionErrorSource.Ado);
            CloseSession(db);
            current = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings($"{prefix}-after-drop", snaps[$"{prefix}-after-drop"], current);

        // Refused neighbours stay refused by name (Entry 101):
        using (var db = new WritableSqlFixture(snaps[$"{prefix}-after-create"]))
        {
            // Out-of-order 2-column CHECK, unrecorded 2-column operator, self-column CHECK, ALTER ADD unnamed CHECK.
            AssertActionNotModelled(db, "CREATE TABLE TRev (ID LONG CONSTRAINT PK_TR PRIMARY KEY, Lo LONG, Hi LONG, CONSTRAINT CK_Rev CHECK (Hi <= Lo))", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
            AssertActionNotModelled(db, "CREATE TABLE TOp (ID LONG CONSTRAINT PK_TOp PRIMARY KEY, A LONG, B LONG, CONSTRAINT CK_Op CHECK (A < B))", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
            AssertActionNotModelled(db, "CREATE TABLE TSelf (ID LONG CONSTRAINT PK_TS PRIMARY KEY, A LONG, CONSTRAINT CK_Self CHECK (A <> A))", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
            AssertActionNotModelled(db, "ALTER TABLE C2 ADD CHECK (Lo >= 0)", "NotModelled.DdlUnnamedCheckConstraint", ActionErrorSource.Ado);
            AssertActionNotModelled(db, "ALTER TABLE C2 ADD CONSTRAINT CK_TwoColAlter CHECK (Lo <= Hi)", "NotModelled.DdlCheckExpression", ActionErrorSource.Ado);
            if (isMdb)
            {
                // Satisfying MDB UPDATE on CHECK table is unrecorded (call 234 records violating -> 3317 only).
                ExecOk(db, "INSERT INTO C1 VALUES (1, 25, 'ok')");
                AssertActionNotModelled(db, "UPDATE C1 SET Age = 30 WHERE ID = 1", "NotModelled.Edit.Rule");
            }
        }
    }

    // =========================================================================
    // Target 2: r-q106/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Target2_DerivedTables_and_ActionSubqueries_match_a3cf534d2f_on_accdb_and_mdb(bool isMdb)
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(FixedNow) : NewDatabaseRequest.AccdbGeneral(FixedNow),
            D);
        using var db = new WritableSqlFixture(empty);

        // Seed matching a3cf534d2f.a1 calls 11-20 (ACCDB) & 116-125 (MDB).
        ExecOk(db, "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, K LONG, V LONG)");
        ExecOk(db, "CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, Val LONG, Tag TEXT(10))");
        ExecOk(db, "CREATE TABLE TOut (ID LONG CONSTRAINT PK_TOut PRIMARY KEY, V LONG)");
        ExecOk(db, "INSERT INTO T1 VALUES (1, 10, 100)");
        ExecOk(db, "INSERT INTO T1 VALUES (2, -5, 200)");
        ExecOk(db, "INSERT INTO T1 VALUES (3, 20, 300)");
        ExecOk(db, "INSERT INTO T1 VALUES (4, 30, 400)");
        ExecOk(db, "INSERT INTO T2 VALUES (1, 100, 'a')");
        ExecOk(db, "INSERT INTO T2 VALUES (3, 200, 'b')");
        ExecOk(db, "INSERT INTO T2 VALUES (5, 300, 'c')");

        // 1. Derived table INNER JOIN (calls 28-34, 133-136).
        (string[] cols1, List<object?[]> rows1) = ReadSelectWithNames(db, "SELECT d.ID, t.Val FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d INNER JOIN T2 AS t ON d.ID = t.ID ORDER BY d.ID");
        Assert.Equal(["ID", "Val"], cols1);
        AssertRowsEqual([[1, 100], [3, 200]], rows1);

        // 2. Derived table LEFT JOIN (calls 35-38).
        (_, List<object?[]> rows2) = ReadSelectWithNames(db, "SELECT d.ID, t.Val FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d LEFT JOIN T2 AS t ON d.ID = t.ID ORDER BY d.ID");
        AssertRowsEqual([[1, 100], [3, 200], [4, null]], rows2);

        // 3. Derived table comma FROM (calls 39-45, 137-140).
        (string[] cols3, List<object?[]> rows3) = ReadSelectWithNames(db, "SELECT d.ID, T2.Val FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d, T2 WHERE d.ID = T2.ID ORDER BY d.ID");
        Assert.Equal(["ID", "Val"], cols3);
        AssertRowsEqual([[1, 100], [3, 200]], rows3);

        // 4. Derived-to-derived INNER JOIN (calls 46-49).
        (_, List<object?[]> rows4) = ReadSelectWithNames(db, "SELECT a.ID, b.Val FROM (SELECT ID, K FROM T1 WHERE K > 0) AS a INNER JOIN (SELECT ID, Val FROM T2) AS b ON a.ID = b.ID ORDER BY a.ID");
        AssertRowsEqual([[1, 100], [3, 200]], rows4);

        // 5. SELECT d.*, T2.* (calls 50-56, 141-147): colliding ID qualified as "d.ID"/"T2.ID", unique columns unqualified.
        (string[] cols5, List<object?[]> rows5) = ReadSelectWithNames(db, "SELECT d.*, T2.* FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d INNER JOIN T2 ON d.ID = T2.ID ORDER BY d.ID");
        Assert.Equal(["d.ID", "K", "T2.ID", "Val", "Tag"], cols5);
        AssertRowsEqual([[1, 10, 1, 100, "a"], [3, 20, 3, 200, "b"]], rows5);

        // 6. SELECT * over derived INNER JOIN (calls 57-63, 148-154).
        (string[] cols6, List<object?[]> rows6) = ReadSelectWithNames(db, "SELECT * FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d INNER JOIN T2 ON d.ID = T2.ID ORDER BY d.ID");
        Assert.Equal(["d.ID", "K", "T2.ID", "Val", "Tag"], cols6);
        AssertRowsEqual([[1, 10, 1, 100, "a"], [3, 20, 3, 200, "b"]], rows6);

        // 7. SELECT * over derived comma FROM (calls 64-70).
        (string[] cols7, List<object?[]> rows7) = ReadSelectWithNames(db, "SELECT * FROM (SELECT ID, K FROM T1 WHERE K > 0) AS d, T2 WHERE d.ID = T2.ID ORDER BY d.ID");
        Assert.Equal(["d.ID", "K", "T2.ID", "Val", "Tag"], cols7);
        AssertRowsEqual([[1, 10, 1, 100, "a"], [3, 20, 3, 200, "b"]], rows7);

        // 8. INSERT INTO ... VALUES (..., (SELECT ...)) -> ACE 3067 (calls 71-75, 155-157).
        AssertActionAce(db, "INSERT INTO TOut (ID, V) VALUES (10, (SELECT MAX(V) FROM T1))", 3067);
        AssertActionAce(db, "INSERT INTO TOut (ID, V) VALUES (11, (SELECT V FROM T1 WHERE ID = 1))", 3067);
        AssertActionAce(db, "INSERT INTO TOut (ID, V) VALUES (12, (SELECT V FROM T1))", 3067);
        AssertActionAce(db, "INSERT INTO TOut (ID, V) VALUES (13, (SELECT Val FROM T2 WHERE T2.ID = TOut.ID))", 3067);

        // 9. INSERT ... SELECT scalar projection + IN subquery -> 2 rows (calls 76-77, 158-159).
        Assert.Equal(2, ExecOk(db, "INSERT INTO TOut (ID, V) SELECT ID + 100, (SELECT MAX(Val) FROM T2) FROM T1 WHERE ID IN (SELECT ID FROM T2)"));

        // 10. UPDATE ... WHERE EXISTS / IN -> 2, 1 (calls 78-81, 160-163).
        Assert.Equal(2, ExecOk(db, "UPDATE T1 SET V = V + 1 WHERE EXISTS (SELECT 1 FROM T2 WHERE T2.ID = T1.ID)"));
        Assert.Equal(1, ExecOk(db, "UPDATE T1 SET V = V + 10 WHERE ID IN (SELECT ID FROM T2 WHERE Val > 100)"));

        // 11. UPDATE ... SET V = (SELECT ...) -> ACE 3073 (calls 82-83, 164-165).
        AssertActionAce(db, "UPDATE T1 SET V = (SELECT MAX(Val) FROM T2) WHERE ID = 1", 3073);
        AssertActionAce(db, "UPDATE T1 SET V = (SELECT Val FROM T2 WHERE T2.ID = T1.ID) WHERE ID = 3", 3073);

        // Verify T1 after UPDATEs (call 85): (1,10,101), (2,-5,200), (3,20,311), (4,30,400).
        (_, List<object?[]> rowsU1) = ReadSelectWithNames(db, "SELECT ID, K, V FROM T1 ORDER BY ID");
        AssertRowsEqual([[1, 10, 101], [2, -5, 200], [3, 20, 311], [4, 30, 400]], rowsU1);

        // 12. DELETE ... WHERE IN / EXISTS / scalar -> 1, 1, 1 (calls 88-93, 166-171).
        Assert.Equal(1, ExecOk(db, "DELETE FROM T1 WHERE ID IN (SELECT ID FROM T2 WHERE Val >= 200)"));
        Assert.Equal(1, ExecOk(db, "DELETE FROM T1 WHERE EXISTS (SELECT 1 FROM T2 WHERE T2.ID = T1.ID AND T2.Val = 100)"));
        Assert.Equal(1, ExecOk(db, "DELETE FROM T1 WHERE V > (SELECT AVG(Val) FROM T2)"));

        // Verify final TOut (calls 95, 173) and T1 (calls 99, 177).
        (_, List<object?[]> rowsOut) = ReadSelectWithNames(db, "SELECT ID, V FROM TOut ORDER BY ID");
        AssertRowsEqual([[101, 300], [103, 300]], rowsOut);
        (_, List<object?[]> rowsT1) = ReadSelectWithNames(db, "SELECT ID, K, V FROM T1 ORDER BY ID");
        AssertRowsEqual([[2, -5, 200]], rowsT1);

        // Sealed in r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (o18_der_unali_c):
        // unaliased derived table in comma FROM is admitted and cross-joins with T2.
        (_, List<object?[]> unaliasedRows) = ReadSelectWithNames(db, "SELECT T2.Val FROM (SELECT ID FROM T1), T2 ORDER BY T2.Val");
        Assert.Equal(3, unaliasedRows.Count);
    }

    // =========================================================================
    // Target 3: r-q106/action-deleted-record-and-multiuser-lock-edges-accdb-mdb (c25c5afc7d.a1)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Target3_Actions_skip_committed_peer_deleted_rows_and_respect_uncommitted_delete_locks(bool isMdb)
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(FixedNow) : NewDatabaseRequest.AccdbGeneral(FixedNow),
            D);
        using var db1 = new WritableSqlFixture(empty);
        ExecOk(db1, "CREATE TABLE TDel (ID LONG CONSTRAINT PK_TDel PRIMARY KEY, V LONG, Tag TEXT(10))");
        ExecOk(db1, "CREATE TABLE TOut (ID LONG CONSTRAINT PK_TOut PRIMARY KEY, V LONG)");
        ExecOk(db1, "INSERT INTO TDel VALUES (1, 10, 'r1')");
        ExecOk(db1, "INSERT INTO TDel VALUES (2, 20, 'r2')");
        ExecOk(db1, "INSERT INTO TDel VALUES (3, 30, 'r3')");
        ExecOk(db1, "INSERT INTO TDel VALUES (4, 40, 'r4')");

        // Second workspace sharing the same PageCache + LockTable (simulates peer ws2 / process B).
        using var db2 = new PeerSqlDatabase(db1);

        // Part 1 (calls 43, 52-68 ACCDB; 247-256 MDB): committed peer DELETE of ID=2 -> actions cleanly skip deleted row.
        Assert.Equal(1, ExecOk(db2, "DELETE FROM TDel WHERE ID = 2"));

        Assert.Equal(0, ExecOk(db1, "UPDATE TDel SET V = V + 1 WHERE ID = 2"));
        Assert.Equal(3, ExecOk(db1, "UPDATE TDel SET V = V + 1"));
        Assert.Equal(0, ExecOk(db1, "DELETE FROM TDel WHERE ID = 2"));
        Assert.Equal(3, ExecOk(db1, "INSERT INTO TOut (ID, V) SELECT ID, V FROM TDel"));
        Assert.Equal(3, ExecOk(db1, "SELECT ID, V INTO TCopy FROM TDel"));

        (_, List<object?[]> outRows) = ReadSelectWithNames(db1, "SELECT ID, V FROM TOut ORDER BY ID");
        AssertRowsEqual([[1, 11], [3, 31], [4, 41]], outRows);
        (_, List<object?[]> copyRows) = ReadSelectWithNames(db1, "SELECT ID, V FROM TCopy ORDER BY ID");
        AssertRowsEqual([[1, 11], [3, 31], [4, 41]], copyRows);

        // Part 2 (calls 111-116 ACCDB; 294-299 MDB): peer uncommitted BeginTrans DELETE on ID=3 ->
        // UPDATE/DELETE fail lock conflict (3188 in-process / 3260 cross-process), while INSERT SELECT / SELECT INTO
        // read committed rows (RecordsAffected = 3).
        Assert.Null(db2.Workspace.BeginTrans());
        Assert.Equal(1, ExecOk(db2, "DELETE FROM TDel WHERE ID = 3"));

        AssertActionAce(db1, "UPDATE TDel SET V = V + 1 WHERE ID = 3", MutationError.LockedBySession);
        AssertActionAce(db1, "DELETE FROM TDel WHERE ID = 3", MutationError.LockedBySession);
        Assert.Equal(3, ExecOk(db1, "INSERT INTO TOut (ID, V) SELECT ID + 100, V FROM TDel"));
        Assert.Equal(3, ExecOk(db1, "SELECT ID, V INTO TCopy3 FROM TDel"));

        Assert.True(db2.Workspace.Rollback().Succeeded);
    }

    [Fact]
    public void Target3_Peer_deleted_row_and_joined_actions_skip_cleanly_without_3167()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var db1 = new WritableSqlFixture(empty);
        ExecOk(db1, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)");
        ExecOk(db1, "CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, W LONG)");
        ExecOk(db1, "CREATE TABLE TOut (ID LONG CONSTRAINT PK_TOut PRIMARY KEY, V LONG)");
        ExecOk(db1, "INSERT INTO T VALUES (1, 10)");
        ExecOk(db1, "INSERT INTO T VALUES (2, 20)");
        ExecOk(db1, "INSERT INTO T VALUES (3, 30)");
        ExecOk(db1, "INSERT INTO T2 VALUES (1, 100)");
        ExecOk(db1, "INSERT INTO T2 VALUES (2, 200)");
        ExecOk(db1, "INSERT INTO T2 VALUES (3, 300)");

        // Open a dynaset cursor on T in db1 and materialize keys, then peer db2 deletes ID=2.
        using var db2 = new PeerSqlDatabase(db1);
        using (BoundSelect? selPlan = BoundSelect.Prepare("SELECT ID, V FROM T ORDER BY ID", db1, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? dyn = SelectCursor.Open(selPlan!, db1, ResultKind.Dynaset, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, dyn!.MoveLast());
            Assert.Equal(MoveOutcome.Moved, dyn.MoveFirst());
            Assert.Equal(1, ExecOk(db2, "DELETE FROM T WHERE ID = 2"));
            Assert.Equal(MoveOutcome.Moved, dyn.MoveNext());
            // Reading the deleted row through the open dynaset fails 3167 (calls 45, 277).
            Assert.False(dyn.Read(1, out _, out SqlFailure? dynReadFail));
            Assert.Equal(3167, dynReadFail?.Number);
        }

        // Subsequent single-table & joined SQL actions skip the deleted row cleanly with zero 3167.
        Assert.Equal(2, ExecOk(db1, "UPDATE T INNER JOIN T2 ON T.ID = T2.ID SET T.V = T.V + 1"));
        Assert.Equal(0, ExecOk(db1, "DELETE T.* FROM T INNER JOIN T2 ON T.ID = T2.ID WHERE T.ID = 2"));
        Assert.Equal(2, ExecOk(db1, "INSERT INTO TOut (ID, V) SELECT ID, V FROM T"));
        Assert.Equal(2, ExecOk(db1, "SELECT ID, V INTO TCopy FROM T"));

        (_, List<object?[]> outRows) = ReadSelectWithNames(db1, "SELECT ID, V FROM TOut ORDER BY ID");
        AssertRowsEqual([[1, 11], [3, 31]], outRows);
        (_, List<object?[]> copyRows) = ReadSelectWithNames(db1, "SELECT ID, V FROM TCopy ORDER BY ID");
        AssertRowsEqual([[1, 11], [3, 31]], copyRows);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void AssertDdlParseAce(string sql, bool allowAdoCheck, int expectedNumber, string expectedMessage)
    {
        DdlStatement? stmt = DdlParser.Parse(sql, out SqlFailure? f, allowAdoCheck);
        Assert.Null(stmt);
        Assert.NotNull(f);
        Assert.False(f!.IsNotModelled, $"Expected ACE {expectedNumber} for `{sql}`, got {f.NotModelled}: {f.Message}");
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedMessage, f.Message);
    }

    private static int ExecOk(ISqlActionDatabase db, string sql, ActionErrorSource source = ActionErrorSource.Database)
    {
        ActionOutcome o = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
        Assert.True(o.Succeeded, $"`{sql}` failed: {o.Failure}");
        return o.RecordsAffected;
    }

    private static void AssertActionAce(ISqlActionDatabase db, string sql, int expectedNumber, ActionErrorSource source = ActionErrorSource.Database)
    {
        ActionOutcome o = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
        Assert.False(o.Succeeded, $"`{sql}` unexpectedly succeeded");
        Assert.NotNull(o.Failure);
        Assert.False(o.Failure!.IsNotModelled, $"Expected ACE {expectedNumber} for `{sql}`, got {o.Failure.NotModelled}: {o.Failure.Message}");
        Assert.Equal(expectedNumber, o.Failure.Number);
    }

    private static void AssertActionNotModelled(ISqlActionDatabase db, string sql, string expectedCode, ActionErrorSource source = ActionErrorSource.Database)
    {
        ActionOutcome o = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
        Assert.False(o.Succeeded, $"`{sql}` unexpectedly succeeded");
        Assert.NotNull(o.Failure);
        Assert.True(o.Failure!.IsNotModelled, $"Expected {expectedCode} for `{sql}`, got ACE {o.Failure.Number}: {o.Failure.Message}");
        Assert.Equal(expectedCode, o.Failure.NotModelled);
    }

    private static void CloseSession(WritableSqlFixture db)
    {
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
    }

    private static void AssertZeroStructuralFindings(string label, byte[] aceImage, byte[] ourImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceImage, ourImage, D);
        Assert.True(
            verdict.Findings.Count == 0,
            $"{label}: expected 0 structural findings, got {verdict.Findings.Count}:\n" +
            string.Join("\n", verdict.Findings.Select(f => $"  [{f.Code}] {f}")));
    }

    [Fact]
    public void Gate4_regression_guards_multi_check_drop_mdb_nofail_and_nested_derived_deleted_skip()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots("r-q106-ready-gate", "ddl-check-constraints-and-syntax-accdb-mdb");

        // Finding 2: dropping 1 of 2 CHECKs after a prior non-allocating publication in a fresh session refuses without writing.
        byte[] twoCheckAccdb;
        using (var setup = new WritableSqlFixture(snaps["accdb-empty"]))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, CONSTRAINT CK_A CHECK (V >= 0))", setup, source: ActionErrorSource.Ado).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT CK_B CHECK (V <= 100)", setup, source: ActionErrorSource.Ado).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, V) VALUES (1, 10)", setup).Succeeded);
            CloseSession(setup);
            twoCheckAccdb = setup.Image.Snapshot();
        }
        using (var fresh = new WritableSqlFixture(twoCheckAccdb))
        {
            // Non-allocating UPDATE advances Publications without setting NeedsCloseCommit.
            Assert.True(ActionExecutor.Execute("UPDATE T SET V = 20 WHERE ID = 1", fresh).Succeeded);
            Assert.False(fresh.Workspace.NeedsCloseCommit(fresh.Cache));
            byte[] snap = fresh.Image.Snapshot();
            ActionOutcome dropAfterNonAlloc = ActionExecutor.Execute("ALTER TABLE T DROP CONSTRAINT CK_B", fresh, source: ActionErrorSource.Ado);
            Assert.False(dropAfterNonAlloc.Succeeded);
            Assert.True(dropAfterNonAlloc.Failure?.IsNotModelled);
            Assert.StartsWith("NotModelled.SchemaWriter", dropAfterNonAlloc.Failure!.NotModelled!, StringComparison.Ordinal);
            Assert.Equal(snap, fresh.Image.Snapshot());
        }

        // Finding 3: Jet 4 MDB violating CHECK UPDATE without dbFailOnError (options: 0) refuses by name instead of swallowing 3317.
        byte[] mdbCheck;
        using (var setupMdb = new WritableSqlFixture(snaps["mdb-empty"]))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE C1 (ID LONG CONSTRAINT PK_C1 PRIMARY KEY, Age LONG, CONSTRAINT CK_Age CHECK (Age >= 0 AND Age <= 150))", setupMdb, source: ActionErrorSource.Ado).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO C1 (ID, Age) VALUES (1, 25)", setupMdb, options: DbFailOnError).Succeeded);
            CloseSession(setupMdb);
            mdbCheck = setupMdb.Image.Snapshot();
        }
        using (var mdb = new WritableSqlFixture(mdbCheck))
        {
            byte[] snap = mdb.Image.Snapshot();
            ActionOutcome noFail = ActionExecutor.Execute("UPDATE C1 SET Age = 200 WHERE ID = 1", mdb, options: 0);
            Assert.False(noFail.Succeeded);
            Assert.True(noFail.Failure?.IsNotModelled);
            Assert.Equal("NotModelled.Edit.Rule", noFail.Failure!.NotModelled);
            Assert.Equal(snap, mdb.Image.Snapshot());
        }

        // Finding 4: INSERT INTO ... SELECT ... FROM (SELECT ... FROM T) AS d skips committed peer-deleted rows cleanly.
        using (var db = new WritableSqlFixture(snaps["accdb-empty"]))
        using (var peer = new PeerSqlDatabase(db))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE Src (ID LONG CONSTRAINT PK_S PRIMARY KEY, V LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Dst (ID LONG, V LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Src (ID, V) VALUES (1, 10)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Src (ID, V) VALUES (2, 20)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("DELETE FROM Src WHERE ID = 1", peer, options: DbFailOnError).Succeeded);

            ActionOutcome ins = ActionExecutor.Execute("INSERT INTO Dst (ID, V) SELECT d.ID, d.V FROM (SELECT ID, V FROM Src) AS d", db, options: DbFailOnError);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
            Assert.Equal(1, ins.RecordsAffected);
            AssertRowsEqual([[2, 20]], ReadSelectWithNames(db, "SELECT ID, V FROM Dst ORDER BY ID").Rows);
        }
    }

    private static (string[] Columns, List<object?[]> Rows) ReadSelectWithNames(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.NotNull(cur);

        string[] cols = [.. cur!.Columns.Select(c => c.Name)];
        var rows = new List<object?[]>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var r = new object?[cols.Length];
            for (int i = 0; i < cols.Length; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                r[i] = (VarType)v.Vt switch
                {
                    VarType.Null => null,
                    VarType.I4 => (int)v.Int64,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.Bstr => v.Pointer == 0 ? "" : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(v.Pointer),
                    _ => v.ToString(),
                };
            }
            rows.Add(r);
        }
        return (cols, rows);
    }

    private static void AssertRowsEqual(object?[][] expected, List<object?[]> actual)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int r = 0; r < expected.Length; r++)
        {
            Assert.Equal(expected[r], actual[r]);
        }
    }

    /// <summary>Second <see cref="TransactionCoordinator"/> sharing the primary fixture's <see cref="PageCache"/> and lock scheduler.</summary>
    private sealed class PeerSqlDatabase : ISqlActionDatabase, IDisposable
    {
        private readonly WritableSqlFixture _primary;

        public PeerSqlDatabase(WritableSqlFixture primary)
        {
            _primary = primary;
            Workspace = primary.CreatePeerWorkspace(2);
        }

        public TransactionCoordinator Workspace { get; }
        public bool ReadOnly => false;
        public ExpressionContext Context => _primary.Context;
        public TableDefinition? Table(string name) => _primary.Table(name);
        public bool IsQuery(string name) => _primary.IsQuery(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => _primary.OpenRows(table, Workspace, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => _primary.OpenIndex(table, index, Workspace, out failure);
        public TableEditContext? EditContext(string tableName, out string? failure) => _primary.EditContext(tableName, out failure);
        public TableCursor? OpenCursor(TableDefinition table, out string? failure) => _primary.OpenCursor(table, Workspace, out failure);
        public void Dispose() { }
    }

    private static Dictionary<string, byte[]> ReadSnapshots(string folder, string question)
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
