using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;
using CalcDb.Corpus;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 191 Track 1 ACE 16 SQL, DDL, and Catalog replay tests:
/// <list type="bullet">
///   <item><c>evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb</c> (<c>fff30e6a54.a1</c>):
///     <c>TextCompareMode</c>, <c>BooleanComparison</c> (including stored <c>YESNO</c> vs <c>DateTime</c>), and function edges.</item>
///   <item><c>evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb</c> (<c>d0faa914be.a1</c>):
///     <c>DISTINCTROW</c> over join + <c>ORDER BY</c>, <c>TOP</c>/<c>TOP PERCENT</c> ties vs <c>WITH TIES</c> (3141),
///     symmetric <c>BETWEEN</c>, <c>ORDER BY</c> ordinals (3070 out-of-range), <c>WITH OWNERACCESS OPTION</c> + <c>ORDER BY</c>,
///     <c>TRANSFORM ... PIVOT ... IN</c>, and <c>DdlFieldNamePair</c> on ACCDB &amp; Jet 4 MDB + kept snapshot inspection.</item>
///   <item><c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c> (<c>c68b9d07f5.a1</c> call 132):
///     shared ACCDB DAO <c>TableDefs.Append</c> with <c>BigInt</c> while a prior <c>TableDefAppend</c> deferred commit is pending.</item>
///   <item><c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c> (<c>c0d0f99ec8.a1</c> call 40):
///     clearing superseded no-op <c>TableDefAppend</c> after <c>AppendOnly</c> on <c>TMix</c> so <c>TAll</c> appends <c>Notes</c>.</item>
/// </list>
/// </summary>
public sealed class Wave191R103SqlDdlAndR99R101CatalogTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedNow = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Unspecified);
    private const int DbFailOnError = 128;

    // -------------------------------------------------------------------------
    // 1. r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q103_boolean_comparison_text_compare_and_functions_replay_against_kept_snapshot()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q103-ready-gate",
            "expr-textcompare-boolcmp-and-functions-accdb");
        byte[] setupDb = snaps["after-setup"];

        using var db = new WritableSqlFixture((byte[])setupDb.Clone());

        // BooleanComparison: YesNo vs DateTime (bc_dt calls 159-160 & bc_w4 calls 187-188)
        List<object?[]> dtRows = ReadRows(db, "SELECT ID, (Y=Dt) AS eq_dt, (Y<>Dt) AS ne_dt, (Y<Dt) AS lt_dt, (Y<=Dt) AS le_dt, (Y>Dt) AS gt_dt, (Y>=Dt) AS ge_dt FROM TBool ORDER BY ID");
        Assert.Equal(7, dtRows.Count);
        Assert.Equal(new object?[] { 1, (short)-1, (short)0, (short)0, (short)-1, (short)0, (short)-1 }, dtRows[0]);
        Assert.Equal(new object?[] { 2, (short)-1, (short)0, (short)0, (short)-1, (short)0, (short)-1 }, dtRows[1]);
        Assert.Equal(new object?[] { 3, (short)0, (short)-1, (short)-1, (short)-1, (short)0, (short)0 }, dtRows[2]);
        Assert.Equal(new object?[] { 4, (short)0, (short)-1, (short)-1, (short)-1, (short)0, (short)0 }, dtRows[3]);
        Assert.Equal(new object?[] { 5, null, null, null, null, null, null }, dtRows[4]);
        Assert.Equal(new object?[] { 6, null, null, null, null, null, null }, dtRows[5]);
        Assert.Equal(new object?[] { 7, null, null, null, null, null, null }, dtRows[6]);

        // WHERE Y = Dt, Y = I, Y < L, Y >= [Dec], Y = -1, Y = 1 (calls 175..198)
        Assert.Equal([1, 2], QueryInts(db, "SELECT ID FROM TBool WHERE Y = I ORDER BY ID"));
        Assert.Equal([3, 4], QueryInts(db, "SELECT ID FROM TBool WHERE Y < L ORDER BY ID"));
        Assert.Equal([1, 2, 5], QueryInts(db, "SELECT ID FROM TBool WHERE Y >= [Dec] ORDER BY ID"));
        Assert.Equal([1, 2], QueryInts(db, "SELECT ID FROM TBool WHERE Y = Dt ORDER BY ID"));
        Assert.Equal([1, 3, 5, 7], QueryInts(db, "SELECT ID FROM TBool WHERE Y = -1 ORDER BY ID"));
        Assert.Empty(QueryInts(db, "SELECT ID FROM TBool WHERE Y = 1 ORDER BY ID"));

        // WHERE Y = 'True' / '-1' fail 3464 (calls 199, 202)
        AssertOpenAceError(db, "SELECT ID FROM TBool WHERE Y = 'True' ORDER BY ID", 3464);
        AssertOpenAceError(db, "SELECT ID FROM TBool WHERE Y = '-1' ORDER BY ID", 3464);

        // ORDER BY Y ASC / DESC / (Y = I) ASC (calls 205..216)
        Assert.Equal([1, 3, 5, 7, 2, 4, 6], QueryInts(db, "SELECT ID, Y FROM TBool ORDER BY Y ASC, ID ASC"));
        Assert.Equal([2, 4, 6, 1, 3, 5, 7], QueryInts(db, "SELECT ID, Y FROM TBool ORDER BY Y DESC, ID ASC"));
        Assert.Equal([6, 7, 1, 2, 3, 4, 5], QueryInts(db, "SELECT ID, (Y = I) AS cmp FROM TBool ORDER BY (Y = I) ASC, ID ASC"));

        // Literal True/False vs text in SELECT (bc_lit calls 169..171): a8 fails 3464 at read, others match exact values
        using (BoundSelect plan = BoundSelect.Prepare(
            "SELECT (True='True') AS a1, (False='False') AS a2, (True='-1') AS a3, (False='0') AS a4, (True='1') AS a5, (True='abc') AS a6, (False='abc') AS a7, (True<'0') AS a8, (False>'-1') AS a9, (True=Null) AS a10, (False<=Null) AS a11 FROM TBool WHERE ID = 1",
            db,
            out SqlFailure? bf)!)
        {
            Assert.Null(bf);
            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? of)!;
            Assert.Null(of);
            Assert.False(cur.Eof);
            short?[] expected = [-1, 0, -1, -1, -1, -1, 0, null, 0, null, null];
            for (int col = 0; col < 11; col++)
            {
                bool ok = cur.Read(col, out NativeVariant v, out SqlFailure? rf);
                if (col == 7)
                {
                    Assert.False(ok);
                    Assert.Equal(3464, rf!.Number);
                }
                else
                {
                    Assert.True(ok, $"col {col}: {rf}");
                    if (expected[col] is null)
                    {
                        Assert.Equal((ushort)VarType.Null, v.Vt);
                    }
                    else
                    {
                        Assert.Equal((ushort)VarType.I2, v.Vt);
                        Assert.Equal(expected[col]!.Value, (short)v.Int64);
                    }
                }
            }
        }

        // TTxt: InStr, InStrRev, Replace across all 9 rows (calls 53, 71, 107)
        List<object?[]> insRows = ReadRows(db, "SELECT ID, InStr(H, N) AS def_m, InStr(1, H, N, 0) AS bin_m, InStr(1, H, N, 1) AS txt_m FROM TTxt ORDER BY ID");
        Assert.Equal(9, insRows.Count);
        Assert.Equal(new object?[] { 3, 5, 0, 12 }, insRows[2]);
        Assert.Equal(new object?[] { 4, 5, 5, 5 }, insRows[3]);
        Assert.Equal(new object?[] { 5, 0, 0, 0 }, insRows[4]);
        Assert.Equal(new object?[] { 6, 0, 0, 0 }, insRows[5]);
        Assert.Equal(new object?[] { 7, null, null, null }, insRows[6]);

        List<object?[]> irRows = ReadRows(db, "SELECT ID, InStrRev(H, N) AS def_m, InStrRev(H, N, -1, 0) AS bin_m, InStrRev(H, N, -1, 1) AS txt_m, InStrRev(H, N, -1, 2) AS db_m FROM TTxt WHERE ID <= 6 ORDER BY ID");
        Assert.Equal(new object?[] { 1, 6, 0, 6, 6 }, irRows[0]);
        Assert.Equal(new object?[] { 2, 9, 9, 9, 9 }, irRows[1]);
        Assert.Equal(new object?[] { 3, 12, 0, 12, 12 }, irRows[2]);
        Assert.Equal(new object?[] { 4, 5, 5, 5, 5 }, irRows[3]);
        Assert.Equal(new object?[] { 5, 0, 0, 0, 0 }, irRows[4]);
        Assert.Equal(new object?[] { 6, 0, 0, 0, 0 }, irRows[5]);

        List<object?[]> repRows = ReadRows(db, "SELECT ID, Replace(H, N, R) AS def_m, Replace(H, N, R, 1, -1, 0) AS bin_m, Replace(H, N, R, 1, -1, 1) AS txt_m, Replace(H, N, R, 1, -1, 2) AS db_m FROM TTxt WHERE ID <= 6 ORDER BY ID");
        Assert.Equal(new object?[] { 1, "XdeX", "AbCdeAbC", "XdeX", "XdeX" }, repRows[0]);
        Assert.Equal(new object?[] { 2, "cafE CAFE", "café CAFE", "cafE CAFE", "cafE CAFE" }, repRows[1]);
        Assert.Equal(new object?[] { 3, "straSSe STRASSE", "straße STRASSE", "straße STRASSE", "straße STRASSE" }, repRows[2]);
        Assert.Equal(new object?[] { 4, "strasse", "strasse", "strasse", "strasse" }, repRows[3]);
        Assert.Equal(new object?[] { 5, "Ａｂｃ", "Ａｂｃ", "Ａｂｃ", "Ａｂｃ" }, repRows[4]);
        Assert.Equal(new object?[] { 6, "abc", "abc", "abc", "abc" }, repRows[5]);

        // Partition on TNum (calls 217..239)
        List<object?[]> partRows = ReadRows(db, "SELECT ID, Partition(V, 0, 20, 5) AS p5, Partition(V, 0, 20, 1) AS p1 FROM TNum ORDER BY ID");
        Assert.Equal(10, partRows.Count);
        Assert.Equal(new object?[] { 1, "  :-1", "  :-1" }, partRows[0]);
        Assert.Equal(new object?[] { 8, "20:20", "20:20" }, partRows[7]);
        Assert.Equal(new object?[] { 9, "21:  ", "21:  " }, partRows[8]);
        Assert.Equal(new object?[] { 10, null, null }, partRows[9]);
    }

    // -------------------------------------------------------------------------
    // 2. r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R_q103_sql_syntax_owneraccess_distinctrow_and_ddl_fieldname_pair_match_oracle_on_accdb_and_mdb(bool isJet4Mdb)
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q103-ready-gate",
            "sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb");
        byte[] oracleSnap = isJet4Mdb ? snaps["mdb-after-all"] : snaps["accdb-after-all"];

        // Verify QuerySql.Render on oracle's persisted QOwner QueryDef matches call 121 / 309 verbatim!
        using (var oracleFile = new MemoryDatabaseFile(oracleSnap, D.PageSize))
        {
            var oracleCache = new PageCache(oracleFile, oracleFile.Incarnation, D.PageSize, 128);
            CatalogSnapshot oracleCat = CatalogBootstrap.Open(oracleCache, D, oracleFile.PageCount, out CatalogFailure? catFail)!;
            Assert.Null(catFail);
            QueryCatalog qcat = QueryCatalog.Read(oracleCache, D, oracleCat, oracleFile.PageCount, out string? qFail)!;
            Assert.Null(qFail);
            SavedQuery qOwner = Assert.Single(qcat.Queries, q => string.Equals(q.Name, "QOwner", StringComparison.OrdinalIgnoreCase));
            RenderedSql rendered = QuerySql.Render(qOwner);
            Assert.Null(rendered.NotModelled);
            Assert.Equal("SELECT ID, Cat\r\nFROM TP\r\nORDER BY ID\r\nWITH OWNERACCESS OPTION;\r\n", rendered.Text);
        }

        byte[] empty = isJet4Mdb
            ? NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedNow), D)
            : NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);

        // Jet 4 MDB replay opens exclusively matching eng.CreateDatabase(..., 64) in d0faa914be.a1 call 276;
        // ACCDB keeps shared session to also cover the shared-ACCDB TDaoSpc 3125 check below.
        using var db = new WritableSqlFixture(empty, exclusive: isJet4Mdb);

        AssertOk(ActionExecutor.Execute("CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, Cat TEXT(10), Grp TEXT(10), Score LONG, Val LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (1, 'A', 'X', 100, 10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (2, 'A', 'Y', 100, 20)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (3, 'B', 'X', 80, 30)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (4, 'B', 'Y', 80, 40)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (5, 'C', 'X', 60, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TP VALUES (6, 'C', 'Y', 40, 60)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TC (CID LONG CONSTRAINT PK_TC PRIMARY KEY, PID LONG, Tag TEXT(10))", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (10, 1, 't1')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (11, 1, 't2')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (12, 2, 't3')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TC VALUES (13, 3, 't4')", db, DbFailOnError));

        // DISTINCTROW over INNER JOIN + ORDER BY (calls 16..26, 289..290)
        List<object?[]> dr1 = ReadRows(db, "SELECT DISTINCTROW TP.ID, TP.Cat FROM TP INNER JOIN TC ON TP.ID = TC.PID ORDER BY TP.ID");
        Assert.Equal(3, dr1.Count);
        Assert.Equal(new object?[] { 1, "A" }, dr1[0]);
        Assert.Equal(new object?[] { 2, "A" }, dr1[1]);
        Assert.Equal(new object?[] { 3, "B" }, dr1[2]);
        Assert.Equal(["A", "A", "B"], QueryTexts(db, "SELECT DISTINCTROW TP.Cat FROM TP INNER JOIN TC ON TP.ID = TC.PID ORDER BY TP.Cat"));
        Assert.Equal(["A", "B"], QueryTexts(db, "SELECT DISTINCT TP.Cat FROM TP INNER JOIN TC ON TP.ID = TC.PID ORDER BY TP.Cat"));
        // Unrecorded LEFT JOIN + ORDER BY and TOP + ORDER BY DISTINCTROW stay refused by name.
        AssertOpenNotModelled(db, "SELECT DISTINCTROW TP.Cat FROM TP LEFT JOIN TC ON TP.ID = TC.PID ORDER BY TP.Cat", "NotModelled.DistinctRow");
        AssertOpenNotModelled(db, "SELECT DISTINCTROW TOP 1 TP.Cat FROM TP INNER JOIN TC ON TP.ID = TC.PID ORDER BY TP.Cat", "NotModelled.DistinctRow");

        // TOP N / TOP N PERCENT ties vs WITH TIES (3141) (calls 28..45, 293..297)
        Assert.Equal(2, ReadRows(db, "SELECT TOP 2 ID, Score FROM TP ORDER BY Score DESC").Count);
        Assert.Equal(4, ReadRows(db, "SELECT TOP 3 ID, Score FROM TP ORDER BY Score DESC").Count);
        Assert.Equal(2, ReadRows(db, "SELECT TOP 2 PERCENT ID, Score FROM TP ORDER BY Score DESC").Count);
        Assert.Equal(4, ReadRows(db, "SELECT TOP 50 PERCENT ID, Score FROM TP ORDER BY Score DESC").Count);
        Assert.Null(BoundSelect.Prepare("SELECT TOP 2 PERCENT WITH TIES ID, Score FROM TP ORDER BY Score DESC", db, out SqlFailure? tiesFail));
        Assert.Equal(3141, tiesFail!.Number);

        // Symmetric BETWEEN with reversed bounds (calls 48..54)
        Assert.Equal([1, 2, 3, 4, 5], QueryInts(db, "SELECT ID FROM TP WHERE Score BETWEEN 100 AND 60 ORDER BY ID"));
        List<object?[]> revBetween = ReadRows(db, "SELECT (5 BETWEEN 10 AND 1) AS rev_b, (5 BETWEEN 1 AND 10) AS fwd_b, (5 NOT BETWEEN 10 AND 1) AS not_rev_b FROM TP WHERE ID = 1");
        Assert.Equal(new object?[] { (short)-1, (short)-1, (short)0 }, revBetween[0]);

        // ORDER BY ordinals & out-of-range 3070 (calls 97..106, 304..305)
        List<object?[]> ord1 = ReadRows(db, "SELECT ID, Score, Cat FROM TP ORDER BY 2 DESC, 1 ASC");
        Assert.Equal(new object?[] { 1, 100, "A" }, ord1[0]);
        Assert.Equal(new object?[] { 6, 40, "C" }, ord1[5]);
        List<object?[]> ord2 = ReadRows(db, "SELECT Cat, Sum(Val) AS S FROM TP GROUP BY Cat ORDER BY 2 DESC, 1 ASC");
        Assert.Equal("B", ord2[0][0]);
        Assert.Equal("C", ord2[1][0]);
        Assert.Equal("A", ord2[2][0]);
        Assert.Null(BoundSelect.Prepare("SELECT ID, Score FROM TP ORDER BY 3", db, out SqlFailure? ordFail));
        Assert.Equal(3070, ordFail!.Number);

        // TRANSFORM ... PIVOT ... IN ('Y', 'X', 'Z') & ORDER BY ... PIVOT (calls 76..95, 300..302)
        List<object?[]> pv2 = ReadRows(db, "TRANSFORM Sum(Val) SELECT Cat FROM TP GROUP BY Cat PIVOT Grp IN ('Y', 'X', 'Z')");
        Assert.Equal(3, pv2.Count);
        Assert.Equal(new object?[] { "A", 20.0, 10.0, null }, pv2[0]);
        Assert.Equal(new object?[] { "B", 40.0, 30.0, null }, pv2[1]);
        Assert.Equal(new object?[] { "C", 60.0, null, null }, pv2[2]);
        List<object?[]> pv3 = ReadRows(db, "TRANSFORM Count(ID) SELECT Cat, Score FROM TP WHERE Score >= 60 GROUP BY Cat, Score ORDER BY Cat DESC, Score ASC PIVOT Grp");
        Assert.Equal(new object?[] { "C", 60, 1, null }, pv3[0]);
        Assert.Equal(new object?[] { "B", 80, 1, 1 }, pv3[1]);
        Assert.Equal(new object?[] { "A", 100, 1, 1 }, pv3[2]);

        // WITH OWNERACCESS OPTION + ORDER BY (OpenRecordset & CreateQueryDef + persisted SQL) (calls 116..127, 308..311)
        List<object?[]> ow1 = ReadRows(db, "SELECT ID, Cat FROM TP ORDER BY ID WITH OWNERACCESS OPTION");
        Assert.Equal(6, ow1.Count);
        Assert.Equal(new object?[] { 1, "A" }, ow1[0]);
        Assert.Equal(new object?[] { 6, "C" }, ow1[5]);

        QueryDefinitionCompilation qOwnerComp = QueryDefinitionCompiler.Compile("SELECT ID, Cat FROM TP ORDER BY ID WITH OWNERACCESS OPTION");
        Assert.True(qOwnerComp.Succeeded, qOwnerComp.Failure?.ToString());
        ulong nowBits = SchemaWriter.DateBits(FixedNow);
        SchemaOutcome qOwnerOut = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("QOwner", qOwnerComp.Family, qOwnerComp.Rows!),
            nowBits,
            nowBits,
            out _);
        Assert.True(qOwnerOut.Succeeded, qOwnerOut.Refused?.NotWritten ?? qOwnerOut.Accepted.Detail);
        db.OnSchemaPublished(qOwnerOut.ExtentPages);

        QueryCatalog liveQcat = QueryCatalog.Read(db.Cache, D, db.Catalog, db.PageCount, out string? lqFail)!;
        Assert.Null(lqFail);
        SavedQuery liveQOwner = Assert.Single(liveQcat.Queries, q => q.Name == "QOwner");
        RenderedSql liveRendered = QuerySql.Render(liveQOwner);
        Assert.Null(liveRendered.NotModelled);
        Assert.Equal("SELECT ID, Cat\r\nFROM TP\r\nORDER BY ID\r\nWITH OWNERACCESS OPTION;\r\n", liveRendered.Text);

        // TScan / TScanPk / TU1 / TU2 / TJ1 / TJ2 / TJ2Ix (calls 128..222 ACCDB, 312..341 MDB)
        AssertOk(ActionExecutor.Execute("CREATE TABLE TScan (ID LONG, Pad TEXT(255))", db, DbFailOnError));
        if (!isJet4Mdb)
        {
            AssertOk(ActionExecutor.Execute("CREATE TABLE TScanPk (ID LONG CONSTRAINT PK_TS PRIMARY KEY, Pad TEXT(255))", db, DbFailOnError));
        }
        int scanCount = isJet4Mdb ? 18 : 24;
        for (int i = 1; i <= scanCount; i++)
        {
            char ch = (char)('a' + i - 1);
            AssertOk(ActionExecutor.Execute($"INSERT INTO TScan VALUES ({i}, String(240,'{ch}'))", db, DbFailOnError));
        }
        if (!isJet4Mdb)
        {
            AssertOk(ActionExecutor.Execute("INSERT INTO TScanPk SELECT ID, Pad FROM TScan", db, DbFailOnError));
        }
        AssertOk(ActionExecutor.Execute("DELETE FROM TScan WHERE ID IN (2, 10, 11, 12, 13)", db, DbFailOnError));
        if (!isJet4Mdb)
        {
            AssertOk(ActionExecutor.Execute("DELETE FROM TScanPk WHERE ID IN (2, 10, 11, 12, 13)", db, DbFailOnError));
        }
        for (int i = 0; i < 6; i++)
        {
            char ch = (char)('A' + i);
            AssertOk(ActionExecutor.Execute($"INSERT INTO TScan VALUES ({101 + i}, String(240,'{ch}'))", db, DbFailOnError));
        }
        if (!isJet4Mdb)
        {
            for (int i = 0; i < 6; i++)
            {
                char ch = (char)('A' + i);
                AssertOk(ActionExecutor.Execute($"INSERT INTO TScanPk VALUES ({101 + i}, String(240,'{ch}'))", db, DbFailOnError));
            }
            AssertOk(ActionExecutor.Execute("CREATE TABLE TU1 (K LONG, V TEXT(10))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU1 VALUES (2, 'u1a')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU1 VALUES (1, 'u1b')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU1 VALUES (2, 'u1c')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU1 VALUES (3, 'u1d')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TU2 (K LONG, V TEXT(10))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU2 VALUES (2, 'u2a')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU2 VALUES (1, 'u2b')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TU2 VALUES (2, 'u1a')", db, DbFailOnError));
            Assert.Equal(6, ReadRows(db, "SELECT K, V FROM TU1 UNION SELECT K, V FROM TU2").Count);
            Assert.Equal(7, ReadRows(db, "SELECT K, V FROM TU1 UNION ALL SELECT K, V FROM TU2").Count);

            AssertOk(ActionExecutor.Execute("CREATE TABLE TJ1 (ID LONG, K LONG, Lbl TEXT(10))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ1 VALUES (1, 30, 'a')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ1 VALUES (2, 10, 'b')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ1 VALUES (3, 20, 'c')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ1 VALUES (4, 40, 'd')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TJ2 (ID LONG, K LONG, Rbl TEXT(10))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ2 VALUES (1, 20, 'x')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ2 VALUES (2, 10, 'y')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ2 VALUES (3, 30, 'z')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ2 VALUES (4, 10, 'w')", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TJ2Ix (ID LONG, K LONG, Rbl TEXT(10))", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE INDEX IX_TJ2K ON TJ2Ix (K)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("INSERT INTO TJ2Ix SELECT ID, K, Rbl FROM TJ2", db, DbFailOnError));
            Assert.Equal(4, ReadRows(db, "SELECT TJ1.ID, TJ1.K, TJ2.ID, TJ2.Rbl FROM TJ1 INNER JOIN TJ2 ON TJ1.K = TJ2.K").Count);
            Assert.Equal(5, ReadRows(db, "SELECT TJ1.ID, TJ1.K, TJ2.ID, TJ2.Rbl FROM TJ1 LEFT JOIN TJ2 ON TJ1.K = TJ2.K").Count);
            Assert.Equal(4, ReadRows(db, "SELECT TJ1.ID, TJ1.K, TJ2Ix.ID, TJ2Ix.Rbl FROM TJ1 INNER JOIN TJ2Ix ON TJ1.K = TJ2Ix.K").Count);
            Assert.Equal(5, ReadRows(db, "SELECT TJ1.ID, TJ1.K, TJ2Ix.ID, TJ2Ix.Rbl FROM TJ1 LEFT JOIN TJ2Ix ON TJ1.K = TJ2Ix.K").Count);
        }

        // DdlFieldNamePair (calls 223..269 ACCDB, 342..356 MDB)
        Assert.Equal(3380, ActionExecutor.Execute("CREATE TABLE TDup1 (A LONG, a LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE TDup2 (A LONG)", db, DbFailOnError));
        Assert.Equal(3380, ActionExecutor.Execute("ALTER TABLE TDup2 ADD COLUMN a LONG", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAcc1 (e LONG, é LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAcc2 (e LONG)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("ALTER TABLE TAcc2 ADD COLUMN é LONG", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TRes ([Select] LONG, [From] LONG, [Order] LONG, [Group] LONG, [Text] TEXT(10), [Date] DATETIME, [Value] LONG, [Index] LONG)", db, DbFailOnError));
        if (!isJet4Mdb)
        {
            AssertOk(ActionExecutor.Execute("INSERT INTO TRes VALUES (1, 2, 3, 4, 'ok', #2024-03-05#, 7, 8)", db, DbFailOnError));
            AssertOk(ActionExecutor.Execute("CREATE TABLE TResBad (Select LONG)", db, DbFailOnError));
        }
        AssertOk(ActionExecutor.Execute("CREATE TABLE TLen64 (c012345678901234567890123456789012345678901234567890123456789012 LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE TLen65 (c0123456789012345678901234567890123456789012345678901234567890123 LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("ALTER TABLE TLen64 ADD COLUMN d0123456789012345678901234567890123456789012345678901234567890123 LONG", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE t012345678901234567890123456789012345678901234567890123456789012 (ID LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE t0123456789012345678901234567890123456789012345678901234567890123 (ID LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE TSpc1 ([ A ] LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE TSpc2 ([ A] LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE TSpc3 ([A ] LONG)", db, DbFailOnError));
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [ TSpcT1 ] (ID LONG)", db, DbFailOnError).Failure?.Number);
        AssertOk(ActionExecutor.Execute("CREATE TABLE [TSpcT2 ] (ID LONG)", db, DbFailOnError));

        // Direct SchemaWriter 3125 checks: shared ACCDB DAO TDaoSpc index-0 leading space & 65-char AlterAddColumn;
        // unrecorded DAO index > 0 / MDB DAO invalid field name stays refused by name (Gate 4 Finding 4).
        SchemaOutcome daoSpc = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest("TDaoSpc", [new NewField(" A ", NewFieldType.Long), new NewField("B ", NewFieldType.Long)], Route: SchemaRoute.Dao),
            nowBits,
            nowBits);
        if (!isJet4Mdb)
        {
            Assert.Equal(3125, daoSpc.Refused?.Error);
        }
        else
        {
            Assert.Null(daoSpc.Refused?.Error);
            Assert.NotNull(daoSpc.Refused?.NotWritten);
        }
        SchemaOutcome daoSpcIdx1 = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest("TDaoSpc2", [new NewField("ID", NewFieldType.Long), new NewField(" A ", NewFieldType.Long)], Route: SchemaRoute.Dao),
            nowBits,
            nowBits);
        Assert.Null(daoSpcIdx1.Refused?.Error);
        Assert.NotNull(daoSpcIdx1.Refused?.NotWritten);
        SchemaOutcome alt65 = db.OpenSchemaWriter(out _)!.AlterAddColumn(
            db.Workspace,
            new AlterAddColumnRequest("TLen64", new NewField("d0123456789012345678901234567890123456789012345678901234567890123", NewFieldType.Long), SchemaRoute.Sql),
            nowBits);
        Assert.Equal(3125, alt65.Refused?.Error);

        // Verify trailing space preserved on TSpc3.[A ] and TAcc1.(e, é)
        Assert.Equal("A ", OpenTableDef(db, "TSpc3").Columns[0].Name);
        TableDefinition tAcc1 = OpenTableDef(db, "TAcc1");
        Assert.Equal(["e", "é"], tAcc1.Columns.Select(c => c.Name).ToArray());

        FlushClose(db);
        byte[] finalImg = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(finalImg, D).Problems);

        // Full NativeImageComparison against ACE 16 kept snapshot (accdb-after-all 105p / mdb-after-all 52p): 0 findings!
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleSnap, finalImg, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{(isJet4Mdb ? "mdb-after-all" : "accdb-after-all")}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));

        // Verify QOwner MSysQueries rows match oracle snapshot's QOwner rows exactly!
        using var candFile = new MemoryDatabaseFile(finalImg, D.PageSize);
        var candCache = new PageCache(candFile, candFile.Incarnation, D.PageSize, 128);
        CatalogSnapshot candCat = CatalogBootstrap.Open(candCache, D, candFile.PageCount, out _)!;
        SavedQuery candQOwner = Assert.Single(QueryCatalog.Read(candCache, D, candCat, candFile.PageCount, out _)!.Queries, q => q.Name == "QOwner");
        using var oraFile2 = new MemoryDatabaseFile(oracleSnap, D.PageSize);
        var oraCache2 = new PageCache(oraFile2, oraFile2.Incarnation, D.PageSize, 128);
        CatalogSnapshot oraCat2 = CatalogBootstrap.Open(oraCache2, D, oraFile2.PageCount, out _)!;
        SavedQuery oraQOwner = Assert.Single(QueryCatalog.Read(oraCache2, D, oraCat2, oraFile2.PageCount, out _)!.Queries, q => q.Name == "QOwner");
        Assert.Equal(oraQOwner.Rows.Count, candQOwner.Rows.Count);
        for (int i = 0; i < oraQOwner.Rows.Count; i++)
        {
            Assert.Equal(oraQOwner.Rows[i].Attribute, candQOwner.Rows[i].Attribute);
            Assert.Equal(oraQOwner.Rows[i].Flag, candQOwner.Rows[i].Flag);
            Assert.Equal(oraQOwner.Rows[i].Name1, candQOwner.Rows[i].Name1);
            Assert.Equal(oraQOwner.Rows[i].Name2, candQOwner.Rows[i].Name2);
            Assert.Equal(oraQOwner.Rows[i].Expression, candQOwner.Rows[i].Expression);
        }
    }

    // -------------------------------------------------------------------------
    // 3a. r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 call 132)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q99_shared_dao_tabledefs_append_bigint_absorbs_pending_tabledef_commit_and_keeps_datetime2_refused()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        ulong nowBits = SchemaWriter.DateBits(FixedNow);

        using var db = new WritableSqlFixture(empty);
        // Preceding scalar TableDefs.Append (Tm_YesNo_Ok, call 108) queues DeferredCatalogCommitKind.TableDefAppend
        // and holds a shared session extent reservation.
        SchemaOutcome yesNoOk = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "Tm_YesNo_Ok",
                [new NewField("ID", NewFieldType.Long), new NewField("C", NewFieldType.YesNo, DefaultValue: "=Timer() / 1000")],
                Route: SchemaRoute.Dao),
            nowBits,
            nowBits);
        Assert.True(yesNoOk.Succeeded, yesNoOk.Refused?.NotWritten ?? yesNoOk.Accepted.Detail);
        db.OnSchemaPublished(yesNoOk.ExtentPages);

        // Call 132: Tm_BigInt (ID Long, C BigInt DefaultValue="=Timer()") while TableDefAppend is pending succeeds!
        SchemaOutcome bigIntOk = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "Tm_BigInt",
                [new NewField("ID", NewFieldType.Long), new NewField("C", NewFieldType.BigInt, DefaultValue: "=Timer()")],
                Route: SchemaRoute.Dao),
            nowBits,
            nowBits);
        Assert.True(bigIntOk.Succeeded, bigIntOk.Refused?.NotWritten ?? bigIntOk.Accepted.Detail);
        db.OnSchemaPublished(bigIntOk.ExtentPages);

        // Unrecorded neighbour: DateTime2 while TableDefAppend is pending stays refused by name.
        SchemaOutcome dt2Refused = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "Tm_Dt2",
                [new NewField("ID", NewFieldType.Long), new NewField("C", NewFieldType.DateTime2, DefaultValue: "=Now()")],
                Route: SchemaRoute.Dao),
            nowBits,
            nowBits);
        Assert.False(dt2Refused.Succeeded);
        Assert.Equal(MutationOpen.Publication, dt2Refused.Accepted.Open);

        FlushClose(db);
        byte[] img = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(img, D).Problems);

        // Confirm Tm_BigInt is readable and stores BigInt column C.
        TableDefinition tmBigInt = OpenTableDef(db, "Tm_BigInt");
        Assert.Equal(NativeTypes.BigInt, tmBigInt.Columns[1].TypeCode);
    }

    // -------------------------------------------------------------------------
    // 3b. r-q101-ready-gate/edit-complex-row-delete-accdb (c0d0f99ec8.a1 call 40)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q101_complex_and_appendonly_setup_across_TMix_and_TAll_clears_superseded_deferred_commit_cleanly()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedNow), D);
        ulong nowBits = SchemaWriter.DateBits(FixedNow);

        using var db = new WritableSqlFixture(empty);
        // Calls 7..8: CREATE TABLE TMix and TAll
        AssertOk(ActionExecutor.Execute("CREATE TABLE TMix (ID COUNTER CONSTRAINT PK_TMix PRIMARY KEY, Title TEXT(30))", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("CREATE TABLE TAll (ID COUNTER CONSTRAINT PK_TAll PRIMARY KEY, Title TEXT(20))", db, DbFailOnError));

        // Calls 14..24: TMix gets Tags (109), Nums (104), Docs (101), Notes (Memo 12), then Notes.AppendOnly = True.
        foreach (NewField f in new[]
        {
            new NewField("Tags", NewFieldType.ComplexText),
            new NewField("Nums", NewFieldType.ComplexLong),
            new NewField("Docs", NewFieldType.Attachment),
            new NewField("Notes", NewFieldType.Memo),
        })
        {
            SchemaOutcome add = db.OpenSchemaWriter(out _)!.AddField(db.Workspace, new AddFieldRequest("TMix", f, SchemaRoute.Dao), nowBits);
            Assert.True(add.Succeeded, $"TMix.{f.Name}: {add.Refused?.NotWritten ?? add.Accepted.Detail}");
            db.OnSchemaPublished(add.ExtentPages);
        }
        SchemaOutcome mixAo = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TMix", "Notes", appendOnly: true, nowBits);
        Assert.True(mixAo.Succeeded, $"TMix.Notes.AppendOnly: {mixAo.Refused?.NotWritten ?? mixAo.Accepted.Detail}");
        db.OnSchemaPublished(mixAo.ExtentPages);

        // Calls 31..41: TAll gets Tags (109), Nums (104), Docs (101), Notes (Memo 12, call 40!), then Notes.AppendOnly = True.
        foreach (NewField f in new[]
        {
            new NewField("Tags", NewFieldType.ComplexText),
            new NewField("Nums", NewFieldType.ComplexLong),
            new NewField("Docs", NewFieldType.Attachment),
            new NewField("Notes", NewFieldType.Memo),
        })
        {
            SchemaOutcome add = db.OpenSchemaWriter(out _)!.AddField(db.Workspace, new AddFieldRequest("TAll", f, SchemaRoute.Dao), nowBits);
            Assert.True(add.Succeeded, $"TAll.{f.Name}: {add.Refused?.NotWritten ?? add.Accepted.Detail}");
            db.OnSchemaPublished(add.ExtentPages);
        }
        SchemaOutcome allAo = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TAll", "Notes", appendOnly: true, nowBits);
        Assert.True(allAo.Succeeded, $"TAll.Notes.AppendOnly: {allAo.Refused?.NotWritten ?? allAo.Accepted.Detail}");
        db.OnSchemaPublished(allAo.ExtentPages);

        FlushClose(db);
        byte[] img = db.Image.Snapshot();
        Assert.Empty(Inspector.Inspect(img, D).Problems);

        // Verify both TMix and TAll have all 6 expected columns (ID, Title, Tags, Nums, Docs, Notes + hidden VersionHistory_*)
        Assert.Equal(7, OpenTableDef(db, "TMix").Columns.Count);
        Assert.Equal(7, OpenTableDef(db, "TAll").Columns.Count);
    }

    private static TableDefinition OpenTableDef(WritableSqlFixture db, string name) => db.Table(name)!;

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void AssertOk(ActionOutcome o) =>
        Assert.True(o.Succeeded, o.Failure?.ToString() ?? "action failed");

    private static void AssertOpenAceError(WritableSqlFixture db, string sql, int expectedError)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(plan is not null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.False(of!.IsNotModelled, $"{sql}: {of}");
        Assert.Equal(expectedError, of.Number);
    }

    private static void AssertOpenNotModelled(WritableSqlFixture db, string sql, string expectedTag)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(plan is not null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.Equal(expectedTag, of!.NotModelled);
    }

    private static int?[] QueryInts(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf)!;
        Assert.Null(bf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? of)!;
        Assert.Null(of);
        var values = new List<int?>();
        for (; !cur.Eof; cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            values.Add(v.Vt is 0 or 1 ? null : (int)v.Int64);
        }
        return [.. values];
    }

    private static string[] QueryTexts(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf)!;
        Assert.Null(bf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? of)!;
        Assert.Null(of);
        var values = new List<string>();
        for (; !cur.Eof; cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            values.Add(v.Vt is 0 or 1 ? "" : (v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString()));
        }
        return [.. values];
    }

    private static List<object?[]> ReadRows(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf)!;
        Assert.True(plan is not null, $"{sql}: {bf}");
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? of)!;
        Assert.True(cur is not null, $"{sql}: {of}");
        var rows = new List<object?[]>();
        for (; !cur.Eof; cur.MoveNext())
        {
            object?[] row = new object?[cur.Columns.Count];
            for (int c = 0; c < cur.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"{sql} col {c}: {rf}");
                row[c] = v.Vt switch
                {
                    (ushort)VarType.Empty or (ushort)VarType.Null => null,
                    (ushort)VarType.I2 => (short)v.Int64,
                    (ushort)VarType.I4 => (int)v.Int64,
                    (ushort)VarType.R8 => v.Double,
                    (ushort)VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
        }
        return rows;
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
