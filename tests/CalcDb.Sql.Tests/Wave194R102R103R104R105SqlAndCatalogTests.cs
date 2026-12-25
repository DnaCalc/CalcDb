using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 194 Track 1 SQL, Catalog, and Expression regression tests grounded in sealed records:
/// <list type="bullet">
///   <item>Deliverable 1: <c>evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb</c>
///     (<c>745e81e868.a1</c> call 39) &amp; <c>evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb</c>
///     (<c>7874121c9e.a1</c> calls 179–182 ACCDB &amp; 240–243 MDB) cross-join <c>INSERT INTO ... SELECT ... FROM A, B</c>.</item>
///   <item>Deliverable 3A: <c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c>
///     (<c>db321fee93.a1</c> steps 20–24) <c>ALTER TABLE FT ADD COLUMN B BIGINT</c> followed by
///     <c>ALTER TABLE FT ADD COLUMN D2 DATETIME2</c> upgrading existing <c>FCMin*Ver</c> <c>LvProp</c>.</item>
///   <item>Deliverable 3B: <c>evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb</c>
///     (<c>fff30e6a54.a1</c> steps 131–132 <c>bc_b</c>) end-to-end <c>YesNo</c> vs <c>Byte</c> SQL query.</item>
///   <item>Deliverable 3C: <c>evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb</c>
///     (<c>d0faa914be.a1</c> steps 120–129 ACCDB &amp; 308–313 MDB) exclusive-session <c>CreateQueryDef</c>
///     followed by SQL <c>CREATE TABLE TScan</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave194R102R103R104R105SqlAndCatalogTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private const int DbFailOnError = 128;

    // =========================================================================
    // 1. Deliverable 1: Cross-join INSERT INTO ... SELECT ... FROM A, B
    // =========================================================================

    [Fact]
    public void R_q105_cross_join_insert_select_T400_populates_400_rows_in_exact_right_to_left_order()
    {
        // evidence/r-q105-ready-gate/dao-getrows-large-blocks-and-ceilings-accdb-mdb (745e81e868.a1 calls 17-39, 240-241):
        // ACCDB WHERE-less 2-way self-cross INSERT INTO T400 ... FROM H20 AS a, H20 AS b (20x20 = 400 rows).
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var db = new WritableSqlFixture(empty, exclusive: true);

        ExecSqlOk(db, "CREATE TABLE H20 (N LONG CONSTRAINT PK_H20 PRIMARY KEY)");
        for (int n = 0; n < 20; n++)
        {
            ExecSqlOk(db, $"INSERT INTO H20 VALUES ({n})");
        }
        ExecSqlOk(db, "CREATE TABLE T400 (ID LONG CONSTRAINT PK_T400 PRIMARY KEY, S1 LONG, A1 DOUBLE)");
        ActionOutcome ins = ActionExecutor.Execute(
            "INSERT INTO T400 (ID, S1, A1) SELECT a.N * 20 + b.N + 1, a.N + 1, (a.N * 20 + b.N + 1) * 1.25 FROM H20 AS a, H20 AS b",
            db,
            DbFailOnError);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(400, ins.RecordsAffected);

        // Verify physical table storage order matches right-to-left (b outer, a inner):
        // b=0 -> a=0..19 gives ID = 1, 21, 41, ..., 381; b=1 -> a=0..19 gives ID = 2, 22, ...
        List<int> physicalIds = ReadTablePhysicalLongColumn(db, "T400", 0);
        Assert.Equal(400, physicalIds.Count);
        var expectedPhysical = new List<int>(400);
        for (int b = 0; b < 20; b++)
        {
            for (int a = 0; a < 20; a++)
            {
                expectedPhysical.Add(a * 20 + b + 1);
            }
        }
        Assert.Equal(expectedPhysical, physicalIds);

        // Verify ordered SELECT matches calls 240-241 (ID=1..400, S1=(ID-1)/20 + 1, A1=ID*1.25).
        List<(int Id, int S1, double A1)> ordered = ReadT400Ordered(db);
        Assert.Equal(400, ordered.Count);
        Assert.Equal((1, 1, 1.25), ordered[0]);
        Assert.Equal((251, 13, 313.75), ordered[250]);
        Assert.Equal((400, 20, 500.0), ordered[399]);

        FlushClose(db);
        Assert.Empty(NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D).Findings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q102_cross_join_insert_select_FragA_FragB_matches_exact_order_and_rows_accdb_and_mdb(bool isMdb)
    {
        // evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb
        // (7874121c9e.a1 calls 164-186 ACCDB & 225-247 MDB; accdb-frag-before-compact pages 56/77/98/119/140
        //  and mdb-frag-before-compact pages 33/54):
        // INSERT INTO FragA/FragB ... FROM Seed AS s1, Seed AS s2 WHERE s1.N < 5 / >= 5 iterates s2 outer, s1 inner.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(FixedNow) : NewDatabaseRequest.AccdbGeneral(FixedNow),
            D);
        using var db = new WritableSqlFixture(empty, exclusive: true);

        ExecSqlOk(db, "CREATE TABLE Seed (N LONG CONSTRAINT PK_Seed PRIMARY KEY)");
        for (int n = 0; n < 10; n++)
        {
            ExecSqlOk(db, $"INSERT INTO Seed (N) VALUES ({n})");
        }
        ExecSqlOk(db, "CREATE TABLE FragA (ID LONG CONSTRAINT PK_FragA PRIMARY KEY, K TEXT(40), Pad TEXT(200), Body MEMO)");
        ExecSqlOk(db, "CREATE INDEX IX_FragA_K ON FragA (K)");
        ExecSqlOk(db, "CREATE TABLE FragB (ID LONG CONSTRAINT PK_FragB PRIMARY KEY, Tag TEXT(40), BigMemo MEMO)");
        ExecSqlOk(db, "CREATE INDEX IX_FragB_Tag ON FragB (Tag)");

        ActionOutcome insA1 = ActionExecutor.Execute(
            "INSERT INTO FragA (ID, K, Pad, Body) SELECT s1.N * 10 + s2.N + 1, 'KA-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3), String(180, 'A'), String(2200, 'a') & '-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3) FROM Seed AS s1, Seed AS s2 WHERE s1.N < 5",
            db,
            DbFailOnError);
        Assert.True(insA1.Succeeded, insA1.Failure?.ToString());
        Assert.Equal(50, insA1.RecordsAffected);

        ActionOutcome insB1 = ActionExecutor.Execute(
            "INSERT INTO FragB (ID, Tag, BigMemo) SELECT s1.N * 10 + s2.N + 1, 'TB-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3), String(2200, 'b') & '-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3) FROM Seed AS s1, Seed AS s2 WHERE s1.N < 5",
            db,
            DbFailOnError);
        Assert.True(insB1.Succeeded, insB1.Failure?.ToString());
        Assert.Equal(50, insB1.RecordsAffected);

        ActionOutcome insA2 = ActionExecutor.Execute(
            "INSERT INTO FragA (ID, K, Pad, Body) SELECT s1.N * 10 + s2.N + 1, 'KA-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3), String(180, 'C'), String(2200, 'c') & '-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3) FROM Seed AS s1, Seed AS s2 WHERE s1.N >= 5",
            db,
            DbFailOnError);
        Assert.True(insA2.Succeeded, insA2.Failure?.ToString());
        Assert.Equal(50, insA2.RecordsAffected);

        ActionOutcome insB2 = ActionExecutor.Execute(
            "INSERT INTO FragB (ID, Tag, BigMemo) SELECT s1.N * 10 + s2.N + 1, 'TB-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3), String(2200, 'd') & '-' & Right('000' & CStr(s1.N * 10 + s2.N + 1), 3) FROM Seed AS s1, Seed AS s2 WHERE s1.N >= 5",
            db,
            DbFailOnError);
        Assert.True(insB2.Succeeded, insB2.Failure?.ToString());
        Assert.Equal(50, insB2.RecordsAffected);

        // Verify exact right-to-left physical insertion order (s2 outer 0..9, s1 inner 0..4 then 5..9),
        // matching ACE kept pages (page 56 ACCDB / page 33 MDB holds IDs 1,11,21,31,41,2,12,22,32,42).
        List<int> fragAPhysical = ReadTablePhysicalLongColumn(db, "FragA", 0);
        Assert.Equal(100, fragAPhysical.Count);
        var expectedOrder = new List<int>(100);
        for (int s2 = 0; s2 < 10; s2++)
        {
            for (int s1 = 0; s1 < 5; s1++)
            {
                expectedOrder.Add(s1 * 10 + s2 + 1);
            }
        }
        for (int s2 = 0; s2 < 10; s2++)
        {
            for (int s1 = 5; s1 < 10; s1++)
            {
                expectedOrder.Add(s1 * 10 + s2 + 1);
            }
        }
        Assert.Equal(expectedOrder, fragAPhysical);

        ActionOutcome delA = ActionExecutor.Execute("DELETE FROM FragA WHERE (ID BETWEEN 11 AND 50) OR (ID BETWEEN 61 AND 100)", db, DbFailOnError);
        Assert.True(delA.Succeeded, delA.Failure?.ToString());
        Assert.Equal(80, delA.RecordsAffected);

        ActionOutcome delB = ActionExecutor.Execute("DELETE FROM FragB WHERE (ID MOD 5) <> 0", db, DbFailOnError);
        Assert.True(delB.Succeeded, delB.Failure?.ToString());
        Assert.Equal(80, delB.RecordsAffected);

        FlushClose(db);
        Assert.Empty(NativeImageInspector.VerifyStandalone(db.Image.Snapshot(), D).Findings);
    }

    [Fact]
    public void Cross_join_insert_select_unrecorded_neighbours_stay_refused_as_RowOrder()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var db = new WritableSqlFixture(emptyAccdb, exclusive: true);
        ExecSqlOk(db, "CREATE TABLE H21 (N LONG CONSTRAINT PK_H21 PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE S10 (N LONG CONSTRAINT PK_S10 PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE S10B (N LONG CONSTRAINT PK_S10B PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE S11 (N LONG CONSTRAINT PK_S11 PRIMARY KEY)");
        for (int n = 0; n < 21; n++)
        {
            ExecSqlOk(db, $"INSERT INTO H21 VALUES ({n})");
            if (n < 10)
            {
                ExecSqlOk(db, $"INSERT INTO S10 VALUES ({n})");
                ExecSqlOk(db, $"INSERT INTO S10B VALUES ({n})");
            }
            if (n < 11)
            {
                ExecSqlOk(db, $"INSERT INTO S11 VALUES ({n})");
            }
        }
        ExecSqlOk(db, "CREATE TABLE OutT (ID LONG)");

        // Standalone SELECT over S10 AS a, S10 AS b (no WHERE / WHERE s1.N < 5) stays refused.
        AssertSelectReadRefusesRowOrder(db, "SELECT a.N * 10 + b.N FROM S10 AS a, S10 AS b");
        AssertSelectReadRefusesRowOrder(db, "SELECT a.N * 10 + b.N FROM S10 AS a, S10 AS b WHERE a.N < 5");

        // Unrecorded INSERT ... SELECT neighbours stay refused:
        string[] refused =
        [
            "INSERT INTO OutT (ID) SELECT a.N * 21 + b.N FROM H21 AS a, H21 AS b",                      // > 20 rows WHERE-less
            "INSERT INTO OutT (ID) SELECT a.N * 10 + b.N FROM S11 AS a, S11 AS b WHERE a.N < 5",        // > 10 rows WHERE
            "INSERT INTO OutT (ID) SELECT a.N * 10 + b.N FROM S10 AS a, S10 AS b WHERE b.N < 5",        // slot 1 WHERE
            "INSERT INTO OutT (ID) SELECT a.N * 10 + b.N FROM S10 AS a, S10 AS b WHERE a.N <= 5",       // unrecorded <= op
            "INSERT INTO OutT (ID) SELECT a.N * 10 + b.N FROM S10 AS a, S10 AS b WHERE a.N > 5",        // unrecorded > op
            "INSERT INTO OutT (ID) SELECT a.N * 10 + b.N FROM S10 AS a, S10B AS b",                     // two distinct tables
            "SELECT a.N * 10 + b.N AS ID INTO MkCross FROM S10 AS a, S10 AS b",                         // SELECT ... INTO
        ];
        foreach (string sql in refused)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.False(res.Succeeded, $"Expected NotModelled.RowOrder for: {sql}");
            Assert.Equal("NotModelled.RowOrder", res.Failure?.NotModelled);
        }

        // MDB WHERE-less 2-way self-cross > 6 rows stays refused (745e81e868.a1 records T400 on ACCDB only).
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D);
        using var mdb = new WritableSqlFixture(emptyMdb, exclusive: true);
        ExecSqlOk(mdb, "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)");
        for (int n = 0; n < 10; n++)
        {
            ExecSqlOk(mdb, $"INSERT INTO H10 VALUES ({n})");
        }
        ExecSqlOk(mdb, "CREATE TABLE OutM (ID LONG)");
        ActionOutcome mdbWhereLess = ActionExecutor.Execute(
            "INSERT INTO OutM (ID) SELECT a.N * 10 + b.N FROM H10 AS a, H10 AS b",
            mdb,
            DbFailOnError);
        Assert.False(mdbWhereLess.Succeeded);
        Assert.Equal("NotModelled.RowOrder", mdbWhereLess.Failure?.NotModelled);
    }

    // =========================================================================
    // 2. Deliverable 3A: ALTER TABLE FT ADD COLUMN B BIGINT then D2 DATETIME2 (db321fee93.a1)
    // =========================================================================

    [Fact]
    public void R_q104_alter_table_add_bigint_then_datetime2_upgrades_fcminver_lvprop_and_matches_ace()
    {
        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb
        // (db321fee93.a1 calls 19, 23, 24; accdb-seeded page 0 offset 20 = 0x06, page 49 6 LVAL slots -> 16.0.12600.10000):
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        byte[] img;
        // Session 1 (ADO): CREATE TABLE FT (...)
        using (var ado = new WritableSqlFixture(empty))
        {
            ActionOutcome createFt = DdlExecutor.Execute(
                "CREATE TABLE FT (ID LONG CONSTRAINT PK_FT PRIMARY KEY, G GUID, Bin16 BINARY(16), VBin VARBINARY(32), LBin LONGBINARY, Dec18 DECIMAL(18,4), M MEMO)",
                ado,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.True(createFt.Succeeded, createFt.Failure?.ToString());
            FlushClose(ado);
            img = ado.Image.Snapshot();
        }

        // Session 2 (DAO SQL): ALTER TABLE FT ADD COLUMN B BIGINT -> ALTER TABLE FT ADD COLUMN D2 DATETIME2
        using (var dao = new WritableSqlFixture(img))
        {
            ActionOutcome addB = DdlExecutor.Execute(
                "ALTER TABLE FT ADD COLUMN B BIGINT",
                dao,
                DbFailOnError,
                source: ActionErrorSource.Database);
            Assert.True(addB.Succeeded, addB.Failure?.ToString());

            ActionOutcome addD2 = DdlExecutor.Execute(
                "ALTER TABLE FT ADD COLUMN D2 DATETIME2",
                dao,
                DbFailOnError,
                source: ActionErrorSource.Database);
            Assert.True(addD2.Succeeded, addD2.Failure?.ToString());

            // Unrecorded neighbour: adding a 2nd BIGINT on an existing DATETIME2 LvProp stays refused.
            ActionOutcome addB2 = DdlExecutor.Execute(
                "ALTER TABLE FT ADD COLUMN B2 BIGINT",
                dao,
                DbFailOnError,
                source: ActionErrorSource.Database);
            Assert.False(addB2.Succeeded);
            Assert.True(addB2.Failure?.IsNotModelled);

            FlushClose(dao);
            img = dao.Image.Snapshot();
        }

        NativeImageReport rep = NativeImageInspector.VerifyStandalone(img, D);
        Assert.Empty(rep.Findings);

        // Verify page 0 version upgraded to 0x06 (ACE 2019 / DateTime2).
        Assert.Equal(6UL, D.Header.Version.Read(img.AsSpan(0, D.PageSize)));

        // Verify FT schema and LvProp FCMin*Ver = "16.0.12600.10000" match db321fee93.a1 accdb-seeded.
        InspectedTable calcFt = rep.UserTables.Single(t => t.Entry.Name == "FT");
        Assert.Equal(9, calcFt.Definition.Columns.Count);
        Assert.Equal(("B", NativeTypes.BigInt), (calcFt.Definition.Columns[7].Name, calcFt.Definition.Columns[7].TypeCode));
        Assert.Equal(("D2", NativeTypes.ExtendedDateTime), (calcFt.Definition.Columns[8].Name, calcFt.Definition.Columns[8].TypeCode));

        PropertyBlob ftProps = PropertyBlob.Read(calcFt.Entry.Properties!, out string? propFail)!;
        Assert.Null(propFail);
        Assert.Single(ftProps.Maps);
        Assert.Equal(PropertySectionKind.ObjectValues, ftProps.Maps[0].Kind);
        Assert.Equal(3, ftProps.Maps[0].Properties.Count);
        foreach (StoredProperty sp in ftProps.Maps[0].Properties)
        {
            Assert.Equal("16.0.12600.10000", System.Text.Encoding.Unicode.GetString(sp.Payload));
        }

        // Cross-check FT schema & LvProp directly against ACE's kept accdb-seeded snapshot in db321fee93.a1.
        byte[] aceSeeded = ReadSnapshots("r-q104-ready-gate", "dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb")["accdb-seeded"];
        NativeImageReport aceRep = NativeImageInspector.VerifyStandalone(aceSeeded, D);
        InspectedTable aceFt = aceRep.UserTables.Single(t => t.Entry.Name == "FT");
        Assert.Equal(
            aceFt.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId, c.Length)),
            calcFt.Definition.Columns.Select(c => (c.Name, c.TypeCode, c.PhysicalNumber, c.VariableIndex, c.ColumnId, c.Length)));
    }

    // =========================================================================
    // 3. Deliverable 3B: End-to-end SQL YesNo vs Byte comparison (fff30e6a54.a1 step 132)
    // =========================================================================

    [Fact]
    public void R_q103_sql_yesno_against_byte_query_matches_fff30e6a54_step_132()
    {
        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 steps 18-24, 131-132 bc_b)
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        using var db = new WritableSqlFixture(empty, exclusive: true);
        ExecSqlOk(db, "CREATE TABLE TBool (ID LONG CONSTRAINT PK_TB PRIMARY KEY, Y YESNO, B BYTE)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (1, True, 0)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (2, False, 0)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (3, True, 1)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (4, False, 255)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (5, True, 2)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (6, False, Null)");
        ExecSqlOk(db, "INSERT INTO TBool VALUES (7, True, Null)");

        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, (Y=B) AS eq_b, (Y<>B) AS ne_b, (Y<B) AS lt_b, (Y<=B) AS le_b, (Y>B) AS gt_b, (Y>=B) AS ge_b FROM TBool ORDER BY ID",
            db,
            out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);

        short?[][] expected =
        [
            [1, 0, -1, -1, -1, 0, 0],
            [2, -1, 0, 0, -1, 0, -1],
            [3, 0, -1, -1, -1, 0, 0],
            [4, 0, -1, -1, -1, 0, 0],
            [5, 0, -1, -1, -1, 0, 0],
            [6, null, null, null, null, null, null],
            [7, null, null, null, null, null, null],
        ];
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        for (int r = 0; r < expected.Length; r++)
        {
            for (int c = 0; c < 7; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"row {r + 1} col {c}: {rf}");
                if (expected[r][c] is { } want)
                {
                    Assert.Equal(c == 0 ? (ushort)VarType.I4 : (ushort)VarType.I2, v.Vt);
                    Assert.Equal(want, (short)v.Int64);
                }
                else
                {
                    Assert.Equal((ushort)VarType.Null, v.Vt);
                }
            }
            if (r + 1 < expected.Length)
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            }
        }
    }

    // =========================================================================
    // 4. Deliverable 3C: Exclusive CreateQueryDef -> SQL CREATE TABLE TScan (d0faa914be.a1)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q103_exclusive_create_querydef_then_sql_create_table_TScan_flushes_and_inspects_clean(bool isMdb)
    {
        // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb
        // (d0faa914be.a1 calls 3, 4, 120, 128-130 ACCDB and 276, 277, 308, 312-313 MDB; accdb-after-all & mdb-after-all):
        // Exclusive CreateDatabase session -> CreateQueryDef("QOwner", "... WITH OWNERACCESS OPTION") ->
        // SQL CREATE TABLE TScan (ID LONG, Pad TEXT(255)) must flush the deferred QueryDef commit before creating TScan.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(FixedNow) : NewDatabaseRequest.AccdbGeneral(FixedNow),
            D);
        ulong nowBits = SchemaWriter.DateBits(FixedNow);
        using var db = new WritableSqlFixture(empty, exclusive: true);

        ExecSqlOk(db, "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, Cat TEXT(10))");
        ExecSqlOk(db, "INSERT INTO TP VALUES (1, 'A')");

        // Step 120 / 308: CreateQueryDef("QOwner", "SELECT ID, Cat FROM TP ORDER BY ID WITH OWNERACCESS OPTION")
        QueryDefinitionCompilation qdCompiled = QueryDefinitionCompiler.Compile(
            "SELECT ID, Cat FROM TP ORDER BY ID WITH OWNERACCESS OPTION",
            allowOwnerAccess: true);
        Assert.True(qdCompiled.Succeeded, qdCompiled.Failure?.ToString());
        var qdReq = new CreateQueryDefRequest("QOwner", qdCompiled.Family, qdCompiled.Rows!);
        SchemaOutcome qdOut = db.OpenSchemaWriter(out _)!.CreateQueryDef(db.Workspace, qdReq, nowBits, nowBits, out _);
        Assert.True(qdOut.Succeeded, qdOut.Refused?.NotWritten ?? qdOut.Accepted.Detail);
        db.OnSchemaPublished(qdOut.ExtentPages);

        // Step 128 / 312: CREATE TABLE TScan (ID LONG, Pad TEXT(255)) immediately after CreateQueryDef in exclusive session!
        ExecSqlOk(db, "CREATE TABLE TScan (ID LONG, Pad TEXT(255))");
        ExecSqlOk(db, "CREATE TABLE TScanPk (ID LONG CONSTRAINT PK_TS PRIMARY KEY, Pad TEXT(255))");
        ExecSqlOk(db, "INSERT INTO TScan VALUES (1, String(240, 'a'))");

        FlushClose(db);
        byte[] finalImg = db.Image.Snapshot();
        NativeImageReport rep = NativeImageInspector.VerifyStandalone(finalImg, D);
        Assert.Empty(rep.Findings);
        Assert.Contains(rep.UserTables, t => t.Entry.Name == "TScan" && t.Rows.Count == 1);
        Assert.Contains(rep.UserTables, t => t.Entry.Name == "TScanPk");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void ExecSqlOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = sql.TrimStart().StartsWith("CREATE ", StringComparison.OrdinalIgnoreCase)
            || sql.TrimStart().StartsWith("ALTER ", StringComparison.OrdinalIgnoreCase)
            || sql.TrimStart().StartsWith("DROP ", StringComparison.OrdinalIgnoreCase)
            ? DdlExecutor.Execute(sql, db, DbFailOnError, source: ActionErrorSource.Database)
            : ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(res.Succeeded, $"{sql}: {res.Failure}");
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.Image.PageCount);
        }
    }

    private static void AssertSelectReadRefusesRowOrder(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        if (of is not null)
        {
            Assert.Equal("NotModelled.RowOrder", of.NotModelled);
            return;
        }
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.False(cur.Read(0, out _, out SqlFailure? rf), $"Expected NotModelled.RowOrder for: {sql}");
        Assert.Equal("NotModelled.RowOrder", rf?.NotModelled);
    }

    private static List<int> ReadTablePhysicalLongColumn(WritableSqlFixture db, string tableName, int colOrdinal)
    {
        TableDefinition def = db.Table(tableName)!;
        ColumnDescriptor col = def.Columns[colOrdinal];
        ulong extent = Math.Max(db.PageCount, db.Image.PageCount);
        using TableCursor cur = TableCursor.Open(new PageSource(db.Cache, db.Workspace.OverlayOf(db.Cache)), D, def, extent, 0, out TraversalFailure? openFail)!;
        Assert.Null(openFail);
        var values = new List<int>();
        MoveOutcome first = cur.MoveFirst();
        Assert.Equal(MoveOutcome.Moved, first);
        for (MoveOutcome m = first; m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult fr = cur.Read(col);
            Assert.Null(fr.Failure);
            values.Add((int)fr.Value.Integer);
        }
        return values;
    }

    private static List<(int Id, int S1, double A1)> ReadT400Ordered(WritableSqlFixture db)
    {
        using BoundSelect? plan = BoundSelect.Prepare("SELECT ID, S1, A1 FROM T400 ORDER BY ID", db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.ForwardOnly, out SqlFailure? of);
        Assert.Null(of);
        var rows = new List<(int, int, double)>();
        if (!cur!.Eof)
        {
            do
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out _));
                Assert.True(cur.Read(1, out NativeVariant v1, out _));
                Assert.True(cur.Read(2, out NativeVariant v2, out _));
                rows.Add(((int)v0.Int64, (int)v1.Int64, v2.Double));
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
        }
        return rows;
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
