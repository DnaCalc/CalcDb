using System.Globalization;

using CalcDb.Values;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 155 Track 1 tests for ACE 16's correlated <c>EXISTS</c> / <c>NOT EXISTS (SELECT TOP k [PERCENT] …)</c> semantics
/// (R-SQL-1 SQL-SUB-03, SQL-SUB-04, W-07):
/// <list type="bullet">
/// <item><c>evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb</c> (<c>6aafb0903c.a1</c> calls 22..90):
/// full 18-query discriminator matrix covering positive bare-column equality decorrelation (<c>TOP 1</c>, <c>TOP 2</c>,
/// inner <c>ORDER BY DESC</c>, <c>TOP 50 PERCENT</c>, inner local predicate <c>AND x.Id &gt; 2</c>, unsorted outer table
/// <c>OuterT</c>, projected non-key column <c>x.Grp</c> on <c>Ev2</c>, outer <c>ORDER BY Id DESC</c>), non-equality
/// correlated execution (<c>&gt;</c>, <c>&lt;</c>), outer-expression correlated execution (<c>x.Grp = Ev.Id * 10</c>),
/// <c>NOT EXISTS</c> correlated execution, <c>IN (SELECT TOP 1 …)</c>, and scalar <c>(SELECT TOP 1 …)</c>.</item>
/// <item><c>evidence/r-q-expr-sql/sub-corr-shapes</c> (<c>e9e8b6b82d.a1</c> calls 7, 18, 29, 40, 51, 62, 73):
/// full 7-query replay including call 51.</item>
/// <item>Negative boundary matrix verifying unrecorded neighbours stay honestly refused as
/// <c>NotModelled.CorrelatedExistsTop</c>.</item>
/// </list>
/// </summary>
public sealed class Wave155CorrelatedExistsTopTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string QExprSqlMainSha = "bd6c4e90988859170c0750bd1982c30a7ea8e484c1fbc81478c25ffcf7198f5a";

    private static WritableSqlFixture CreateQ88DiscriminatorFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        string[] setup =
        [
            "CREATE TABLE Ev (Id LONG CONSTRAINT PK_Ev PRIMARY KEY)",
            "INSERT INTO Ev (Id) VALUES (1)",
            "INSERT INTO Ev (Id) VALUES (2)",
            "INSERT INTO Ev (Id) VALUES (3)",
            "INSERT INTO Ev (Id) VALUES (4)",
            "CREATE TABLE Ev2 (Id LONG CONSTRAINT PK_Ev2 PRIMARY KEY, Grp LONG)",
            "INSERT INTO Ev2 (Id, Grp) VALUES (1, 10)",
            "INSERT INTO Ev2 (Id, Grp) VALUES (2, 10)",
            "INSERT INTO Ev2 (Id, Grp) VALUES (3, 20)",
            "INSERT INTO Ev2 (Id, Grp) VALUES (4, 20)",
            "CREATE TABLE OuterT (Id LONG)",
            "INSERT INTO OuterT (Id) VALUES (4)",
            "INSERT INTO OuterT (Id) VALUES (3)",
            "INSERT INTO OuterT (Id) VALUES (2)",
            "INSERT INTO OuterT (Id) VALUES (1)",
        ];
        foreach (string sql in setup)
        {
            ActionOutcome outcome = ActionExecutor.Execute(sql, db);
            Assert.True(outcome.Succeeded, $"{sql}: {outcome.Failure}");
        }
        return db;
    }

    [Fact]
    public void Q88_discriminator_all_18_queries_match_ace16_record()
    {
        // evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb (6aafb0903c.a1 calls 22..90).
        using WritableSqlFixture db = CreateQ88DiscriminatorFixture();

        // q01 (call 22): positive EXISTS (SELECT TOP 1 ... WHERE x.Id = Ev.Id) -> [1].
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q02 (call 26): positive EXISTS (SELECT TOP 2 ... WHERE x.Id = Ev.Id) -> [1, 2].
        Assert.Equal(["1", "2"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 2 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q03 (call 30): positive EXISTS (SELECT TOP 1 ... ORDER BY x.Id DESC) -> [4].
        Assert.Equal(["4"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY x.Id DESC)"));

        // q04 (call 34): positive EXISTS (SELECT TOP 2 ... ORDER BY x.Id DESC) -> [3, 4] (outer PK scan order).
        Assert.Equal(["3", "4"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 2 x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY x.Id DESC)"));

        // q05 (call 38): non-equality correlation x.Id > Ev.Id stays correlated per outer row -> [1, 2, 3].
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id > Ev.Id)"));

        // q06 (call 42): non-equality correlation x.Id > Ev.Id with inner ORDER BY DESC stays correlated -> [1, 2, 3].
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id > Ev.Id ORDER BY x.Id DESC)"));

        // q07 (call 46): non-equality correlation x.Id < Ev.Id stays correlated -> [2, 3, 4].
        Assert.Equal(["2", "3", "4"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id < Ev.Id)"));

        // q08 (call 50): NOT EXISTS (SELECT TOP 1 ...) stays correlated -> [].
        Assert.Empty(ExecuteRows(db, "SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q09 (call 54): NOT EXISTS (SELECT TOP 2 ...) stays correlated -> [].
        Assert.Empty(ExecuteRows(db, "SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 2 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q10 (call 58): NOT EXISTS (SELECT TOP 1 ... ORDER BY x.Id DESC) stays correlated -> [].
        Assert.Empty(ExecuteRows(db, "SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY x.Id DESC)"));

        // q11 (call 62): TOP 50 PERCENT over 4 inner rows -> 2 rows [1, 2].
        Assert.Equal(["1", "2"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 50 PERCENT x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q12 (call 66): local inner predicate AND x.Id > 2 applied before TOP 1 -> [3].
        Assert.Equal(["3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 2)"));

        // q13 (call 70): unsorted outer table OuterT (4,3,2,1) still matches inner TOP 1 of Ev -> [1].
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM OuterT WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = OuterT.Id)"));

        // q14 (call 74): expression on outer column (x.Grp = Ev.Id * 10) stays correlated -> [1, 2].
        Assert.Equal(["1", "2"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev2 AS x WHERE x.Grp = Ev.Id * 10)"));

        // q15 (call 78): subquery projects non-key column x.Grp with ties on Grp=10, no ORDER BY -> TOP 1 takes row 1 -> [1].
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Grp FROM Ev2 AS x WHERE x.Id = Ev.Id)"));

        // q16 (call 82): IN (SELECT TOP 1 ...) stays correlated -> [1, 2, 3, 4].
        Assert.Equal(["1", "2", "3", "4"], ExecuteRows(db, "SELECT Id FROM Ev WHERE Id IN (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));

        // q17 (call 86): scalar (SELECT TOP 1 ...) stays correlated -> (1,1), (2,2), (3,3), (4,4).
        Assert.Equal(["1|1", "2|2", "3|3", "4|4"], ExecuteRows(db, "SELECT Id, (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id) AS s FROM Ev"));

        // q18 (call 90): outer ORDER BY Id DESC still decorrelates inner TOP 1 first -> [1].
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id) ORDER BY Id DESC"));
    }

    [Fact]
    public void Sub_corr_shapes_all_seven_queries_match_ace16_record()
    {
        // evidence/r-q-expr-sql/sub-corr-shapes (e9e8b6b82d.a1 calls 7, 18, 29, 40, 51, 62, 73).
        var db = new SqlFixture(QExprSqlMainSha);

        Assert.Equal(["1|1", "2|2", "3|3"], ExecuteRows(db, "SELECT Id, (SELECT Count(*) FROM Ev AS e2 WHERE e2.Id <= Ev.Id) AS c FROM Ev"));
        Assert.Equal(["1|3", "2|3", "3|3"], ExecuteRows(db, "SELECT Id, (SELECT Count(*) FROM Ev WHERE Id <= Ev.Id) AS c FROM Ev"));
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev AS a WHERE EXISTS (SELECT 1 FROM Ev AS b WHERE b.Id = a.Id AND EXISTS (SELECT 1 FROM Ev AS c WHERE c.Id = a.Id))"));
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT DISTINCT x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)"));
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT x.Id FROM Ev AS x WHERE x.Id = Ev.Id GROUP BY x.Id)"));
        Assert.Equal(["1", "2", "3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT 1 / x.Denominator FROM Ev AS x WHERE x.Id = Ev.Id)"));
    }

    [Fact]
    public void Decorrelated_exists_top_supports_symmetric_equality_reordered_and_null_outer_rows()
    {
        using WritableSqlFixture db = CreateQ88DiscriminatorFixture();
        Assert.True(ActionExecutor.Execute("INSERT INTO OuterT (Id) VALUES (NULL)", db).Succeeded);

        // Symmetric equality (outer.col = inner.col) and reversed AND order (local AND corr).
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE Ev.Id = x.Id)"));
        Assert.Equal(["3"], ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id > 2 AND Ev.Id = x.Id)"));

        // NULL in outer table never matches decorrelated semi-join key.
        Assert.Equal(["1"], ExecuteRows(db, "SELECT Id FROM OuterT WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = OuterT.Id)"));

        // Non-matching local predicate yields empty top-k key set -> 0 rows.
        Assert.Empty(ExecuteRows(db, "SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 100)"));
    }

    [Fact]
    public void Unrecorded_cursor_kinds_and_order_by_ties_refuse_at_open()
    {
        using WritableSqlFixture db = CreateQ88DiscriminatorFixture();

        // Dynaset and ForwardOnly cursor kinds are unrecorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb (Snapshot only).
        using BoundSelect? plan = BoundSelect.Prepare("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 2 x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY x.Id DESC)", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        foreach (ResultKind kind in new[] { ResultKind.Dynaset, ResultKind.ForwardOnly })
        {
            using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.Equal("NotModelled.CorrelatedExistsTop", openFail!.NotModelled);
        }

        // ORDER BY ties at TOP cutoff (Ev2 has (1,10) and (2,10) tied on Grp=10) are unrecorded and refuse at open.
        using BoundSelect? tiedPlan = BoundSelect.Prepare("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev2 AS x WHERE x.Id = Ev.Id ORDER BY x.Grp)", db, out SqlFailure? tiedBindFail);
        Assert.Null(tiedBindFail);
        using SelectCursor? tiedCur = SelectCursor.Open(tiedPlan!, db, ResultKind.Snapshot, null, out SqlFailure? tiedOpenFail);
        Assert.Null(tiedCur);
        Assert.NotNull(tiedOpenFail);
        Assert.Equal("NotModelled.CorrelatedExistsTop", tiedOpenFail!.NotModelled);
    }

    [Theory]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id OR x.Id = 4)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev2 AS x WHERE x.Id = Ev.Id AND x.Grp = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id >= Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id <= Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id <> Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 2)")]
    [InlineData("SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 50 PERCENT x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE NOT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id > Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 50 PERCENT x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY x.Id DESC)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 50 PERCENT x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 2)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 1 AND x.Id < 4)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id AND x.Id > 2 ORDER BY x.Id DESC)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 50 PERCENT x.Id FROM Ev AS x WHERE x.Id > Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev2 AS x WHERE x.Grp = Ev.Id * 10 ORDER BY x.Id DESC)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id GROUP BY x.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT DISTINCT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x INNER JOIN Ev2 AS y ON x.Id = y.Id WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id + 0 = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = x.Id + Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 Ev.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id ORDER BY 1 DESC)")]
    [InlineData("SELECT Id FROM Ev WHERE Id > 0 AND EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id) OR Id = 4")]
    [InlineData("SELECT Id FROM Ev WHERE NOT (NOT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id))")]
    [InlineData("SELECT EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id) AS e FROM Ev")]
    [InlineData("SELECT Id FROM Ev GROUP BY Id HAVING EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT TOP 2 Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT DISTINCT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Ev.Id FROM Ev INNER JOIN Ev2 ON Ev.Id = Ev2.Id WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)")]
    [InlineData("SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id) UNION ALL SELECT Id FROM Ev")]
    [InlineData("SELECT Id FROM Ev AS a WHERE EXISTS (SELECT 1 FROM Ev AS b WHERE EXISTS (SELECT TOP 1 c.Id FROM Ev AS c WHERE c.Id = a.Id))")]
    [InlineData("SELECT d.Id FROM (SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)) AS d")]
    public void Unrecorded_correlated_exists_top_neighbours_stay_refused(string sql)
    {
        using WritableSqlFixture db = CreateQ88DiscriminatorFixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.Null(plan);
        Assert.NotNull(failure);
        Assert.True(failure!.IsNotModelled, failure.ToString());
        Assert.Equal("NotModelled.CorrelatedExistsTop", failure.NotModelled);
    }

    [Fact]
    public void Action_delete_and_insert_select_with_correlated_exists_top_stay_refused()
    {
        using WritableSqlFixture db = CreateQ88DiscriminatorFixture();
        foreach (string sql in new[]
        {
            "DELETE FROM OuterT WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = OuterT.Id)",
            "INSERT INTO OuterT (Id) SELECT Id FROM Ev WHERE EXISTS (SELECT TOP 1 x.Id FROM Ev AS x WHERE x.Id = Ev.Id)",
        })
        {
            ActionOutcome outcome = ActionExecutor.Execute(sql, db);
            Assert.False(outcome.Succeeded);
            Assert.NotNull(outcome.Failure);
            Assert.True(outcome.Failure!.IsNotModelled, outcome.Failure.ToString());
            Assert.Equal("NotModelled.CorrelatedExistsTop", outcome.Failure.NotModelled);
        }
    }

    private static List<string> ExecuteRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        return ReadRows(cur!);
    }

    private static List<string> ReadRows(SelectCursor cur)
    {
        var rows = new List<string>();
        while (!cur.Eof)
        {
            var cells = new string[cur.Columns.Count];
            for (int i = 0; i < cells.Length; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                cells[i] = FormatCell(v);
            }
            rows.Add(string.Join('|', cells));
            cur.MoveNext();
        }
        return rows;
    }

    private static string FormatCell(in NativeVariant v) => v.Vt switch
    {
        (ushort)VarType.Null or (ushort)VarType.Empty => "NULL",
        (ushort)VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        (ushort)VarType.I2 => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
        (ushort)VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        (ushort)VarType.R8 => v.Double.ToString("G17", CultureInfo.InvariantCulture),
        _ => $"vt{v.Vt}:{v.Int64}",
    };
}
