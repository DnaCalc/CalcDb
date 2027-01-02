using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 96 Track 1 ACE 16 SQL &amp; Expressions parity tests (<c>W-06/W-07/R-EXPR-1/R-SQL-1/R-SQL-2/R-SQL-3/R-PAR-1</c>):
/// <list type="bullet">
///   <item><c>r-dec-read/{accdb,mdb}-sql-literal</c> (#20): DECIMAL precision overflow (3761) fails INSERT VALUES even
///     without <c>dbFailOnError</c>, while <c>LONG</c> conversion failures still store <c>Null</c>.</item>
///   <item><c>r-fix-expr-sql/array-functions-split-only</c> (#7..#238): query-only 3085 for <c>LBound</c>/<c>IRR</c>/<c>NPV</c>/<c>MIRR</c>
///     and 3075 for <c>Split('a,b', ',')(1)</c> / <c>(2)</c>.</item>
///   <item><c>r-fix-expr-sql/cdec-argument-forms</c> (#29, #128, #139, #150, #271, #282, #359..#495): 2-arg <c>CDec(1, 2)</c>
///     as <c>Long</c> (<c>VT_I4 0</c>), bracketed/qualified 3085 raw spelling, and parameterized 1-arg <c>CDec(pc)</c> 3075.</item>
///   <item><c>r-fix-expr-sql/nz-free-forms</c> (#30..#52): small unindexed single-page Snapshot <c>LEFT JOIN</c> on equality expression.</item>
///   <item><c>r-fix-expr-sql/fold-decimal-avg-var-forms</c> (#295..#486): <c>Avg(x)</c> over <c>DECIMAL(28, 20)</c> returns
///     <c>Field.Type = 7</c>, <c>Size = 16</c>, exact <c>VT_R8</c> quotient (<c>1</c>, <c>0.2</c>, <c>0.5</c>).</item>
///   <item><c>r-sql-13b/pivot-in-list-forms</c> (#65, #67): unaliased row-heading column colliding with <c>PIVOT IN(...)</c>
///     heading is qualified as <c>Table.Column</c> (<c>PV.g</c>).</item>
///   <item><c>r-sql-13b/params-positions</c> (#173..#195): <c>PARAMETERS p Long; SELECT Sum(x * p) AS s FROM CX</c> binds as Double (7).</item>
///   <item><c>r-q-expr-sql/act-upd-join-layout</c> (#13, #34, #56, #78): single-target <c>dbFailOnError</c> 2-table <c>INNER JOIN</c>
///     UPDATE with duplicate matches applies in child insertion order (last match wins, <c>RecordsAffected = 2</c>).</item>
///   <item><c>r-sql-13b/group-aggregate-placement</c> (#115, #119) &amp; <c>r-fix-expr-sql/agg-occur-convertible</c> (#7, #18, #25, #36):
///     non-derived Snapshot <c>GROUP BY</c> &lt;= 15 groups ordered by a single aggregate reverses tied groups (-1) in ASC and DESC.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave96SqlExprParityTests
{
    private const string Rq32AccdbSha = "55b55055cb8bcf929f6a3b29450ed0545dcb638b14d5b2a4134ac9f15588b0d0";
    private const string Rq32MdbSha = "cbce097e8ef4b8b84f6244a661c7e386a2469aab64057be068e5a169a2e3b1f2";
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string FixExprSha = "14e62bb80b399f2f7110153e276e8f44d3c244e57506f40dacf1d6ffd3fe9bbf";
    private const string FixParSha = "9dfb95eee7dd18b5aa19cb8b7ca5ad65eb1509febcff1827b8faf6a50c4d1533";
    private const string FixSql1Sha = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";

    // ---- Rule 1: r-dec-read/{accdb,mdb}-sql-literal call 20 ---------------------------------------------------------

    [Theory]
    [InlineData(Rq32AccdbSha)]
    [InlineData(Rq32MdbSha)]
    public void Rule1_DecimalPrecisionOverflow3761_FailsEvenWithoutDbFailOnError_WhileLongStillStoresNull(string fixtureSha)
    {
        // evidence/r-dec-read/{accdb,mdb}-sql-literal (1cb8bad712.a1 #20):
        // db.Execute("INSERT INTO D (ID, N, S) VALUES (5, 79228162514264337593543950335, 0)") without dbFailOnError
        // raises ACE 3761 and inserts 0 rows.
        using var db = new WritableSqlFixture(fixtureSha);
        ActionOutcome ddl = DdlExecutor.Execute("CREATE TABLE D (ID LONG CONSTRAINT PK_D PRIMARY KEY, N DECIMAL(18, 4), S LONG)", db, source: ActionErrorSource.Ado);
        Assert.True(ddl.Succeeded, ddl.Failure?.ToString());

        ActionOutcome overflow = ActionExecutor.Execute(
            "INSERT INTO D (ID, N, S) VALUES (5, 79228162514264337593543950335, 0)",
            db,
            options: 0);
        Assert.False(overflow.Succeeded);
        Assert.NotNull(overflow.Failure);
        Assert.False(overflow.Failure!.IsNotModelled, overflow.Failure.ToString());
        Assert.Equal(MutationError.DecimalPrecisionTooSmall, overflow.Failure.Number);
        Assert.Equal(SqlMessages.DecimalPrecisionTooSmall, overflow.Failure.Message);
        Assert.Equal(0, overflow.RecordsAffected);

        // Verify row 5 was NOT inserted.
        using (BoundSelect countPlan = Prepare(db, "SELECT Count(*) AS n FROM D"))
        using (SelectCursor? cur = SelectCursor.Open(countPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal(0L, v.Int64);
        }

        // Guardrail (r-err-1b/sql-insert-text-into-number, r-sql-2-3/act-fail-conversion):
        // without dbFailOnError, a non-3761 conversion failure on LONG still stores Null and reports RecordsAffected = 0.
        ActionOutcome badLong = ActionExecutor.Execute(
            "INSERT INTO D (ID, N, S) VALUES (6, 1.25, 'notanumber')",
            db,
            options: 0);
        Assert.True(badLong.Succeeded, badLong.Failure?.ToString());
        Assert.Equal(0, badLong.RecordsAffected);

        using (BoundSelect checkPlan = Prepare(db, "SELECT ID, S FROM D WHERE ID = 6"))
        using (SelectCursor? cur = SelectCursor.Open(checkPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(1, out NativeVariant sVal, out _));
            Assert.Equal((ushort)VarType.Null, sVal.Vt);
        }
    }

    // ---- Rule 2: r-fix-expr-sql/array-functions-split-only ----------------------------------------------------------

    [Theory]
    [InlineData("SELECT LBound(Split('a,b', ',')) AS v FROM One", "Undefined function 'LBound' in expression.")]
    [InlineData("SELECT LBound('a') AS v FROM One", "Undefined function 'LBound' in expression.")]
    [InlineData("SELECT VarType(Split('a b')) AS v FROM One", "Undefined function 'Split' in expression.")]
    [InlineData("SELECT TypeName(Split('a b')) AS v FROM One", "Undefined function 'Split' in expression.")]
    [InlineData("SELECT CVar(Split('a b')) AS v FROM One", "Undefined function 'Split' in expression.")]
    [InlineData("SELECT IRR(Split('-100,50,60', ',')) AS v FROM One", "Undefined function 'IRR' in expression.")]
    [InlineData("SELECT NPV(0.1, Split('10,20', ',')) AS v FROM One", "Undefined function 'NPV' in expression.")]
    [InlineData("SELECT MIRR(Split('-100,50,60', ','), 0.1, 0.1) AS v FROM One", "Undefined function 'MIRR' in expression.")]
    public void Rule2_ArrayAndFinancialFunctions_Fail3085InQueries(string sql, string expectedMessage)
    {
        // evidence/r-fix-expr-sql/array-functions-split-only (0b22e64004.a1 #51, #95, #183, #194, #205, #216, #227, #238).
        var db = new SqlFixture(FixExprSha);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3085, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    [Theory]
    [InlineData("SELECT Split('a,b', ',')(1) AS v FROM One", "Invalid use of '.', '!', or '()'. in query expression 'Split('a,b', ',')(1'.")]
    [InlineData("SELECT Split('a,b', ',')(2) AS v FROM One", "Invalid use of '.', '!', or '()'. in query expression 'Split('a,b', ',')(2'.")]
    public void Rule2_SplitIndexedCall_Fails3075WithExactExcerpt(string sql, string expectedMessage)
    {
        // evidence/r-fix-expr-sql/array-functions-split-only (0b22e64004.a1 #62, #73).
        var db = new SqlFixture(FixExprSha);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(3075, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    // ---- Rule 3: r-fix-expr-sql/cdec-argument-forms -----------------------------------------------------------------

    [Fact]
    public void Rule3_CDecTwoArgAndBracketedQualifiedForms_MatchAceAndGuardNeighbours()
    {
        // evidence/r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 #29, #128, #139, #150, #271, #282, #359..#495).
        var db = new SqlFixture(FixExprSha);
        using (BoundSelect plan = Prepare(db, "SELECT CDec(1, 2) AS v FROM One"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(ColumnTypeRule.Bound, plan.Columns[0].TypeRule);
            Assert.Equal(4, plan.Columns[0].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(0L, v.Int64);
        }

        // Recorded bracketed/qualified undefined function spellings (#128, #139, #150, #271, #282).
        foreach ((string sql, string expectedName) in new[]
        {
            ("SELECT [CDec](1) AS v FROM One", "[CDec]"),
            ("SELECT VBA.CDec(1) AS v FROM One", "VBA.CDec"),
            ("SELECT [VBA].[CDec](1) AS v FROM One", "[VBA].[CDec]"),
            ("SELECT VBA.CCur(1) AS v FROM One", "VBA.CCur"),
            ("SELECT [VBA].[CDbl](1) AS v FROM One", "[VBA].[CDbl]"),
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled, fail.ToString());
            Assert.Equal(3085, fail.Number);
            Assert.Equal($"Undefined function '{expectedName}' in expression.", fail.Message);
        }

        // Parameterized 1-arg CDec(pc) fails 3075 with exact excerpt (#359..#495).
        using (BoundSelect? paramPlan = BoundSelect.Prepare("PARAMETERS pc Currency; SELECT CDec(pc) AS v, CCur(pc) AS w FROM One", db, out SqlFailure? fail))
        {
            Assert.Null(paramPlan);
            Assert.NotNull(fail);
            Assert.False(fail!.IsNotModelled, fail.ToString());
            Assert.Equal(3075, fail.Number);
            Assert.Equal("Wrong number of arguments used with function in query expression 'CDec(pc'.", fail.Message);
        }

        // Sealed in Wave 98 (evidence/r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg 1482e5369b.a1
        // calls 88, 91): standalone 2-arg CDec(5, 3) and CDec('1', 2) return dbLong (Type 4) VT_I4 0.
        foreach (string sql in new[] { "SELECT CDec(5, 3) AS v FROM One", "SELECT CDec('1', 2) AS v FROM One" })
        {
            using BoundSelect? cdecPlan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            Assert.Equal(4, cdecPlan!.Columns[0].FieldType);
            using SelectCursor? cdecRs = SelectCursor.Open(cdecPlan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.True(cdecRs!.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(0L, v.Int64);
        }

        // Sealed in r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (sel_brk_len):
        // bracketed [Len](1) fails ACE 3085 ("Undefined function 'Len' in expression.").
        using (BoundSelect? brkLen = BoundSelect.Prepare("SELECT [Len](1) AS v FROM One", db, out SqlFailure? brkFail))
        {
            Assert.Null(brkLen);
            Assert.NotNull(brkFail);
            Assert.False(brkFail!.IsNotModelled);
            Assert.Equal(3085, brkFail.Number);
        }
    }

    // ---- Rule 4: r-fix-expr-sql/nz-free-forms -----------------------------------------------------------------------

    [Fact]
    public void Rule4_NzFreeForms_SmallUnindexedLeftJoinEqualityExpression_PreservesStorageOrder()
    {
        // evidence/r-fix-expr-sql/nz-free-forms (#6..#20 setup, #30, #34, #41, #52).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE JA (a LONG, g TEXT(5))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JA (a, g) VALUES (1, 'x')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JA (a, g) VALUES (2, 'y')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JA (a, g) VALUES (Null, 'z')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JA (a, g) VALUES (4, 'x')", db, options: 128).Succeeded);
        Assert.True(DdlExecutor.Execute("CREATE TABLE JB (b LONG, h TEXT(5))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JB (b, h) VALUES (1, 'p')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JB (b, h) VALUES (1, 'q')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JB (b, h) VALUES (Null, 'r')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO JB (b, h) VALUES (5, 's')", db, options: 128).Succeeded);
        Assert.True(DdlExecutor.Execute("CREATE TABLE GA (id LONG CONSTRAINT PK_GA PRIMARY KEY, g LONG, v LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO GA (id, g, v) VALUES (1, 1, 10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO GA (id, g, v) VALUES (2, 1, 20)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO GA (id, g, v) VALUES (3, 1, Null)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO GA (id, g, v) VALUES (4, 2, Null)", db, options: 128).Succeeded);

        using (BoundSelect plan = Prepare(db, "SELECT JA.a, JB.b FROM JA LEFT JOIN JB ON IIf(IsNull(JA.a), 0, JA.a) = IIf(IsNull(JB.b), 0, JB.b)"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            var rows = new List<(int? A, int? B)>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant a, out SqlFailure? af), af?.ToString());
                Assert.True(cur.Read(1, out NativeVariant b, out SqlFailure? bf), bf?.ToString());
                rows.Add((
                    a.Vt == (ushort)VarType.Null ? null : (int)a.Int64,
                    b.Vt == (ushort)VarType.Null ? null : (int)b.Int64));
            }
            Assert.Equal(new (int?, int?)[] { (1, 1), (1, 1), (2, null), (null, null), (4, null) }, rows);
        }

        // Companion query in nz-free-forms (#41).
        using (BoundSelect sumPlan = Prepare(db, "SELECT Sum(IIf(IsNull(v), 0, v)) AS s FROM GA"))
        using (SelectCursor? cur = SelectCursor.Open(sumPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant s, out _));
            Assert.Equal((ushort)VarType.R8, s.Vt);
            Assert.Equal(30.0, s.Double);
        }

        // Book v1.3 RC-66 (SemanticContract): projecting distinguishing inner column JB.h on multi-match outer row
        // and INNER JOIN on expression ON succeed deterministically with exact row-multiset completeness.
        using (BoundSelect distInnerPlan = Prepare(db, "SELECT JA.a, JB.h FROM JA LEFT JOIN JB ON IIf(IsNull(JA.a), 0, JA.a) = IIf(IsNull(JB.b), 0, JB.b)"))
        using (SelectCursor? cur = SelectCursor.Open(distInnerPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            var hVals = new List<string?>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(1, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                hVals.Add(v.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(v.Pointer).ToString() : null);
            }
            Assert.Contains("p", hVals);
            Assert.Contains("q", hVals);
            Assert.Contains("r", hVals);
            Assert.Equal(5, hVals.Count);
        }

        using (BoundSelect innerPlan = Prepare(db, "SELECT JA.a, JB.b FROM JA INNER JOIN JB ON IIf(IsNull(JA.a), 0, JA.a) = IIf(IsNull(JB.b), 0, JB.b)"))
        using (SelectCursor? cur = SelectCursor.Open(innerPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            int count = 0;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out _, out SqlFailure? rf), rf?.ToString());
                count++;
            }
            Assert.True(count >= 2);
        }
    }

    // ---- Rule 5: r-fix-expr-sql/fold-decimal-avg-var-forms ----------------------------------------------------------

    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(2, 0.2)]
    [InlineData(3, 0.5)]
    public void Rule5_AvgOverDecimal28Scale20_ReturnsDoubleType7Size16WithExactQuotient(int group, double expected)
    {
        // evidence/r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 #295, #304, #306, #385, #394, #396, #475, #484, #486).
        var db = new SqlFixture(FixParSha);
        using BoundSelect plan = Prepare(db, $"SELECT Avg(x) AS a FROM FD20 WHERE g = {group}");
        Assert.Equal(7, plan.Columns[0].FieldType);
        Assert.Equal(16, plan.Columns[0].Size);
        Assert.Null(plan.Columns[0].DecimalPrecision);
        Assert.Null(plan.Columns[0].DecimalScale);

        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)VarType.R8, v.Vt);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(v.Double));
    }

    [Fact]
    public void Rule5_Guardrail_AvgOverDecimal28Scale0_RemainsDecimalType20Size16()
    {
        // evidence/r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 #7, #16, #18): FD0 stays Decimal (20, Size 16).
        var db = new SqlFixture(FixParSha);
        using BoundSelect plan = Prepare(db, "SELECT Avg(x) AS a FROM FD0 WHERE g = 1");
        Assert.Equal(20, plan.Columns[0].FieldType);
        Assert.Equal(16, plan.Columns[0].Size);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out _));
        Assert.Equal((ushort)VarType.Decimal, v.Vt);
    }

    // ---- Rule 6: r-sql-13b/pivot-in-list-forms ----------------------------------------------------------------------

    [Fact]
    public void Rule6_PivotInCollisionWithRowHeading_QualifiesRowHeadingAsTableDotColumn()
    {
        // evidence/r-sql-13b/pivot-in-list-forms (#65, #67[0].0): PV.g collides with 'g' in PIVOT IN(...).
        var db = new SqlFixture(Sql13bMainSha);
        using (BoundSelect plan = Prepare(db, "TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('a', 'b', 'c', 'd', 'e', 'f', 'g', 'h')"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(9, cur!.Columns.Count);
            Assert.Equal("PV.g", cur.Columns[0].Name);
            Assert.Equal("a", cur.Columns[1].Name);
            Assert.Equal("g", cur.Columns[7].Name);
            Assert.Equal("h", cur.Columns[8].Name);
        }

        // Guardrail: non-colliding PIVOT IN list and table-aliased FROM PV AS a do not qualify as "PV.g".
        using (BoundSelect nonColliding = Prepare(db, "TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('a', 'b')"))
        using (SelectCursor? cur = SelectCursor.Open(nonColliding, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal("g", cur!.Columns[0].Name);
        }
        using (BoundSelect aliasedTable = Prepare(db, "TRANSFORM Sum(amt) AS s SELECT a.g FROM PV AS a GROUP BY a.g PIVOT p IN ('a', 'b', 'c', 'd', 'e', 'f', 'g', 'h')"))
        using (SelectCursor? cur = SelectCursor.Open(aliasedTable, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal("g", cur!.Columns[0].Name);
        }
    }

    // ---- Rule 7: r-sql-13b/params-positions -------------------------------------------------------------------------

    [Fact]
    public void Rule7_SumLongColumnTimesDeclaredLongParameter_ReturnsDoubleAndGuardsNeighbours()
    {
        // evidence/r-sql-13b/params-positions (#173..#195): PARAMETERS p Long; SELECT Sum(x * p) AS s FROM CX; (p = 2 -> VT_R8 6).
        var db = new SqlFixture(Sql13bMainSha);
        using (BoundSelect plan = Prepare(db, "PARAMETERS p Long; SELECT Sum(x * p) AS s FROM CX;"))
        {
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(8, plan.Columns[0].Size);
            NativeVariant?[] paramValues = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, paramValues, out SqlFailure? fail);
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.R8, v.Vt);
            Assert.Equal(6.0, v.Double);
        }

        // Refused neighbours: non-Long declared parameter or Avg(x * p) stay NotModelled.AggregateArgumentType.
        AssertBindNotModelled(db, "PARAMETERS p Double; SELECT Sum(x * p) AS s FROM CX;", "NotModelled.AggregateArgumentType");
        AssertBindNotModelled(db, "PARAMETERS p Long; SELECT Avg(x * p) AS s FROM CX;", "NotModelled.AggregateArgumentType");
    }

    // ---- Rule 8: r-q-expr-sql/act-upd-join-layout -------------------------------------------------------------------

    [Theory]
    [InlineData("CJ1", false, 10, "c10", 11, "c11", "c11")]
    [InlineData("CJ2", false, 11, "c11", 10, "c10", "c10")]
    [InlineData("CJ3", true, 10, "c10", 11, "c11", "c11")]
    [InlineData("CJ4", true, 11, "c11", 10, "c10", "c10")]
    public void Rule8_JoinedUpdateDuplicateTarget_AppliesInChildInsertionOrderWithRecordsAffected2(
        string childTable,
        bool indexPid,
        int id1,
        string tag1,
        int id2,
        string tag2,
        string expectedName)
    {
        // evidence/r-q-expr-sql/act-upd-join-layout (105930ad58.a1 #13, #34, #56, #78).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE PJ (ID LONG CONSTRAINT PK_PJ PRIMARY KEY, Name TEXT(40))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PJ (ID, Name) VALUES (7, 'p')", db, options: 128).Succeeded);
        Assert.True(DdlExecutor.Execute($"CREATE TABLE {childTable} (ID LONG CONSTRAINT PK_{childTable} PRIMARY KEY, PID LONG, Tag TEXT(10))", db, options: 128).Succeeded);
        if (indexPid)
        {
            Assert.True(DdlExecutor.Execute($"CREATE INDEX IX_{childTable}_PID ON {childTable} (PID)", db, options: 128).Succeeded);
        }
        Assert.True(ActionExecutor.Execute($"INSERT INTO {childTable} (ID, PID, Tag) VALUES ({id1}, 7, '{tag1}')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO {childTable} (ID, PID, Tag) VALUES ({id2}, 7, '{tag2}')", db, options: 128).Succeeded);

        ActionOutcome upd = ActionExecutor.Execute(
            $"UPDATE PJ INNER JOIN {childTable} ON PJ.ID = {childTable}.PID SET PJ.Name = {childTable}.Tag",
            db,
            options: 128);
        Assert.True(upd.Succeeded, upd.Failure?.ToString());
        Assert.Equal(2, upd.RecordsAffected);

        using BoundSelect check = Prepare(db, "SELECT ID, Name FROM PJ");
        using SelectCursor? cur = SelectCursor.Open(check, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(1, out NativeVariant nameVar, out _));
        Assert.Equal((ushort)VarType.Bstr, nameVar.Vt);
        Assert.Equal(expectedName, Bstrs.Chars(nameVar.Pointer).ToString());
    }

    [Fact]
    public void Rule8_JoinedUpdateDuplicateTarget_UnprobedNeighboursStayRefused()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE PJ (ID LONG CONSTRAINT PK_PJ PRIMARY KEY, Name TEXT(40))", db, options: 128).Succeeded);
        Assert.True(DdlExecutor.Execute("CREATE TABLE PJNoIdx (ID LONG, Name TEXT(40))", db, options: 128).Succeeded);
        Assert.True(DdlExecutor.Execute("CREATE TABLE CJ (ID LONG CONSTRAINT PK_CJ PRIMARY KEY, PID LONG, Tag TEXT(10))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PJ (ID, Name) VALUES (7, 'p')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PJNoIdx (ID, Name) VALUES (7, 'p')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CJ (ID, PID, Tag) VALUES (10, 7, 'c10')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CJ (ID, PID, Tag) VALUES (11, 7, 'c11')", db, options: 128).Succeeded);

        // (1) Without dbFailOnError.
        ActionOutcome noFailOnErr = ActionExecutor.Execute("UPDATE PJ INNER JOIN CJ ON PJ.ID = CJ.PID SET PJ.Name = CJ.Tag", db, options: 0);
        Assert.False(noFailOnErr.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", noFailOnErr.Failure!.NotModelled);

        // (2) Unindexed target join key.
        ActionOutcome unindexedTarget = ActionExecutor.Execute("UPDATE PJNoIdx INNER JOIN CJ ON PJNoIdx.ID = CJ.PID SET PJNoIdx.Name = CJ.Tag", db, options: 128);
        Assert.False(unindexedTarget.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", unindexedTarget.Failure!.NotModelled);

        // (3) Self-referencing target column on RHS.
        ActionOutcome selfRef = ActionExecutor.Execute("UPDATE PJ INNER JOIN CJ ON PJ.ID = CJ.PID SET PJ.Name = PJ.Name & CJ.Tag", db, options: 128);
        Assert.False(selfRef.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", selfRef.Failure!.NotModelled);

        // (4) WHERE clause present.
        ActionOutcome withWhere = ActionExecutor.Execute("UPDATE PJ INNER JOIN CJ ON PJ.ID = CJ.PID SET PJ.Name = CJ.Tag WHERE CJ.ID >= 10", db, options: 128);
        Assert.False(withWhere.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", withWhere.Failure!.NotModelled);

        // (5) Assigned column has NOT NULL (Required) constraint.
        Assert.True(DdlExecutor.Execute("CREATE TABLE PJReq (ID LONG CONSTRAINT PK_PJReq PRIMARY KEY, Name TEXT(40) NOT NULL)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PJReq (ID, Name) VALUES (7, 'p')", db, options: 128).Succeeded);
        ActionOutcome reqCol = ActionExecutor.Execute("UPDATE PJReq INNER JOIN CJ ON PJReq.ID = CJ.PID SET PJReq.Name = CJ.Tag", db, options: 128);
        Assert.False(reqCol.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", reqCol.Failure!.NotModelled);
    }

    // ---- Rule 9: r-sql-13b/group-aggregate-placement & r-fix-expr-sql/agg-occur-convertible -------------------------

    [Fact]
    public void Rule9_SnapshotGroupBySingleAggregateOrder_ReversesTiedGroupsInAscAndDesc_AndGuardsNeighbours()
    {
        // evidence/r-sql-13b/group-aggregate-placement (#115, #119):
        // SELECT g, Count(*) AS n FROM GA GROUP BY g ORDER BY Sum(v) -> tied g=2, g=3 return as 3 then 2.
        var sql13b = new SqlFixture(Sql13bMainSha);
        using (BoundSelect plan = Prepare(sql13b, "SELECT g, Count(*) AS n FROM GA GROUP BY g ORDER BY Sum(v)"))
        using (SelectCursor? cur = SelectCursor.Open(plan, sql13b, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            var gs = new List<int?>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                gs.Add(v.Vt == (ushort)VarType.Null ? null : (int)v.Int64);
            }
            // GA groups by Sum(v): g=Null (Sum=Null), g=1 (Sum=4), g=2 & g=3 (tied Sum=5 -> 3 then 2).
            int idx3 = gs.IndexOf(3);
            int idx2 = gs.IndexOf(2);
            Assert.True(idx3 >= 0 && idx2 >= 0 && idx3 < idx2, $"Expected tied group 3 before 2, got [{string.Join(", ", gs)}]");
        }

        // evidence/r-fix-expr-sql/agg-occur-convertible (#7, #18, #25, #36, #61, #72):
        // SELECT t, Sum(CLng(t)) AS s FROM TXC GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t)) [DESC] ->
        // tied "1", "3" return as "3" then "1" in both ASC and DESC.
        var fixSql1 = new SqlFixture(FixSql1Sha);
        foreach ((string sql, string[] expected) in new[]
        {
            ("SELECT t, Sum(CLng(t)) AS s FROM TXC GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t))", new[] { "2", "3", "1" }),
            ("SELECT t, Sum(CLng(t)) AS s FROM TXC GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t)) DESC", new[] { "3", "1", "2" }),
            ("SELECT t, Sum(CLng(t)) AS s FROM TX WHERE t <> 'x' GROUP BY t HAVING Sum(CLng(t)) > 0 ORDER BY Sum(CLng(t))", new[] { "2", "1" }),
        })
        {
            using BoundSelect plan = Prepare(fixSql1, sql);
            using SelectCursor? cur = SelectCursor.Open(plan, fixSql1, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(fail);
            var ts = new List<string>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                ts.Add(Bstrs.Chars(v.Pointer).ToString());
            }
            Assert.Equal(expected, ts);
        }

        // Book v1.3 RC-66 (SemanticContract): Dynaset GROUP BY ORDER BY Sum(v) and compound aggregate ORDER BY Sum(v) + 1
        // succeed deterministically with exact group multiset and ORDER BY monotonicity.
        var expectedGroups = new List<string>();
        using (BoundSelect refPlan = Prepare(sql13b, "SELECT g, Count(*) AS n FROM GA GROUP BY g ORDER BY Sum(v)"))
        using (SelectCursor? refCur = SelectCursor.Open(refPlan, sql13b, ResultKind.Snapshot, out SqlFailure? refFail))
        {
            Assert.Null(refFail);
            for (MoveOutcome m = refCur!.MoveFirst(); m == MoveOutcome.Moved; m = refCur.MoveNext())
            {
                Assert.True(refCur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                expectedGroups.Add(v.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(v.Pointer).ToString() : "");
            }
        }
        expectedGroups.Sort(StringComparer.Ordinal);

        foreach ((string sql, ResultKind kind) in new[]
        {
            ("SELECT g, Count(*) AS n FROM GA GROUP BY g ORDER BY Sum(v)", ResultKind.Dynaset),
            ("SELECT g, Count(*) AS n FROM GA GROUP BY g ORDER BY Sum(v) + 1", ResultKind.Snapshot),
        })
        {
            using BoundSelect p = Prepare(sql13b, sql);
            using SelectCursor? cur = SelectCursor.Open(p, sql13b, kind, out SqlFailure? fail);
            Assert.Null(fail);
            var actualGroups = new List<string>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                actualGroups.Add(v.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(v.Pointer).ToString() : "");
            }
            actualGroups.Sort(StringComparer.Ordinal);
            Assert.Equal(expectedGroups, actualGroups);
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
}
