using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 95 Track 1 ACE 16 SQL in-process parity tests (<c>W-06/W-07/R-SQL-1/R-SQL-2/R-PAR-1/R-WIRE-1</c>):
/// <list type="bullet">
///   <item>Cluster 1 (<c>r-dec-read</c>): Precision-38 Scale-0 Decimal (<c>CreateField(..., 20)</c>) aggregates
///     (<c>SUM</c> fails 3464 on non-null rows in ACCDB &amp; MDB; empty result returns <c>(Null, Null, Null)</c>;
///     isolated <c>MIN</c>/<c>MAX</c> on non-null rows, <c>Null</c> rows, and <c>AVG</c>/<c>VAR</c> stay refused).</item>
///   <item>Cluster 2 (<c>r-wire</c>, <c>r-sql-1</c>, <c>r-sql-13b</c>, <c>r-fix-expr-sql</c>): <c>&amp;H...</c> 3075
///     excerpts, duplicate <c>ON</c>/unparenthesized <c>JOIN</c> 3075 trimmed excerpts, <c>PIVOT IN (...)</c> 3075
///     excerpts, unparenthesized <c>EXISTS SELECT</c> 3075, <c>AND</c>-chain 3072/3360 limits, duplicate conflicting
///     <c>PARAMETERS</c> 3060 at open, &gt;32 comma-table 3360 &amp; 32 nested <c>INNER JOIN</c> 3072, and
///     <c>DELETE ... WHERE ID = (SELECT ...)</c> multi-row scalar subquery 3354.</item>
///   <item>Cluster 3 (<c>r-q-expr-sql</c>, <c>r-sql-13b</c>, <c>r-fix-expr-sql</c>, <c>r-par-1</c>):
///     <c>WITH OWNERACCESS OPTION</c> <c>SELECT</c>/<c>CreateQueryDef</c>/<c>INSERT...SELECT</c> (ACCDB &amp; MDB),
///     per-expression nesting depth for 32..49 nested subqueries vs 50+ (51 SELECTs) 3360, distinct <c>UNION</c>
///     ASCII-case &amp; trailing-space spelling preservation, derived-table <c>Sum(Long)</c> in crosstabs &amp;
///     <c>Avg(Double)</c> over ordered saved queries, <c>Sum(x * 1)</c> over <c>DECIMAL(18,4)</c>/<c>(28,0)</c>/<c>(28,20)</c>,
///     mixed numeric+text dynamic <c>PIVOT</c> headings, <c>Currency = Decimal</c> join, <c>Currency</c>+<c>Decimal(18,4)</c>
///     <c>UNION</c>/<c>UNION ALL</c> (scale 4 vs top-level scale 10), and <c>BigInt UNION ALL Double</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave95SqlInProcParityTests
{
    private const string Rq32AccdbSha = "55b55055cb8bcf929f6a3b29450ed0545dcb638b14d5b2a4134ac9f15588b0d0";
    private const string Rq32MdbSha = "cbce097e8ef4b8b84f6244a661c7e386a2469aab64057be068e5a169a2e3b1f2";
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Sql1MdbMainSha = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string FixExprSha = "14e62bb80b399f2f7110153e276e8f44d3c244e57506f40dacf1d6ffd3fe9bbf";
    private const string FixParSha = "9dfb95eee7dd18b5aa19cb8b7ca5ad65eb1509febcff1827b8faf6a50c4d1533";
    private const string FixSql1Sha = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7";
    private const string Par1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";

    // ---- Cluster 1: r-dec-read Precision-38 Scale-0 Decimal aggregates ----------------------------------------------

    [Theory]
    [InlineData(Rq32AccdbSha)]
    [InlineData(Rq32MdbSha)]
    public void Cluster1_Precision38Decimal_SumFails3464OnNonNullRows_EmptyReturnsNull_AndNeighboursStayRefused(string fixtureSha)
    {
        // evidence/r-dec-read/accdb-daofield-dao-put (#186), accdb-daofield-sql-literal (#97),
        // mdb-daofield-dao-put (#186), mdb-daofield-sql-literal (#97):
        // SELECT SUM(N) AS SN, MAX(N) AS MN, MIN(N) AS LN over non-null rows of a Precision-38 Scale-0 Decimal column fails 3464.
        // Fixture r-q32-{accdb,mdb} has T.FDec = DECIMAL(38, 0) with Null on ID 1..2 and non-null 7, 12345 on ID 3..4.
        var db = new SqlFixture(fixtureSha);
        using (BoundSelect plan = Prepare(db, "SELECT SUM(FDec) AS SN, MAX(FDec) AS MN, MIN(FDec) AS LN FROM T WHERE ID >= 3"))
        {
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(cursor);
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled);
            Assert.Equal(3464, fail.Number);
            Assert.Equal(SqlMessages.DataTypeMismatch, fail.Message);
        }

        // evidence/r-dec-read/accdb-daofield-ado-put (#181), mdb-daofield-ado-put (#181):
        // When 0 rows match the WHERE filter, SELECT SUM(N), MAX(N), MIN(N) succeeds with 1 row (Null, Null, Null).
        using (BoundSelect emptyPlan = Prepare(db, "SELECT SUM(FDec) AS SN, MAX(FDec) AS MN, MIN(FDec) AS LN FROM T WHERE ID < 0"))
        using (SelectCursor? emptyCur = SelectCursor.Open(emptyPlan, db, ResultKind.Snapshot, out SqlFailure? emptyFail))
        {
            Assert.Null(emptyFail);
            Assert.NotNull(emptyCur);
            Assert.Equal(ColumnTypeRule.NotModelled, emptyPlan.Columns[0].TypeRule);
            Assert.Null(emptyPlan.Columns[0].FieldType);
            Assert.Null(emptyPlan.Columns[0].DecimalPrecision);
            Assert.Null(emptyPlan.Columns[0].DecimalScale);
            Assert.Equal(MoveOutcome.Moved, emptyCur!.MoveFirst());
            for (int col = 0; col < 3; col++)
            {
                Assert.True(emptyCur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                Assert.Equal((ushort)VarType.Null, v.Vt);
            }
        }

        // Unprobed neighbours: AVG / VAR over Precision-38 Scale-0 Decimal still stay NotModelled.AggregateArgumentType at bind;
        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-accdb (a42..a45): MAX(FDec) and SUM(FDec) on Null rows open cleanly.
        AssertBindNotModelled(db, "SELECT AVG(FDec) AS A FROM T WHERE ID >= 3", "NotModelled.AggregateArgumentType");
        AssertBindNotModelled(db, "SELECT VAR(FDec) AS V FROM T WHERE ID >= 3", "NotModelled.AggregateArgumentType");
        using (BoundSelect maxPlan = Prepare(db, "SELECT MAX(FDec) AS MN FROM T WHERE ID >= 3"))
        using (SelectCursor? maxCur = SelectCursor.Open(maxPlan, db, ResultKind.Snapshot, out SqlFailure? maxOpen))
        {
            Assert.Null(maxOpen);
            Assert.NotNull(maxCur);
        }
        using (BoundSelect sumNullPlan = Prepare(db, "SELECT SUM(FDec) AS SN FROM T WHERE ID = 1"))
        using (SelectCursor? sumNullCur = SelectCursor.Open(sumNullPlan, db, ResultKind.Snapshot, out SqlFailure? snOpen))
        {
            Assert.Null(snOpen);
            Assert.True(sumNullCur!.Read(0, out NativeVariant vNull, out _));
            Assert.Equal((ushort)VarType.Null, vNull.Vt);
        }
    }

    // ---- Cluster 2: Exact SQL error codes & syntax descriptions -----------------------------------------------------

    [Theory]
    [InlineData("SELECT &H7FFFFFFF AS V FROM One", "Syntax error (missing operator) in query expression '&H7FFFFFFF'.")]
    [InlineData("SELECT TypeName(&H7FFFFFFF) AS TN, VarType(&H7FFFFFFF) AS VT FROM One", "Syntax error (missing operator) in query expression 'TypeName(&H7FFFFFFF)'.")]
    [InlineData("SELECT &HFFFF AS V FROM One", "Syntax error (missing operator) in query expression '&HFFFF'.")]
    [InlineData("SELECT TypeName(&HFFFF) AS TN, VarType(&HFFFF) AS VT FROM One", "Syntax error (missing operator) in query expression 'TypeName(&HFFFF)'.")]
    [InlineData("SELECT &H80000000& AS V FROM One", "Syntax error (missing operator) in query expression '&H80000000&'.")]
    [InlineData("SELECT TypeName(&H80000000&) AS TN, VarType(&H80000000&) AS VT FROM One", "Syntax error (missing operator) in query expression 'TypeName(&H80000000&)'.")]
    public void Cluster2_HexLiteralTags_Exact3075Excerpt(string sql, string expectedMessage)
    {
        // evidence/r-wire/expr-literal-tags (#279, #286, #290, #297, #301, #308).
        using SelectSyntax? parsed = SqlParser.Parse(sql, out SqlFailure? failure);
        Assert.Null(parsed);
        Assert.NotNull(failure);
        Assert.Equal(3075, failure!.Number);
        Assert.Equal(expectedMessage, failure.Message);
        Assert.True(failure.ExcerptExact);
    }

    [Theory]
    // evidence/r-sql-13b/join-keyword-forms (#95): duplicate ON omits final char 'b'.
    [InlineData("SELECT JA.a, JB.b FROM JA LEFT JOIN JB ON JA.a = JB.b ON JA.a = JB.b", "Syntax error (missing operator) in query expression 'JA.a = JB.b ON JA.a = JB.'.")]
    // evidence/r-sql-1/b-join-nesting (#36): unparenthesized INNER JOIN omits final char 'd'.
    [InlineData("SELECT L.id, R.rid, RX.rid FROM L INNER JOIN R ON L.id = R.lid INNER JOIN RX ON R.lid = RX.lid", "Syntax error (missing operator) in query expression 'L.id = R.lid INNER JOIN RX ON R.lid = RX.li'.")]
    // evidence/r-sql-13b/join-nesting-four-tables (#25, #95): unparenthesized LEFT JOIN omits final char.
    [InlineData("SELECT JA.a, JB.h, JC.k FROM JA LEFT JOIN JB ON JA.a = JB.b LEFT JOIN JC ON JB.b = JC.c", "Syntax error (missing operator) in query expression 'JA.a = JB.b LEFT JOIN JC ON JB.b = JC.'.")]
    // evidence/r-sql-13b/pivot-in-list-forms (#35, #185): no double "in expression.", closing ')' trimmed on #35.
    [InlineData("TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN (UCase('a'), 'b')", "Missing ), ], or Item in query expression 'p IN (UCase('a')'.")]
    [InlineData("TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('a' 'b')", "Syntax error (missing operator) in query expression 'p IN ('a' 'b')'.")]
    // evidence/r-sql-13b/sub-exists-vs-in-null (#125): unparenthesized EXISTS SELECT.
    [InlineData("SELECT a FROM JA WHERE EXISTS SELECT * FROM CX", "Syntax error in query expression 'EXISTS SELECT * FROM CX'.")]
    public void Cluster2_JoinPivotExists_Exact3075Descriptions(string sql, string expectedMessage)
    {
        using SelectSyntax? parsed = SqlParser.Parse(sql, out SqlFailure? failure);
        Assert.Null(parsed);
        Assert.NotNull(failure);
        Assert.Equal(3075, failure!.Number);
        Assert.Equal(expectedMessage, failure.Message);
        Assert.True(failure.ExcerptExact);
    }

    [Fact]
    public void Cluster2_AndChainLimits_AndDuplicateParameter3060_AndJoinTableLimits()
    {
        var sql1 = new SqlFixture(Sql1AccdbMainSha);

        // evidence/r-sql-1/b-limit-and-nesting (#6: 50 ANDs open; #16/#26: 98/99 ANDs -> 3072 "Expression too complex";
        // #36/#46/#56/#66: 100/101/200/1000 ANDs -> 3360 "Query is too complex."). 97 ANDs stays NotModelled.AndChain.
        static string AndChain(int ands) =>
            "SELECT id FROM L WHERE " + string.Join(" AND ", Enumerable.Range(1, ands + 1).Select(i => $"id <> -{i}"));

        using (SelectSyntax? ok96 = SqlParser.Parse(AndChain(96), out SqlFailure? f96))
        {
            Assert.NotNull(ok96);
            Assert.Null(f96);
        }
        using (SelectSyntax? nm97 = SqlParser.Parse(AndChain(97), out SqlFailure? f97))
        {
            Assert.Null(nm97);
            Assert.Equal("NotModelled.AndChain", f97?.NotModelled);
        }
        foreach (int n in new[] { 98, 99 })
        {
            using SelectSyntax? bad = SqlParser.Parse(AndChain(n), out SqlFailure? fn);
            Assert.Null(bad);
            Assert.Equal(3072, fn?.Number);
            Assert.Equal("Expression too complex", fn?.Message);
        }
        foreach (int n in new[] { 100, 101, 200 })
        {
            using SelectSyntax? bad = SqlParser.Parse(AndChain(n), out SqlFailure? fn);
            Assert.Null(bad);
            Assert.Equal(3360, fn?.Number);
            Assert.Equal("Query is too complex.", fn?.Message);
        }

        // evidence/r-sql-1/b-parameters (#51): opening a query declaring one parameter with two types fails 3060.
        using (BoundSelect dupParam = Prepare(sql1, "PARAMETERS a Long, a Text ( 255 ); SELECT id FROM L WHERE id = a;"))
        {
            Assert.Equal(3060, dupParam.ParametersFailure?.Number);
            using SelectCursor? cur = SelectCursor.Open(dupParam, sql1, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled);
            Assert.Equal(3060, openFail.Number);
            Assert.Equal("Wrong data type for parameter 'a'.", openFail.Message);
        }

        // evidence/r-fix-expr-sql/join-limit-comma-tables (#7: 32 open; #18/#29/#40: 33/34/50 -> 3360 "Query is too complex.").
        var fixExpr = new SqlFixture(FixExprSha);
        static string CommaTables(int n) =>
            "SELECT t1.ID FROM " + string.Join(", ", Enumerable.Range(1, n).Select(i => $"One AS t{i}"));

        using (BoundSelect? ok32 = BoundSelect.Prepare(CommaTables(32), fixExpr, out SqlFailure? f32))
        {
            Assert.NotNull(ok32);
            Assert.Null(f32);
        }
        foreach (int n in new[] { 33, 34, 50 })
        {
            using BoundSelect? bad = BoundSelect.Prepare(CommaTables(n), fixExpr, out SqlFailure? fn);
            Assert.Null(bad);
            Assert.Equal(3360, fn?.Number);
            Assert.Equal("Query is too complex.", fn?.Message);
        }

        // evidence/r-fix-expr-sql/join-limit-nest-32 (#7): 32 nested INNER JOIN tables -> 3072 "Invalid argument to function."
        string nest32 = "SELECT t1.ID FROM " + new string('(', 30) + "One AS t1 INNER JOIN One AS t2 ON t1.ID = t2.ID";
        for (int i = 3; i <= 32; i++)
        {
            nest32 += $") INNER JOIN One AS t{i} ON t1.ID = t{i}.ID";
        }
        using (BoundSelect? badNest = BoundSelect.Prepare(nest32, fixExpr, out SqlFailure? fnNest))
        {
            Assert.Null(badNest);
            Assert.Equal(3072, fnNest?.Number);
            Assert.Equal("Invalid argument to function.", fnNest?.Message);
        }
    }

    [Fact]
    public void Cluster2_DeleteWhereScalarSubqueryMultiRow_Fails3354()
    {
        // evidence/r-fix-expr-sql/delete-forms-reseeded (#720): DELETE FROM Dm WHERE ID = (SELECT ID FROM Dm) -> 3354.
        using var db = new WritableSqlFixture(FixExprSha);
        ActionOutcome outcome = ActionExecutor.Execute("DELETE FROM Dm WHERE ID = (SELECT ID FROM Dm)", db, options: 128);
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled);
        Assert.Equal(3354, outcome.Failure.Number);
        Assert.Equal(SqlMessages.SubqueryMultipleRows, outcome.Failure.Message);
        Assert.Equal(0, outcome.RecordsAffected);
    }

    // ---- Cluster 3: Clean high-yield CalcDb.Sql closures ------------------------------------------------------------

    [Theory]
    [InlineData(Sql1AccdbMainSha)]
    [InlineData(Sql1MdbMainSha)]
    public void Cluster3_WithOwnerAccessOption_SelectQueryDefAndInsertSelect_AccdbAndMdb(string fixtureSha)
    {
        // evidence/r-q-expr-sql/act-owneraccess-routes (#13..#63 ACCDB, #153..#203 MDB):
        // plain SELECT ... WITH OWNERACCESS OPTION opens, compiles via QueryDefinitionCompiler, and runs in INSERT...SELECT.
        using var db = new WritableSqlFixture(fixtureSha);
        var rows = db.ReadSelect("SELECT id, name FROM L WITH OWNERACCESS OPTION");
        Assert.Equal(3, rows.Count);
        Assert.Equal("1", rows[0][0].Integer);
        Assert.Equal("a", rows[0][1].Text);

        QueryDefinitionCompilation qdef = QueryDefinitionCompiler.Compile("SELECT id, name FROM L WITH OWNERACCESS OPTION;");
        Assert.True(qdef.Succeeded, qdef.Failure?.ToString());

        Assert.True(ActionExecutor.Execute("CREATE TABLE OwCopy (ID LONG, NM TEXT(20))", db, options: 128).Succeeded);
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO OwCopy (ID, NM) SELECT id, name FROM L WITH OWNERACCESS OPTION", db, options: 128);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(3, ins.RecordsAffected);
        Assert.Equal(3, db.ReadSelect("SELECT ID, NM FROM OwCopy ORDER BY ID").Count);
        // Unprobed WITH OWNERACCESS OPTION clauses (e.g., WHERE) stay refused at open.
        AssertOpenNotModelled(db, "SELECT id, name FROM L WHERE id = 1 WITH OWNERACCESS OPTION", "NotModelled.WithOwnerAccessOption");
    }

    [Fact]
    public void Cluster3_SubqueryNestingDepth_32And49Open_50Fails3360()
    {
        // evidence/r-sql-13b/sub-nesting-depth (#5..#55: 16, 32, 49 nested subqueries open; #65..#115: 50+ fail 3360).
        var db = new SqlFixture(Sql13bMainSha);
        static string NestedScalar(int depth)
        {
            string s = "SELECT x FROM ONE";
            for (int i = 0; i < depth; i++)
            {
                s = $"SELECT ({s}) AS v FROM ONE";
            }
            return s;
        }
        static string NestedIn(int depth)
        {
            string s = "SELECT x FROM ONE";
            for (int i = 0; i < depth; i++)
            {
                s = $"SELECT x FROM ONE WHERE x IN ({s})";
            }
            return s;
        }

        foreach (string sql in new[] { NestedScalar(32), NestedIn(32), NestedScalar(49), NestedIn(49) })
        {
            using BoundSelect plan = Prepare(db, sql);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(1, (int)v.Int64);
        }

        foreach (string sql in new[] { NestedScalar(50), NestedIn(50) })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
            Assert.Null(plan);
            Assert.Equal(3360, fail?.Number);
            Assert.Equal("Query is too complex.", fail?.Message);
        }
    }

    [Fact]
    public void Cluster3_UnionDistinctAdmittedSpelling_CrosstabDerivedSum_AndDerivedDoubleAvg()
    {
        var db13b = new SqlFixture(Sql13bMainSha);

        // evidence/r-sql-13b/union-dedup-cross-type (#85: 'a' UNION 'A' -> 'a'; #95: 'a' UNION 'a ' -> 'a').
        foreach (string sql in new[]
        {
            "SELECT 'a' AS v FROM ONE UNION SELECT 'A' FROM ONE",
            "SELECT 'a' AS v FROM ONE UNION SELECT 'a ' FROM ONE",
        })
        {
            using BoundSelect plan = Prepare(db13b, sql);
            Assert.Equal(10, plan.Columns[0].FieldType);
            Assert.Equal(255, plan.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(plan, db13b, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal("a", Bstrs.Chars(v.Pointer).ToString());
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // evidence/r-sql-13b/pivot-clause-forms (#155): TRANSFORM Sum(amt) over a derived table.
        using (BoundSelect plan = Prepare(db13b, "TRANSFORM Sum(amt) AS s SELECT g FROM (SELECT * FROM PV WHERE id < 6) AS d GROUP BY g PIVOT p"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db13b, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(["g", "a", "b", "c"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant g0, out _));
            Assert.Equal("g1", Bstrs.Chars(g0.Pointer).ToString());
            Assert.True(cur.Read(1, out NativeVariant a0, out _));
            Assert.Equal(10.0, a0.Double);
            Assert.True(cur.Read(2, out NativeVariant b0, out _));
            Assert.Equal(20.0, b0.Double);
            Assert.True(cur.Read(3, out NativeVariant c0, out _));
            Assert.Equal((ushort)VarType.Null, c0.Vt);
        }

        // evidence/r-fix-expr-sql/fold-double-routes-materialized (#331): SELECT Sum(d), Avg(d) FROM (SELECT d FROM FO ORDER BY d DESC).
        var fixPar = new SqlFixture(FixParSha);
        using (BoundSelect plan = Prepare(fixPar, "SELECT Sum(d) AS s, Avg(d) AS a FROM (SELECT d FROM FO ORDER BY d DESC)"))
        using (SelectCursor? cur = SelectCursor.Open(plan, fixPar, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(7, plan.Columns[1].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant sv, out _));
            Assert.True(cur.Read(1, out NativeVariant av, out _));
            Assert.Equal(0.0, sv.Double);
            Assert.Equal(0.0, av.Double);
        }
    }

    [Fact]
    public void Cluster3_DecimalSumExpr_MixedPivotHeadings_AndDecimalCurrencyBigIntUnions()
    {
        // evidence/r-par-1/fold-decimal-avg-var-forms (#175/#255: FD scale 4 Sum(x * 1) -> Type 20 Decimal).
        var parFold2 = new SqlFixture(Par1Fold2Sha);
        using (BoundSelect plan = Prepare(parFold2, "SELECT Sum(x * 1) AS s FROM FD WHERE g = 4"))
        using (SelectCursor? cur = SelectCursor.Open(plan, parFold2, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Equal(20, plan.Columns[0].FieldType);
            Assert.Equal(16, plan.Columns[0].Size);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.Decimal, v.Vt);
            Assert.Equal(0.6000m, OwnedVariant.ReadDecimal(v).ToDecimal());
        }

        // evidence/r-fix-expr-sql/fold-decimal-avg-var-forms (#43/#133/#223 FD0 scale 0 -> Decimal 20 / 3761;
        // #331/#421/#511 FD20 scale 20 -> Double 7).
        var fixPar = new SqlFixture(FixParSha);
        using (BoundSelect plan = Prepare(fixPar, "SELECT Sum(x * 1) AS s FROM FD0 WHERE g = 1"))
        using (SelectCursor? cur = SelectCursor.Open(plan, fixPar, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Equal(20, plan.Columns[0].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal(1m, OwnedVariant.ReadDecimal(v).ToDecimal());
        }
        using (BoundSelect plan = Prepare(fixPar, "SELECT Sum(x * 1) AS s FROM FD0 WHERE g = 2"))
        {
            using SelectCursor? cur = SelectCursor.Open(plan, fixPar, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.Equal(3761, openFail?.Number);
        }
        using (BoundSelect plan = Prepare(fixPar, "SELECT Sum(x * 1) AS s FROM FD20 WHERE g = 2"))
        using (SelectCursor? cur = SelectCursor.Open(plan, fixPar, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(8, plan.Columns[0].Size);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal(0.6, v.Double);
        }

        // evidence/r-fix-expr-sql/pivot-headings-clean (#61): mixed numeric + text dynamic PIVOT headings merge & sort by text.
        using (var fixExpr = new WritableSqlFixture(FixExprSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE S (ID LONG CONSTRAINT PK_S PRIMARY KEY, Grp TEXT(10), Piv TEXT(10), Amt LONG, PN LONG)", fixExpr, options: 128).Succeeded);
            foreach (string ins in new[]
            {
                "INSERT INTO S VALUES (1, 'g1', 'a', 1, 1)",
                "INSERT INTO S VALUES (2, 'g1', 'b', 2, 2)",
                "INSERT INTO S VALUES (3, 'g2', 'a', 3, 1)",
                "INSERT INTO S VALUES (4, 'g2', 'A', 4, 3)",
                "INSERT INTO S VALUES (5, 'g2', Null, 5, 2)",
                "INSERT INTO S VALUES (6, 'g3', 'c', Null, 3)",
                "INSERT INTO S VALUES (7, 'g1', 'b', Null, 2)",
                "INSERT INTO S VALUES (8, 'g4', Null, Null, Null)",
            })
            {
                Assert.True(ActionExecutor.Execute(ins, fixExpr, options: 128).Succeeded, ins);
            }
            using BoundSelect plan = Prepare(fixExpr, "TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE PN Is Not Null GROUP BY Grp PIVOT IIf(ID Mod 2 = 0, PN, CStr(PN))");
            using SelectCursor? cur = SelectCursor.Open(plan, fixExpr, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["Grp", "1", "2", "3"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext()); // g2
            Assert.True(cur.Read(0, out NativeVariant g2, out _));
            Assert.Equal("g2", Bstrs.Chars(g2.Pointer).ToString());
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.True(cur.Read(2, out NativeVariant v2, out _));
            Assert.True(cur.Read(3, out NativeVariant v3, out _));
            Assert.Equal(3.0, v1.Double);
            Assert.Equal(5.0, v2.Double);
            Assert.Equal(4.0, v3.Double);
        }

        // evidence/r-fix-expr-sql/union-types-decimal (#7, #25, #43, #61) & eq-decimal-bigint-groups (#29, #76, #94, #112, #130).
        var fixSql1 = new SqlFixture(FixSql1Sha);

        // Currency = Decimal INNER JOIN binds cleanly (#29).
        using (BoundSelect joinPlan = Prepare(fixSql1, "SELECT a.id, b.id FROM N AS a INNER JOIN ND AS b ON a.c = b.x ORDER BY a.id, b.id"))
        using (SelectCursor? joinCur = SelectCursor.Open(joinPlan, fixSql1, ResultKind.Snapshot, out SqlFailure? joinFail))
        {
            Assert.Null(joinFail);
            Assert.NotNull(joinCur);
            Assert.Equal(MoveOutcome.Moved, joinCur!.MoveFirst());
        }

        // Currency first + Decimal -> Type 5 Size 8 VT_CY (#7, #43).
        using (BoundSelect cyFirst = Prepare(fixSql1, "SELECT c AS v FROM N UNION SELECT x FROM ND"))
        using (SelectCursor? cur = SelectCursor.Open(cyFirst, fixSql1, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(5, cyFirst.Columns[0].FieldType);
            Assert.Equal(8, cyFirst.Columns[0].Size);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v0, out _));
            Assert.Equal((ushort)VarType.Null, v0.Vt);
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.True(cur.Read(0, out NativeVariant v1, out _));
            Assert.Equal((ushort)VarType.Currency, v1.Vt);
            Assert.Equal(0L, v1.Int64);
        }

        // Decimal(18,4) first + Currency: distinct UNION keeps scale 4 (#25), top-level UNION ALL rescales to scale 10 (#61).
        using (BoundSelect decDistinct = Prepare(fixSql1, "SELECT x AS v FROM ND UNION SELECT c FROM N"))
        using (SelectCursor? cur = SelectCursor.Open(decDistinct, fixSql1, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(20, decDistinct.Columns[0].FieldType);
            Assert.Equal(16, decDistinct.Columns[0].Size);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.True(cur.Read(0, out NativeVariant v1, out _));
            Assert.Equal((byte)4, OwnedVariant.ReadDecimal(v1).Scale);
        }
        using (BoundSelect decAll = Prepare(fixSql1, "SELECT x AS v FROM ND UNION ALL SELECT c FROM N"))
        using (SelectCursor? cur = SelectCursor.Open(decAll, fixSql1, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(20, decAll.Columns[0].FieldType);
            Assert.Equal(16, decAll.Columns[0].Size);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v0, out _));
            DecimalValue dv0 = OwnedVariant.ReadDecimal(v0);
            Assert.Equal((byte)10, dv0.Scale);
            Assert.Equal(1.0000000000m, dv0.ToDecimal());
        }

        // BigInt UNION ALL Double in either order -> Type 7 Size 8 (#112, #130); distinct UNION stays refused.
        foreach (string sql in new[]
        {
            "SELECT v, Count(*) AS n FROM (SELECT v FROM NB UNION ALL SELECT d FROM N) GROUP BY v",
            "SELECT v, Count(*) AS n FROM (SELECT d AS v FROM N UNION ALL SELECT v FROM NB) GROUP BY v",
        })
        {
            using BoundSelect plan = Prepare(fixSql1, sql);
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(8, plan.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(plan, fixSql1, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        }
        // evidence/r-q126-order-agg-union/union-types-core-accdb (u64): BigInt UNION Double widens to Double (7, Size 8).
        using (BoundSelect biDblDistinct = Prepare(fixSql1, "SELECT v FROM NB UNION SELECT d FROM N"))
        {
            Assert.Equal(7, biDblDistinct.Columns[0].FieldType);
            Assert.Equal(8, biDblDistinct.Columns[0].Size);
        }
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.True(plan is not null, $"{sql}: {failure}");
        Assert.Null(failure);
        return plan!;
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.Null(plan);
        Assert.NotNull(failure);
        Assert.Equal(expected, failure!.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? failure);
        Assert.Null(cur);
        Assert.NotNull(failure);
        Assert.Equal(expected, failure!.NotModelled);
    }
}
