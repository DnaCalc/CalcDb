using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 82 ACE 16 parity regression tests for <c>CalcDb.Sql</c> (<c>W-06</c>, <c>R-EXPR-1</c>, <c>R-SQL-1</c>):
/// <list type="bullet">
///   <item>All 33 calls of <c>evidence/r-def-expr-sql/crosstab-syntax-errors</c> (<c>d13571b02d.a1</c>),
///     including call 21 (<c>SELECT G FROM Dm GROUP BY G PIVOT S</c> -&gt; 3131 <c>"Syntax error in FROM clause."</c>).</item>
///   <item>End-to-end SQL replay of <c>evidence/r-def-expr-sql/str-stored-length-and-codes</c> (<c>6517ad2737.a1</c>)
///     call 14 (<c>SELECT ID, Asc(T) AS v FROM Tx WHERE Len(T) &gt; 0 ORDER BY ID</c>).</item>
///   <item>End-to-end SQL replay of Wave 82 <c>r-expr-1b</c> and <c>r-expr-1/a-optional-arguments</c> calls.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave82SqlAceParityTests
{
    private const string DefSqlAccdb = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";
    private const string Expr1bMainAccdb = "6f70f90da3388c4a27c3c518ba774019a9419ae45c5e5a060bdae5ccc039c337";
    private const string Expr1MainAccdb = "04a50670cf8352110bd1d9ed48ff1033bfb94340e524c5dcc16b01c6a5475a54";

    [Theory]
    // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1): all failing queries (calls 14, 21, 28, 35, 42, 49, 56, 84, 126, 140, 154, 168, 175).
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G", 3143, "Syntax error in TRANSFORM statement.")]
    [InlineData("SELECT G FROM Dm GROUP BY G PIVOT S", 3131, "Syntax error in FROM clause.")]
    [InlineData("TRANSFORM N SELECT G FROM Dm GROUP BY G PIVOT S", 3122, "Your query does not include the specified expression 'N' as part of an aggregate function.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm PIVOT S", 3143, "Syntax error in TRANSFORM statement.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S, N", 3075, "Syntax error (comma) in query expression 'S, N'.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S PIVOT N", 3075, "Syntax error (missing operator) in query expression 'S PIVOT N'.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S IN ()", 3143, "Syntax error in TRANSFORM statement.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S IN ('x') IN ('y')", 3143, "Syntax error in TRANSFORM statement.")]
    [InlineData("TRANSFORM Count(*) SELECT TOP 2 G FROM Dm GROUP BY G PIVOT S", 3318, "Values specified in a TOP clause are not allowed in delete queries or reports.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G HAVING Count(*) > 1 PIVOT S", 3143, "Syntax error in TRANSFORM statement.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S ORDER BY G", 3075, "Syntax error (missing operator) in query expression 'S ORDER BY G'.")]
    [InlineData("SELECT * FROM (TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S)", 3131, "Syntax error in FROM clause.")]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S UNION SELECT G, 0 FROM Dm", 3075, "Syntax error (missing operator) in query expression 'S UNION SELECT G, 0 FROM Dm'.")]
    public void Crosstab_syntax_errors_all_failing_calls_match_ace_record(string sql, int expectedError, string expectedMessage)
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedError, fail.Number);
        Assert.Equal(expectedMessage, fail.Message);
    }

    [Theory]
    // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1): all succeeding crosstab queries (calls 7, 63, 70, 77, 91, 98, 105, 112, 119, 133, 147, 161, 182, 189, 196, 203, 210, 217, 224, 231).
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S IN (Null)", new[] { "G", "<>" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S IN ('x', Null)", new[] { "G", "x", "<>" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S IN ('x', 1)", new[] { "G", "x", "1" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G, S FROM Dm GROUP BY G, S PIVOT S", new[] { "G", "S", "<>", "pad", "q'r", "x", "y", "z" }, 8)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT G", new[] { "G", "<>", "a", "b", "c" }, 4)]
    [InlineData("TRANSFORM Sum(N) * 2 SELECT G FROM Dm GROUP BY G PIVOT S", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Sum(N) / Count(*) SELECT G FROM Dm GROUP BY G PIVOT S", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) AS c SELECT G FROM Dm GROUP BY G PIVOT S", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT DISTINCT G FROM Dm GROUP BY G PIVOT S", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm WHERE N > 10 GROUP BY G ORDER BY G DESC PIVOT S", new[] { "G", "<>", "pad", "q'r", "y", "z" }, 4)]
    [InlineData("(TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S)", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S WITH OWNERACCESS OPTION", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G AS [S] FROM Dm GROUP BY G PIVOT S", new[] { "S", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT ''", new[] { "G", "<>" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT Null", new[] { "G", "<>" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT 1", new[] { "G", "1" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT 'a'", new[] { "G", "a" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G FROM Dm GROUP BY G PIVOT S & ''", new[] { "G", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    [InlineData("TRANSFORM Count(*) SELECT G, Count(*) AS n FROM Dm GROUP BY G PIVOT S", new[] { "G", "n", "<>", "pad", "q'r", "x", "y", "z" }, 4)]
    public void Crosstab_syntax_errors_all_valid_calls_match_ace_columns_and_row_counts(string sql, string[] expectedCols, int expectedRows)
    {
        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(rs);

        Assert.Equal(expectedCols, rs!.Columns.Select(c => c.Name).ToArray());
        int rows = 0;
        while (!rs.Eof)
        {
            for (int c = 0; c < rs.Columns.Count; c++)
            {
                Assert.True(rs.Read(c, out _, out SqlFailure? rf), $"row {rows} col {c}: {rf}");
            }
            rows++;
            rs.MoveNext();
        }
        Assert.Equal(expectedRows, rows);
    }

    [Fact]
    public void Str_stored_length_and_codes_call_14_Asc_T_matches_all_34_rows()
    {
        // evidence/r-def-expr-sql/str-stored-length-and-codes (6517ad2737.a1 call 14: 15[0..33].1[0..1].2).
        (int Id, short Asc)[] expected =
        [
            (1, 97), (2, 97), (3, 0), (6, 63), (7, 63), (8, 63), (9, 98), (10, 63),
            (11, 97), (12, 97), (13, 65), (14, 223), (15, 115), (16, 101), (17, 233), (18, 160),
            (19, 32), (20, 63), (21, 173), (22, 65), (23, 97), (26, 197), (27, 197), (28, 73),
            (29, 105), (30, 73), (31, 105), (32, 63), (33, 63), (34, 63), (35, 97), (36, 0),
            (37, 97), (38, 65),
        ];

        var db = new SqlFixture(DefSqlAccdb);
        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Asc(T) AS v FROM Tx WHERE Len(T) > 0 ORDER BY ID",
            db,
            out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? rs = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);

        var actual = new List<(int Id, short Asc)>();
        while (!rs!.Eof)
        {
            Assert.True(rs.Read(0, out NativeVariant idVal, out SqlFailure? f0), f0?.ToString());
            Assert.True(rs.Read(1, out NativeVariant ascVal, out SqlFailure? f1), f1?.ToString());
            Assert.Equal((ushort)VarType.I4, idVal.Vt);
            Assert.Equal((ushort)VarType.I2, ascVal.Vt);
            actual.Add(((int)idVal.Int64, (short)ascVal.Int64));
            rs.MoveNext();
        }
        Assert.Equal(expected, actual.ToArray());
    }

    [Fact]
    public void Optional_arguments_and_expr_1b_wave82_queries_succeed_end_to_end()
    {
        // r-expr-1/a-optional-arguments call 45: SELECT Mid('abcd', Null) FROM One -> 3464.
        var db1 = new SqlFixture(Expr1MainAccdb);
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Mid('abcd', Null) FROM One", db1, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db1, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(rs);
            Assert.NotNull(of);
            Assert.False(of!.IsNotModelled, of.ToString());
            Assert.Equal(3464, of.Number);
        }

        // r-expr-1b/conv-val-forms calls 31, 51, 63, 119, 131 & date-serial-edges calls 31, 39, 71, 87, 111.
        var db1b = new SqlFixture(Expr1bMainAccdb);
        foreach ((string sql, ushort expectedVt, double expectedDouble) in new[]
        {
            ("SELECT Val('+5') FROM One", (ushort)VarType.R8, 5.0),
            ("SELECT Val('&HFFFF') FROM One", (ushort)VarType.R8, -1.0),
            ("SELECT Val('&HFFFFFFFF') FROM One", (ushort)VarType.R8, -1.0),
            ("SELECT Val(#2024-03-05#) FROM One", (ushort)VarType.R8, 2024.0),
            ("SELECT DateSerial(0, 1, 1) FROM One", (ushort)VarType.Date, 36526.0),
            ("SELECT DateSerial(30, 1, 1) FROM One", (ushort)VarType.Date, 47484.0),
            ("SELECT DateSerial(-1, 1, 1) FROM One", (ushort)VarType.Date, 36161.0),
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db1b, out SqlFailure? bf);
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db1b, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.True(rs!.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal(expectedVt, v.Vt);
            Assert.Equal(expectedDouble, v.Double);
        }

        foreach ((string sql, int expectedErr) in new[]
        {
            ("SELECT Val('1E400') FROM One", 6),
            ("SELECT DateSerial(9999, 12, 32) FROM One", 5),
            ("SELECT DateSerial(100, 1, -1) FROM One", 5),
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db1b, out SqlFailure? bf);
            Assert.Null(bf);
            using SelectCursor? rs = SelectCursor.Open(plan!, db1b, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(rs);
            Assert.NotNull(of);
            Assert.False(of!.IsNotModelled, of.ToString());
            Assert.Equal(expectedErr, of.Number);
        }
    }
}
