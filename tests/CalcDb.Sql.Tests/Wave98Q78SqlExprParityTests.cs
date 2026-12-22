using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 98 Track 1 SQL &amp; Expressions ACE 16 parity tests (<c>R-EXPR-1</c>, <c>R-VAL-1</c>, <c>R-SQL-1</c>,
/// <c>R-DDL-1</c>, <c>R-CAT-1</c>, <c>R-TXN-1</c>):
/// <list type="bullet">
///   <item><c>r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg</c> (<c>1482e5369b.a1</c>) &amp;
///     <c>r-fix-expr-sql/bigint-stored-arith</c> (<c>39720af343.a1</c>): <c>VT_DECIMAL -&gt; BIGINT</c> banker's rounding
///     &amp; <c>hi32 == 0</c> gate, plus 2-arg SQL <c>CDec(arg1, arg2)</c>.</item>
///   <item><c>r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c> (<c>b4887e5bdd.a1</c>): exact
///     <c>&lt;= 15</c> / <c>&gt;= 16</c> input-row cutoff for General-collation <c>DISTINCT</c>/<c>UNION</c>
///     representative spelling while keeping <c>GROUP BY</c> first-seen at <c>N = 16</c>.</item>
///   <item><c>r-q-expr-sql/act-owneraccess-routes</c> (<c>1e75ddae31.a1</c> calls 41..64, 181..204): multi-row
///     <c>dbFailOnError</c> <c>INSERT ... SELECT</c> flushes a pending <c>QueryDef</c> deferred catalog commit.</item>
///   <item><c>r-cplx-rebuild/create-rb-rich2-accdb</c>, <c>r-cplx-rebuild/create-rb-rich2-mdb</c> (#10) &amp;
///     <c>r-sql-1/create-accdb-main</c>, <c>r-sql-1/create-mdb-main</c> (#462):
///     multi-column <c>CREATE INDEX ... (Name, Born DESC)</c> and <c>(g, d DESC)</c> matching frozen ACE fixtures.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave98Q78SqlExprParityTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Sql1MdbMainSha = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";

    [Fact]
    public void Rule1_BigIntDecimalOverflowAndTwoArgCDec_MatchSealedQ78AndBigintStoredArith()
    {
        // Replay directly on the kept after-ddl-close .accdb image from r-q78/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1).
        byte[] ddlBytes = LoadKeptHandleBytes(
            Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "bigint-decimal-overflow-and-cdec-2arg", "r-q78-dao-inproc-ready-gate.bigint-decimal-overflow-and-cdec-2arg.1482e5369b.a1.json"),
            "p0");
        using var db = new WritableSqlFixture(ddlBytes);

        // Populate Dec4 (DECIMAL(28,4)) and Dec0 (DECIMAL(28,0)) exactly as calls 27..50.
        string[] decInserts =
        [
            "INSERT INTO Dec4 (ID, X) VALUES (1, 2147483647)",
            "INSERT INTO Dec4 (ID, X) VALUES (2, 2147483648)",
            "INSERT INTO Dec4 (ID, X) VALUES (3, -2147483648)",
            "INSERT INTO Dec4 (ID, X) VALUES (4, -2147483649)",
            "INSERT INTO Dec4 (ID, X) VALUES (5, 922337203685477)",
            "INSERT INTO Dec4 (ID, X) VALUES (6, 922337203685478)",
            "INSERT INTO Dec4 (ID, X) VALUES (7, 9223372036854774784)",
            "INSERT INTO Dec4 (ID, X) VALUES (8, 9223372036854775807)",
            "INSERT INTO Dec4 (ID, X) VALUES (9, -9223372036854775808)",
            "INSERT INTO Dec4 (ID, X) VALUES (10, 0.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (11, 1.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (12, 2.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (13, 3.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (14, -0.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (15, -1.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (16, -2.5)",
            "INSERT INTO Dec4 (ID, X) VALUES (17, -3.5)",
            "INSERT INTO Dec0 (ID, X) VALUES (51, 2147483647)",
            "INSERT INTO Dec0 (ID, X) VALUES (52, 2147483648)",
            "INSERT INTO Dec0 (ID, X) VALUES (53, 9223372036854775807)",
            "INSERT INTO Dec0 (ID, X) VALUES (54, 9223372036854775808)",
            "INSERT INTO Dec0 (ID, X) VALUES (55, -9223372036854775808)",
            "INSERT INTO Dec0 (ID, X) VALUES (56, -9223372036854775809)",
            "INSERT INTO Dec0 (ID, X) VALUES (57, 9223372036854774784)",
        ];
        foreach (string sql in decInserts)
        {
            ActionOutcome r = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(r.Succeeded, $"{sql} failed: {r.Failure}");
        }

        // Dec4 -> Bg: IDs 1..6 & 10..17 succeed; IDs 7..9 (hi32 != 0) fail 3464 (calls 51..67).
        foreach (int id in new[] { 1, 2, 3, 4, 5, 6, 10, 11, 12, 13, 14, 15, 16, 17 })
        {
            ActionOutcome r = ActionExecutor.Execute($"INSERT INTO Bg (ID, B) SELECT ID, X FROM Dec4 WHERE ID = {id}", db, options: 128);
            Assert.True(r.Succeeded, $"Dec4 ID={id}: {r.Failure}");
        }
        foreach (int id in new[] { 7, 8, 9 })
        {
            ActionOutcome r = ActionExecutor.Execute($"INSERT INTO Bg (ID, B) SELECT ID, X FROM Dec4 WHERE ID = {id}", db, options: 128);
            Assert.False(r.Succeeded);
            Assert.False(r.Failure!.IsNotModelled, r.Failure.ToString());
            Assert.Equal(3464, r.Failure.Number);
        }

        // Dec0 -> Bg: 51, 52, 53, 55, 57 succeed; 54 (Int64.MaxValue+1) and 56 (Int64.MinValue-1) fail 3464 (calls 68..74).
        foreach (int id in new[] { 51, 52, 53, 55, 57 })
        {
            ActionOutcome r = ActionExecutor.Execute($"INSERT INTO Bg (ID, B) SELECT ID, X FROM Dec0 WHERE ID = {id}", db, options: 128);
            Assert.True(r.Succeeded, $"Dec0 ID={id}: {r.Failure}");
        }
        foreach (int id in new[] { 54, 56 })
        {
            ActionOutcome r = ActionExecutor.Execute($"INSERT INTO Bg (ID, B) SELECT ID, X FROM Dec0 WHERE ID = {id}", db, options: 128);
            Assert.False(r.Succeeded);
            Assert.Equal(3464, r.Failure!.Number);
        }

        // Direct literals into Bg (calls 75..82):
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (101, 9223372036854775807)", db, options: 128).Succeeded);
        Assert.Equal(3464, ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (102, 9223372036854775808)", db, options: 128).Failure!.Number);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (103, -9223372036854775808)", db, options: 128).Succeeded);
        Assert.Equal(3464, ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (104, -9223372036854775809)", db, options: 128).Failure!.Number);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (110, 0.5)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (111, 1.5)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (112, 2.5)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (113, 3.5)", db, options: 128).Succeeded);

        // Verify all 25 rows match call 84 (rbg.GetRows):
        (int Id, long B)[] expected =
        [
            (1, 2147483647L),
            (2, 2147483648L),
            (3, -2147483648L),
            (4, -2147483649L),
            (5, 922337203685477L),
            (6, 922337203685478L),
            (10, 0L),
            (11, 2L),
            (12, 2L),
            (13, 4L),
            (14, 0L),
            (15, -2L),
            (16, -2L),
            (17, -4L),
            (51, 2147483647L),
            (52, 2147483648L),
            (53, long.MaxValue),
            (55, long.MinValue),
            (57, 9223372036854774784L),
            (101, long.MaxValue),
            (103, long.MinValue),
            (110, 0L),
            (111, 2L),
            (112, 2L),
            (113, 4L),
        ];
        List<object?[]> rows = ReadRows(db, "SELECT ID, B, VarType(B) AS VT FROM Bg ORDER BY ID");
        Assert.Equal(expected.Length, rows.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Id, rows[i][0]);
            Assert.Equal(expected[i].B, rows[i][1]);
            Assert.Equal(20, rows[i][2]);
        }

        // r-fix-expr-sql/bigint-stored-arith (39720af343.a1 calls 654, 1014, 1374, 1734):
        // SELECT B + 1.5 AS v, VarType(B + 1.5) AS vt FROM Bg:
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (200, 5)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Bg (ID, B) VALUES (201, 4611686018427387904)", db, options: 128).Succeeded);
        List<object?[]> smallArith = ReadRows(db, "SELECT B + 1.5 AS v, VarType(B + 1.5) AS vt FROM Bg WHERE ID = 200");
        Assert.Single(smallArith);
        Assert.Equal(6L, smallArith[0][0]);
        Assert.Equal(14, smallArith[0][1]);

        foreach (int overflowId in new[] { 101, 103, 201 })
        {
            using BoundSelect? plan = BoundSelect.Prepare($"SELECT B + 1.5 AS v, VarType(B + 1.5) AS vt FROM Bg WHERE ID = {overflowId}", db, out SqlFailure? bf);
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(16, rs!.FieldType(0, out _));
            Assert.False(rs.Read(0, out _, out SqlFailure? rf));
            Assert.False(rf!.IsNotModelled, rf.ToString());
            Assert.Equal(3464, rf.Number);
            Assert.True(rs.Read(1, out NativeVariant vtVal, out SqlFailure? vtf), vtf?.ToString());
            Assert.Equal(14L, vtVal.Int64);
        }

        // 2-arg SQL CDec (calls 87..100):
        AssertBindAceError(db, "SELECT CDec(5) AS V FROM One", 3075);
        AssertBindAceError(db, "SELECT CDec(1, 2, 3) AS V FROM One", 3075);
        using (BoundSelect? cdecPlan = BoundSelect.Prepare(
            "SELECT CDec(5, 3) AS V1, CDec(2, 1) AS V2, CDec(123.45, 2) AS V3, CDec('123.45', 2) AS V4, CDec(-5, 3) AS V5, CDec(5, Null) AS V6, CDec(5, 'abc') AS V7 FROM One",
            db,
            out SqlFailure? cdecBindFail))
        {
            Assert.Null(cdecBindFail);
            Assert.Equal(4, cdecPlan!.Columns[0].FieldType);
            using SelectCursor? cdecRs = SelectCursor.Open(cdecPlan, db, ResultKind.Snapshot, out SqlFailure? cdecOpenFail);
            Assert.Null(cdecOpenFail);
            Assert.Equal(4, cdecRs!.FieldType(0, out _));
            for (int col = 0; col < 7; col++)
            {
                Assert.True(cdecRs!.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                Assert.Equal((ushort)VarType.I4, v.Vt);
                Assert.Equal(0L, v.Int64);
            }
        }
        AssertOpenAceError(db, "SELECT CDec(Null, 2) AS V FROM One", 94);
        AssertOpenAceError(db, "SELECT CDec('abc', 2) AS V FROM One", 3464);

        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 166..170):
        // non-literal arg2 in standalone SQL 2-arg CDec returns dbLong (Type 4) VT_I4 0; Decimal overflow stays NotModelled.
        using (BoundSelect? nonLitPlan = BoundSelect.Prepare("SELECT CDec(5, 1 + 1) AS V FROM One", db, out SqlFailure? nonLitFail))
        {
            Assert.Null(nonLitFail);
            Assert.Equal(4, nonLitPlan!.Columns[0].FieldType);
            using SelectCursor? nonLitRs = SelectCursor.Open(nonLitPlan, db, ResultKind.Snapshot, out SqlFailure? nonLitOpenFail);
            Assert.Null(nonLitOpenFail);
            Assert.True(nonLitRs!.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(0L, v.Int64);
        }
        using (BoundSelect? ovfPlan = BoundSelect.Prepare("SELECT CDec(1E30, 2) AS V FROM One", db, out SqlFailure? ovfBindFail))
        {
            Assert.Null(ovfBindFail);
            using SelectCursor? ovfRs = SelectCursor.Open(ovfPlan!, db, ResultKind.Snapshot, out SqlFailure? ovfOpenFail);
            Assert.Null(ovfRs);
            Assert.True(ovfOpenFail!.IsNotModelled, ovfOpenFail.ToString());
        }
    }

    [Fact]
    public void Rule2_DistinctAndUnionRepresentativeSpelling_15FirstSeen16Quicksort_GroupBy16Admitted()
    {
        // Replay directly on the kept after-dml-close .accdb image from r-q78/distinct-ae-spelling-threshold (b4887e5bdd.a1).
        byte[] dmlBytes = LoadKeptHandleBytes(
            Path.Combine("evidence", "r-q78-dao-inproc-ready-gate", "distinct-ae-spelling-threshold", "r-q78-dao-inproc-ready-gate.distinct-ae-spelling-threshold.b4887e5bdd.a1.json"),
            "p1");
        using var db = new WritableSqlFixture(dmlBytes, readOnly: true);

        // <= 15 input rows preserve first-seen spelling across ae/æ, æ/ae, ASCII case, trailing space, and mixed T_SREP:
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_MIX WHERE Id <= 12"));
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_MIX WHERE Id <= 15"));
        Assert.Contains("\u00E6", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_MIX_REV WHERE Id <= 15"));
        Assert.Contains("m", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_CASE WHERE Id <= 14"));
        Assert.Contains("m ", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SPC WHERE Id <= 14"));
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_LT WHERE Id <= 15"));

        string?[] srep12 = ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SREP WHERE Id >= 5");
        Assert.Contains("ABC", srep12);
        Assert.Contains("ae", srep12);
        string?[] srep13 = ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SREP WHERE Id >= 4");
        Assert.Contains("abc ", srep13);
        Assert.Contains("ae", srep13);
        string?[] srep15 = ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SREP WHERE Id >= 2");
        Assert.Contains("abc", srep15);
        Assert.Contains("ae", srep15);

        // UNION <= 15 input rows (7+7=14, 8+7=15) preserve first-seen 'ae' (calls 231..236):
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT S FROM T_UA WHERE Id <= 7 UNION SELECT S FROM T_UB WHERE Id <= 7"));
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT S FROM T_UA WHERE Id <= 8 UNION SELECT S FROM T_UB WHERE Id <= 7"));

        // >= 16 input rows now match ACE 16's exact quicksort representative spellings verbatim (calls 154..240):
        Assert.Contains("\u00E6", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_MIX WHERE Id <= 16"));
        Assert.Contains("ae", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_MIX_REV WHERE Id <= 16"));
        Assert.Contains("M", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_CASE WHERE Id <= 16"));
        Assert.Contains("m", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SPC WHERE Id <= 16"));
        Assert.Contains("\u00E6", ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_LT WHERE Id <= 16"));
        string?[] srep16 = ReadSingleStringColumn(db, "SELECT DISTINCT S FROM T_SREP");
        Assert.Contains("abc", srep16);
        Assert.Contains("\u00E6", srep16);
        Assert.Contains("\u00E6", ReadSingleStringColumn(db, "SELECT S FROM T_UA UNION SELECT S FROM T_UB"));

        // GROUP BY on all 16 rows of T_SREP keeps first-seen spelling (call 228):
        List<object?[]> grp = ReadRows(db, "SELECT S, Count(*) AS Cnt FROM T_SREP GROUP BY S");
        Assert.Equal(11, grp.Count);
        Assert.Contains(grp, r => Equals(r[0], "abc") && Equals(r[1], 5));
        Assert.Contains(grp, r => Equals(r[0], "ae") && Equals(r[1], 2));
    }

    [Theory]
    [InlineData(EmptyAccdbSha)]
    [InlineData(EmptyMdbSha)]
    public void Rule7_MultiRowFailOnErrorInsertSelect_FlushesPendingQueryDefDeferredCommit(string fixtureSha)
    {
        // evidence/r-q-expr-sql/act-owneraccess-routes (1e75ddae31.a1 calls 41 -> 63 ACCDB, calls 181 -> 203 MDB):
        using var db = new WritableSqlFixture(fixtureSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE Ow (ID LONG CONSTRAINT PK_Ow PRIMARY KEY, V LONG)", db).Succeeded);
        Assert.True(DdlExecutor.Execute("CREATE TABLE Ow2 (ID LONG CONSTRAINT PK_Ow2 PRIMARY KEY, V LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Ow VALUES (1, 10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Ow VALUES (2, 20)", db, options: 128).Succeeded);

        // Create a saved QueryDef, leaving a DeferredCatalogCommitKind.QueryDef pending on the file:
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT ID, V FROM Ow WITH OWNERACCESS OPTION;", connect: null);
        Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
        SchemaWriter writer = db.OpenSchemaWriter(out string? wf)!;
        Assert.Null(wf);
        SchemaOutcome qd = writer.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("QOa", compiled.Family, compiled.Rows!),
            SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)),
            SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc)),
            out _);
        Assert.True(qd.Succeeded, qd.ToString());
        db.OnSchemaPublished(qd.ExtentPages);
        Assert.True(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out DeferredCatalogCommit? pending));
        Assert.Equal(DeferredCatalogCommitKind.QueryDef, pending!.Kind);

        // Multi-row INSERT ... SELECT with dbFailOnError (options: 128) flushes pending QueryDef commit and inserts 2 rows:
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO Ow2 (ID, V) SELECT ID, V FROM Ow WITH OWNERACCESS OPTION", db, options: 128);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(2, ins.RecordsAffected);
        Assert.False(db.Workspace.TryPeekDeferredCatalogCommit(db.Cache, out _));

        List<object?[]> ow2 = ReadRows(db, "SELECT ID, V FROM Ow2 ORDER BY ID");
        Assert.Equal(2, ow2.Count);
        Assert.Equal([1, 10], ow2[0]);
        Assert.Equal([2, 20], ow2[1]);
    }

    [Theory]
    [InlineData(EmptyAccdbSha)]
    [InlineData(EmptyMdbSha)]
    public void Rule8a_CreateIndex_TextAscDateTimeDesc_MatchesCreateRbRich2_RefusesPopulated(string fixtureSha)
    {
        // evidence/r-cplx-rebuild/create-rb-rich2-accdb (#10) & create-rb-rich2-mdb (#10):
        // CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC) on empty table, followed by INSERTs.
        using var db = new WritableSqlFixture(fixtureSha);
        Assert.True(DdlExecutor.Execute(
            "CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_Parent PRIMARY KEY, Code TEXT(20) CONSTRAINT UX_Parent_Code UNIQUE, Name TEXT(50), [Note] MEMO, Amount CURRENCY, Born DATETIME, Flag YESNO)",
            db).Succeeded);

        var ix = DdlExecutor.Execute("CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)", db);
        Assert.True(ix.Succeeded, ix.Failure?.ToString());

        Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c11', 'same', 's1', 1.25, #2024-01-11#, True)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c12', 'same', 's2', 2.25, #2024-01-12#, False)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c1', 'a', 's3', 3.25, #2024-01-01#, True)", db, options: 128).Succeeded);

        // Verify the index exists with (Name ASC, Born DESC) and 3 entries in leaf order:
        db.OnSchemaPublished(db.PageCount);
        TableDefinition parent = db.Table("Parent")!;
        LogicalIndex logical = Assert.Single(parent.LogicalIndexes, l => l.Name == "IX_Parent_Name_Born");
        PhysicalIndex phys = parent.PhysicalIndexes.Single(p => p.Number == logical.PhysicalNumber);
        Assert.Equal(2, phys.Columns.Count);
        Assert.True(phys.Columns[0].Ascending);
        Assert.False(phys.Columns[1].Ascending);
        Assert.Equal(3u, phys.UniqueEntryCount);

        // Unprobed neighbour: creating a second (Text, DateTime DESC) index on a populated table stays refused.
        var pop = DdlExecutor.Execute("CREATE INDEX IX_Parent_Code_Born ON Parent (Code, Born DESC)", db);
        Assert.False(pop.Succeeded);
        Assert.True(pop.Failure!.IsNotModelled, pop.Failure.ToString());
    }

    [Theory]
    [InlineData(EmptyAccdbSha, Sql1AccdbMainSha)]
    [InlineData(EmptyMdbSha, Sql1MdbMainSha)]
    public void Rule8b_CreateIndex_LongAscDoubleDesc_MatchesFrozenSql1AgiIndex(string emptySha, string oracleFixtureSha)
    {
        // evidence/r-sql-1/create-accdb-main (#462) & create-mdb-main (#462):
        // CREATE INDEX IX_AGI_gd ON AGI (g, d DESC) over populated 32-row table with 5 Null trailing d values.
        using var db = new WritableSqlFixture(emptySha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE AGI (id LONG, g LONG, d DOUBLE)", db).Succeeded);

        // Copy all 32 rows of AGI from the frozen ACE fixture into our writable table:
        var oracle = new SqlFixture(oracleFixtureSha);
        TableDefinition oracleAgi = oracle.Table("AGI")!;
        LogicalIndex oracleLogical = Assert.Single(oracleAgi.LogicalIndexes, l => l.Name == "IX_AGI_gd");
        PhysicalIndex oraclePhys = oracleAgi.PhysicalIndexes.Single(p => p.Number == oracleLogical.PhysicalNumber);

        List<object?[]> srcRows = ReadRows(oracle, "SELECT id, g, d FROM AGI ORDER BY id");
        Assert.Equal(32, srcRows.Count);
        foreach (object?[] r in srcRows)
        {
            string dSql = r[2] is null
                ? "Null"
                : Convert.ToDouble(r[2]).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO AGI (id, g, d) VALUES ({r[0]}, {r[1]}, {dSql})", db, options: 128);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }

        var ix = DdlExecutor.Execute("CREATE INDEX IX_AGI_gd ON AGI (g, d DESC)", db);
        Assert.True(ix.Succeeded, ix.Failure?.ToString());

        TableDefinition actualAgi = db.Table("AGI")!;
        LogicalIndex actualLogical = Assert.Single(actualAgi.LogicalIndexes, l => l.Name == "IX_AGI_gd");
        PhysicalIndex actualPhys = actualAgi.PhysicalIndexes.Single(p => p.Number == actualLogical.PhysicalNumber);

        Assert.Equal(oraclePhys.Flags, actualPhys.Flags);
        Assert.Equal(oraclePhys.UniqueEntryCount, actualPhys.UniqueEntryCount);
        Assert.Equal(2, actualPhys.Columns.Count);
        Assert.True(actualPhys.Columns[0].Ascending);
        Assert.False(actualPhys.Columns[1].Ascending);

        // Verify the leaf index key bytes match the frozen ACE fixture's leaf entries in exact sort order!
        byte[] oracleKeys = ReadAllIndexKeys(oracleFixtureSha, oracleAgi, oraclePhys);
        byte[] actualKeys = ReadAllIndexKeys(db.Image.Snapshot(), actualAgi, actualPhys);
        Assert.Equal(oracleKeys, actualKeys);
    }

    private static byte[] ReadAllIndexKeys(string fixtureSha, TableDefinition table, PhysicalIndex phys) =>
        ReadAllIndexKeys(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(fixtureSha), table, phys);

    private static byte[] ReadAllIndexKeys(byte[] imageBytes, TableDefinition table, PhysicalIndex phys)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        using var file = new MemoryDatabaseFile(imageBytes, d.PageSize);
        var cache = new PageCache(file, file.Incarnation, d.PageSize, 128);
        var source = new PageSource(cache, (PrivateOverlay?)null);
        using PagePin? pin = source.Pin(phys.RootPage).Pin;
        Assert.NotNull(pin);
        IndexPage? leaf = IndexPages.Decode(pin!.Bytes, d, out string? fail);
        Assert.Null(fail);
        Assert.True(leaf!.IsLeaf);
        // Strip the 4-byte trailing RowId (page+slot) from each entry so only the encoded key bytes are compared:
        using var ms = new MemoryStream();
        foreach (byte[] entry in IndexPages.Entries(leaf))
        {
            Assert.True(entry.Length > 4);
            ms.Write(entry, 0, entry.Length - 4);
            ms.WriteByte(0xFF); // entry separator
        }
        return ms.ToArray();
    }

    private static byte[] LoadKeptHandleBytes(string relativeRecordPath, string handleName)
    {
        string path = Path.Combine(SqlFixture.Root(), relativeRecordPath);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' not found in {relativeRecordPath}");
    }

    private static string?[] ReadSingleStringColumn(ISqlDatabase db, string sql)
    {
        List<object?[]> rows = ReadRows(db, sql);
        return [.. rows.Select(r => (string?)r[0])];
    }

    private static List<object?[]> ReadRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var rows = new List<object?[]>();
        while (!rs!.Eof)
        {
            var row = new object?[plan!.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(rs.Read(c, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                row[c] = v.Type switch
                {
                    VarType.Null => null,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.I8 => v.Int64,
                    VarType.R8 => v.Double,
                    VarType.Bstr => v.Pointer == 0 ? string.Empty : new string(Bstrs.Chars(v.Pointer)),
                    _ => throw new NotSupportedException($"Unexpected VT {v.Type}"),
                };
            }
            rows.Add(row);
            MoveOutcome m = rs.MoveNext();
            Assert.True(m is MoveOutcome.Moved or MoveOutcome.ReachedBoundary);
        }
        return rows;
    }

    private static void AssertBindAceError(ISqlDatabase db, string sql, int expectedNumber)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedNumber, fail.Number);
    }

    private static void AssertOpenAceError(ISqlDatabase db, string sql, int expectedNumber)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(rs);
        Assert.NotNull(of);
        Assert.False(of!.IsNotModelled, of.ToString());
        Assert.Equal(expectedNumber, of.Number);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(rs);
        Assert.NotNull(of);
        Assert.Equal(expectedNotModelled, of!.NotModelled);
    }
}
