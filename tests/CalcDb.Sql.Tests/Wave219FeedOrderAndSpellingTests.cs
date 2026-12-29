using System.Globalization;

using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 219B (Book v1.3 <c>RC-66</c> <c>SemanticContract</c>): regression tests for lifting the five pre-v1.3
/// non-semantic order/representative refusals (<c>NotModelled.FeedOrderIndex</c>, <c>NotModelled.FeedOrderJoin</c>,
/// <c>NotModelled.FeedOrderDerived</c>, <c>NotModelled.JoinTop</c>, and <c>NotModelled.RepresentativeSpelling</c>):
/// <list type="bullet">
///   <item>Real-world Excel bug report: multi-page indexed <c>Holdings</c> (<c>Double</c> <c>RandValue</c>) filtered
///     by <c>WHERE H.Date = #27 Nov 2026#</c>, <c>GROUP BY H.ShareholderCode</c>, <c>HAVING SUM(H.RandValue) &gt;= 1000000000.0</c>,
///     <c>INNER JOIN Shareholders</c>, <c>ORDER BY H.MyRandValue DESC</c> across ACCDB &amp; Jet 4 MDB, Dynaset &amp; Snapshot.</item>
///   <item>Joined <c>GROUP BY</c> with <c>SUM(Double)</c>, <c>AVG(Double)</c>, <c>STDEV(Double)</c>, <c>FIRST</c>,
///     <c>LAST</c> over &gt; 50 joined rows (<c>INNER</c>, <c>LEFT</c>, <c>RIGHT</c>).</item>
///   <item>Derived table with <c>ORDER BY</c> + <c>WHERE</c> / <c>TOP</c> feeding outer <c>SUM(Double)</c>,
///     <c>FIRST</c>, <c>LAST</c>.</item>
///   <item><c>SELECT TOP 5 ... FROM A INNER JOIN B ...</c> without <c>ORDER BY</c>.</item>
///   <item><c>GROUP BY</c> / <c>DISTINCT</c> / <c>UNION</c> / <c>TRANSFORM</c> over &gt;= 20 rows and joins with
///     mixed-case, accented, and trailing-space equal strings (<c>"ABC"</c>/<c>"abc"</c>, <c>"ä"</c>/<c>"Ä"</c>,
///     <c>"foo"</c>/<c>"foo   "</c>), while preserving <c>SELECT DISTINCT</c> Memo &gt; 255 ACE 3163 and distinct
///     <c>UNION</c> Memo 255-char truncation.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave219FeedOrderAndSpellingTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    private const string UserReportSql =
        """
        SELECT     S.Name, H.MyRandValue
        FROM (SELECT       H.ShareholderCode, SUM(H.RandValue) As MyRandValue
              FROM         Holdings As H
              WHERE        H.Date = #27 Nov 2026#
              GROUP BY     H.ShareholderCode
              HAVING       SUM(H.RandValue) >= 1000000000.000000) As H
        INNER JOIN Shareholders As S
              ON H.ShareholderCode = S.Code
        ORDER BY H.MyRandValue DESC
        """;

    [Theory]
    [InlineData(EmptyAccdbSha)]
    [InlineData(EmptyMdbSha)]
    public void Holdings_real_world_indexed_double_sum_having_join_query_succeeds_across_accdb_mdb_snapshot_and_dynaset(string fixtureSha)
    {
        using var db = new WritableSqlFixture(fixtureSha);
        Exec(db, "CREATE TABLE Shareholders (Code TEXT(12) CONSTRAINT PK_Sh PRIMARY KEY, Name TEXT(60))");
        Exec(db, "CREATE TABLE Holdings (HoldingID COUNTER CONSTRAINT PK_Hold PRIMARY KEY, ShareholderCode TEXT(12), [Date] DATETIME, RandValue DOUBLE, Remarks TEXT(120))");
        Exec(db, "CREATE INDEX IX_Holdings_ShareholderCode ON Holdings (ShareholderCode)");

        Exec(db, "INSERT INTO Shareholders (Code, Name) VALUES ('SH001', 'Alpha Sovereign Fund')");
        Exec(db, "INSERT INTO Shareholders (Code, Name) VALUES ('SH002', 'Beta Pension Trust')");
        Exec(db, "INSERT INTO Shareholders (Code, Name) VALUES ('SH003', 'Gamma Retail Holdings')");
        Exec(db, "INSERT INTO Shareholders (Code, Name) VALUES ('SH004', 'Delta Infrastructure Partners')");

        // Insert enough wide rows (> 1 data page) so Holdings spans multiple pages on both ACCDB (4 KB) and MDB (4 KB).
        string pad = new('x', 80);
        for (int i = 0; i < 40; i++)
        {
            // SH001: 40 x 40,000,000 = 1,600,000,000 on 27 Nov 2026 (qualifies, #2)
            Exec(db, $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH001', #27 Nov 2026#, 40000000.0, '{pad}')");
            // SH002: 40 x 62,500,000 = 2,500,000,000 on 27 Nov 2026 (qualifies, #1)
            Exec(db, $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH002', #27 Nov 2026#, 62500000.0, '{pad}')");
            // SH003: 40 x 10,000,000 = 400,000,000 on 27 Nov 2026 (filtered out by HAVING)
            Exec(db, $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH003', #27 Nov 2026#, 10000000.0, '{pad}')");
            // SH004: 40 x 25,000,000 = 1,000,000,000 on 27 Nov 2026 (exact boundary, qualifies, #3)
            Exec(db, $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH004', #27 Nov 2026#, 25000000.0, '{pad}')");
            // Other date rows that MUST be excluded by WHERE H.Date = #27 Nov 2026#
            Exec(db, $"INSERT INTO Holdings (ShareholderCode, [Date], RandValue, Remarks) VALUES ('SH003', #26 Nov 2026#, 500000000.0, '{pad}')");
        }

        // Confirm Holdings genuinely spans > 1 data page (the exact multi-page trigger for the old NotModelled.FeedOrderIndex).
        TableDefinition holdingsDef = db.Table("Holdings")!;
        using (RowReader? reader = db.OpenRows(holdingsDef, out string? rowFail))
        {
            Assert.Null(rowFail);
            Assert.NotNull(reader);
            Assert.True(reader!.Scan.Navigator.PageCount > 1, $"Expected multi-page Holdings table, got {reader.Scan.Navigator.PageCount} page(s).");
        }

        (string Name, double Value)[] expected =
        [
            ("Beta Pension Trust", 2_500_000_000.0),
            ("Alpha Sovereign Fund", 1_600_000_000.0),
            ("Delta Infrastructure Partners", 1_000_000_000.0),
        ];

        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            List<object?[]> rows = ReadRows(db, UserReportSql, kind);
            Assert.Equal(expected.Length, rows.Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].Name, rows[i][0]);
                Assert.Equal(expected[i].Value, Convert.ToDouble(rows[i][1], CultureInfo.InvariantCulture));
            }
        }
    }

    [Fact]
    public void Joined_group_by_floating_and_first_last_aggregates_over_more_than_50_rows_succeed_across_inner_left_right()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Exec(db, "CREATE TABLE Dept (DeptId LONG CONSTRAINT PK_D PRIMARY KEY, DeptName TEXT(20))");
        Exec(db, "CREATE TABLE Metric (Mid LONG CONSTRAINT PK_M PRIMARY KEY, DeptId LONG, Amount DOUBLE)");

        Exec(db, "INSERT INTO Dept VALUES (1, 'Alpha')");
        Exec(db, "INSERT INTO Dept VALUES (2, 'Beta')");
        Exec(db, "INSERT INTO Dept VALUES (3, 'EmptyDept')");

        // 30 rows for Dept 1 (Amount = 1..30), 30 rows for Dept 2 (Amount = 101..130), 2 orphan rows for Dept 99 (Amount = 500, 600).
        for (int i = 1; i <= 30; i++)
        {
            Exec(db, $"INSERT INTO Metric VALUES ({i}, 1, {i}.0)");
            Exec(db, $"INSERT INTO Metric VALUES ({30 + i}, 2, {100 + i}.0)");
        }
        Exec(db, "INSERT INTO Metric VALUES (61, 99, 500.0)");
        Exec(db, "INSERT INTO Metric VALUES (62, 99, 600.0)");

        // Expected stats for 1..30: sum = 465, avg = 15.5, sample var = 77.5, stdev = sqrt(77.5).
        // Expected stats for 101..130: sum = 3465, avg = 115.5, sample var = 77.5, stdev = sqrt(77.5).
        double expectedStdDev30 = Math.Sqrt(77.5);

        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            // INNER JOIN (60 joined rows > 50)
            List<object?[]> inner = ReadRows(
                db,
                "SELECT d.DeptName, Count(*) AS C, Sum(m.Amount) AS S, Avg(m.Amount) AS A, StDev(m.Amount) AS SD, First(m.Amount) AS F, Last(m.Amount) AS L " +
                "FROM Dept AS d INNER JOIN Metric AS m ON d.DeptId = m.DeptId GROUP BY d.DeptName ORDER BY d.DeptName",
                kind);
            Assert.Equal(2, inner.Count);
            Assert.Equal("Alpha", inner[0][0]);
            Assert.Equal(30, Convert.ToInt32(inner[0][1], CultureInfo.InvariantCulture));
            Assert.Equal(465.0, Convert.ToDouble(inner[0][2], CultureInfo.InvariantCulture));
            Assert.Equal(15.5, Convert.ToDouble(inner[0][3], CultureInfo.InvariantCulture));
            Assert.Equal(expectedStdDev30, Convert.ToDouble(inner[0][4], CultureInfo.InvariantCulture), precision: 10);
            Assert.InRange(Convert.ToDouble(inner[0][5], CultureInfo.InvariantCulture), 1.0, 30.0);
            Assert.InRange(Convert.ToDouble(inner[0][6], CultureInfo.InvariantCulture), 1.0, 30.0);

            Assert.Equal("Beta", inner[1][0]);
            Assert.Equal(30, Convert.ToInt32(inner[1][1], CultureInfo.InvariantCulture));
            Assert.Equal(3465.0, Convert.ToDouble(inner[1][2], CultureInfo.InvariantCulture));
            Assert.Equal(115.5, Convert.ToDouble(inner[1][3], CultureInfo.InvariantCulture));
            Assert.Equal(expectedStdDev30, Convert.ToDouble(inner[1][4], CultureInfo.InvariantCulture), precision: 10);
            Assert.InRange(Convert.ToDouble(inner[1][5], CultureInfo.InvariantCulture), 101.0, 130.0);
            Assert.InRange(Convert.ToDouble(inner[1][6], CultureInfo.InvariantCulture), 101.0, 130.0);

            // LEFT JOIN (61 joined rows: includes EmptyDept with NULL aggregates)
            List<object?[]> left = ReadRows(
                db,
                "SELECT d.DeptName, Sum(m.Amount) AS S, Avg(m.Amount) AS A, First(m.Amount) AS F, Last(m.Amount) AS L " +
                "FROM Dept AS d LEFT JOIN Metric AS m ON d.DeptId = m.DeptId GROUP BY d.DeptName ORDER BY d.DeptName",
                kind);
            Assert.Equal(3, left.Count);
            Assert.Equal("Alpha", left[0][0]);
            Assert.Equal(465.0, Convert.ToDouble(left[0][1], CultureInfo.InvariantCulture));
            Assert.Equal("Beta", left[1][0]);
            Assert.Equal(3465.0, Convert.ToDouble(left[1][1], CultureInfo.InvariantCulture));
            Assert.Equal("EmptyDept", left[2][0]);
            Assert.Null(left[2][1]);
            Assert.Null(left[2][2]);
            Assert.Null(left[2][3]);
            Assert.Null(left[2][4]);

            // RIGHT JOIN (62 joined rows: includes NULL DeptName group for orphan Dept 99 with sum 1100.0)
            List<object?[]> right = ReadRows(
                db,
                "SELECT d.DeptName, Sum(m.Amount) AS S, Avg(m.Amount) AS A, First(m.Amount) AS F, Last(m.Amount) AS L " +
                "FROM Dept AS d RIGHT JOIN Metric AS m ON d.DeptId = m.DeptId GROUP BY d.DeptName ORDER BY d.DeptName",
                kind);
            Assert.Equal(3, right.Count);
            Assert.Null(right[0][0]);
            Assert.Equal(1100.0, Convert.ToDouble(right[0][1], CultureInfo.InvariantCulture));
            Assert.Equal(550.0, Convert.ToDouble(right[0][2], CultureInfo.InvariantCulture));
            Assert.Equal("Alpha", right[1][0]);
            Assert.Equal(465.0, Convert.ToDouble(right[1][1], CultureInfo.InvariantCulture));
            Assert.Equal("Beta", right[2][0]);
            Assert.Equal(3465.0, Convert.ToDouble(right[2][1], CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Derived_table_with_order_by_and_where_feeds_outer_sum_first_last_deterministically()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Exec(db, "CREATE TABLE Ledger (Id LONG CONSTRAINT PK_L PRIMARY KEY, Grp LONG, Val DOUBLE)");
        for (int i = 1; i <= 20; i++)
        {
            Exec(db, $"INSERT INTO Ledger VALUES ({i}, {(i % 2) + 1}, {i * 10}.0)");
        }

        // Derived with ORDER BY Id DESC + WHERE Val >= 50 feeding grouped SUM/FIRST/LAST.
        // Grp 1 (even Id: 20,18,16,14,12,10,8,6): First=200, Last=60, Sum=1040.
        // Grp 2 (odd Id: 19,17,15,13,11,9,7,5): First=190, Last=50, Sum=960.
        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            List<object?[]> rows = ReadRows(
                db,
                "SELECT sub.Grp, Sum(sub.Val) AS S, First(sub.Val) AS F, Last(sub.Val) AS L " +
                "FROM (SELECT Id, Grp, Val FROM Ledger WHERE Val >= 50.0 ORDER BY Id DESC) AS sub " +
                "GROUP BY sub.Grp ORDER BY sub.Grp",
                kind);
            Assert.Equal(2, rows.Count);
            Assert.Equal([1, 1040.0, 200.0, 60.0], rows[0]);
            Assert.Equal([2, 960.0, 190.0, 50.0], rows[1]);

            // Derived TOP 4 with ORDER BY Val DESC feeding ungrouped SUM/FIRST/LAST (200, 190, 180, 170 -> Sum=740).
            List<object?[]> topRows = ReadRows(
                db,
                "SELECT Sum(sub.Val) AS S, First(sub.Val) AS F, Last(sub.Val) AS L " +
                "FROM (SELECT TOP 4 Val FROM Ledger WHERE Grp >= 1 ORDER BY Val DESC) AS sub",
                kind);
            Assert.Single(topRows);
            Assert.Equal([740.0, 200.0, 170.0], topRows[0]);
        }
    }

    [Fact]
    public void Select_top_n_over_join_without_order_by_returns_exact_deterministic_prefix()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Exec(db, "CREATE TABLE A (Id LONG CONSTRAINT PK_A PRIMARY KEY, K LONG, Tag TEXT(10))");
        Exec(db, "CREATE TABLE B (Bid LONG CONSTRAINT PK_B PRIMARY KEY, K LONG, Score LONG)");
        for (int i = 1; i <= 15; i++)
        {
            Exec(db, $"INSERT INTO A VALUES ({i}, {i % 5}, 'A{i:00}')");
            Exec(db, $"INSERT INTO B VALUES ({100 + i}, {i % 5}, {i * 10})");
        }

        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            List<object?[]> full = ReadRows(db, "SELECT A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K", kind);
            Assert.Equal(45, full.Count);

            List<object?[]> top5 = ReadRows(db, "SELECT TOP 5 A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K", kind);
            Assert.Equal(5, top5.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(full[i][0], top5[i][0]);
                Assert.Equal(full[i][1], top5[i][1]);
            }

            // Gate 4 Finding 1 regression: derived table & UNION ALL arm with TOP over join (trackUnordered: true)
            // must clamp _runs cleanly without crashing Ambiguous(rows), including TOP 1 (clamped <= 1 removes run).
            List<object?[]> derivedTop5 = ReadRows(
                db,
                "SELECT sub.Id, sub.Bid FROM (SELECT TOP 5 A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K) AS sub",
                kind);
            Assert.Equal(5, derivedTop5.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(top5[i][0], derivedTop5[i][0]);
                Assert.Equal(top5[i][1], derivedTop5[i][1]);
            }

            List<object?[]> derivedTop1 = ReadRows(
                db,
                "SELECT sub.Id, sub.Bid FROM (SELECT TOP 1 A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K) AS sub",
                kind);
            object?[] onlyTop1 = Assert.Single(derivedTop1);
            Assert.Equal(top5[0][0], onlyTop1[0]);
            Assert.Equal(top5[0][1], onlyTop1[1]);

            List<object?[]> unionArmTop5 = ReadRows(
                db,
                "SELECT TOP 5 A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K UNION ALL SELECT TOP 5 A.Id, B.Bid FROM A INNER JOIN B ON A.K = B.K",
                kind);
            Assert.Equal(10, unionArmTop5.Count);
        }
    }

    [Fact]
    public void Group_by_distinct_union_and_transform_collapse_mixed_case_accented_trailing_space_and_preserve_memo_rules()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Exec(db, "CREATE TABLE Words (Id LONG CONSTRAINT PK_W PRIMARY KEY, K LONG, W TEXT(30), Amt LONG)");
        Exec(db, "CREATE TABLE Tags (Id LONG CONSTRAINT PK_T PRIMARY KEY, K LONG, Cat TEXT(10))");

        // 24 rows (> 15) with mixed-case ("ABC"/"abc"), accented ("ä"/"Ä"), trailing-space ("foo"/"foo   "), and distinct keys.
        (string Word, int Amt, string Cat)[] seed =
        [
            ("ABC", 10, "C1"), ("abc", 20, "C2"),
            ("\u00E4", 30, "C1"), ("\u00C4", 40, "C2"),
            ("foo", 50, "C1"), ("foo   ", 60, "C2"),
        ];
        int id = 1;
        foreach ((string word, int amt, string cat) in seed)
        {
            Exec(db, $"INSERT INTO Words VALUES ({id}, {id}, '{word}', {amt})");
            Exec(db, $"INSERT INTO Tags VALUES ({id}, {id}, '{cat}')");
            id++;
        }
        for (int i = 1; i <= 18; i++)
        {
            Exec(db, $"INSERT INTO Words VALUES ({id}, {id}, 'item{i:00}', 1)");
            Exec(db, $"INSERT INTO Tags VALUES ({id}, {id}, 'C1')");
            id++;
        }

        // 24 rows collapse into 3 + 18 = 21 groups/distinct values.
        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            List<object?[]> grouped = ReadRows(db, "SELECT W, Count(*) AS C, Sum(Amt) AS S FROM Words GROUP BY W ORDER BY W", kind);
            Assert.Equal(21, grouped.Count);
            Dictionary<string, (int Count, int Sum)> byNorm = grouped.ToDictionary(
                static r => ((string)r[0]!).TrimEnd(' ').ToLowerInvariant(),
                static r => (Convert.ToInt32(r[1], CultureInfo.InvariantCulture), Convert.ToInt32(r[2], CultureInfo.InvariantCulture)),
                StringComparer.Ordinal);
            Assert.Equal((2, 30), byNorm["abc"]);
            Assert.Equal((2, 70), byNorm["\u00E4"]);
            Assert.Equal((2, 110), byNorm["foo"]);

            // Joined >= 20-row GROUP BY and SELECT DISTINCT.
            List<object?[]> joinedGrouped = ReadRows(
                db,
                "SELECT w.W, Count(*) AS C, Sum(w.Amt) AS S FROM Words AS w INNER JOIN Tags AS t ON w.K = t.K GROUP BY w.W ORDER BY w.W",
                kind);
            Assert.Equal(21, joinedGrouped.Count);
            Dictionary<string, (int Count, int Sum)> joinedByNorm = joinedGrouped.ToDictionary(
                static r => ((string)r[0]!).TrimEnd(' ').ToLowerInvariant(),
                static r => (Convert.ToInt32(r[1], CultureInfo.InvariantCulture), Convert.ToInt32(r[2], CultureInfo.InvariantCulture)),
                StringComparer.Ordinal);
            Assert.Equal((2, 30), joinedByNorm["abc"]);
            Assert.Equal((2, 70), joinedByNorm["\u00E4"]);
            Assert.Equal((2, 110), joinedByNorm["foo"]);

            List<object?[]> joinedDistinct = ReadRows(
                db,
                "SELECT DISTINCT w.W FROM Words AS w INNER JOIN Tags AS t ON w.K = t.K ORDER BY w.W",
                kind);
            Assert.Equal(21, joinedDistinct.Count);
        }

        // Distinct UNION over >= 20 rows with differing spellings.
        List<object?[]> unionDistinct = ReadRows(db, "SELECT W FROM Words UNION SELECT W FROM Words", ResultKind.Snapshot);
        Assert.Equal(21, unionDistinct.Count);

        // TRANSFORM (crosstab) with differing spellings in GROUP BY row header.
        List<object?[]> xtab = ReadRows(
            db,
            "TRANSFORM Sum(w.Amt) SELECT w.W FROM Words AS w INNER JOIN Tags AS t ON w.K = t.K GROUP BY w.W PIVOT t.Cat IN ('C1', 'C2')",
            ResultKind.Snapshot);
        Assert.Equal(21, xtab.Count);
        Dictionary<string, (int? C1, int? C2)> xtabByNorm = xtab.ToDictionary(
            static r => ((string)r[0]!).TrimEnd(' ').ToLowerInvariant(),
            static r => (
                r[1] is null ? (int?)null : Convert.ToInt32(r[1], CultureInfo.InvariantCulture),
                r[2] is null ? (int?)null : Convert.ToInt32(r[2], CultureInfo.InvariantCulture)),
            StringComparer.Ordinal);
        Assert.Equal((10, 20), xtabByNorm["abc"]);
        Assert.Equal((30, 40), xtabByNorm["\u00E4"]);
        Assert.Equal((50, 60), xtabByNorm["foo"]);

        // Preserve SELECT DISTINCT Memo > 255 ACE 3163 overflow and distinct UNION Memo 255-char truncation.
        Exec(db, "CREATE TABLE BigMemo (Id LONG CONSTRAINT PK_BM PRIMARY KEY, M MEMO)");
        string longMemoA = new string('m', 255) + "tailA";
        string longMemoB = new string('m', 255) + "tailB";
        Exec(db, $"INSERT INTO BigMemo VALUES (1, '{longMemoA}')");
        Exec(db, $"INSERT INTO BigMemo VALUES (2, '{longMemoB}')");

        using (BoundSelect distinctMemoPlan = Prepare(db, "SELECT DISTINCT M FROM BigMemo"))
        using (SelectCursor? cur = SelectCursor.Open(distinctMemoPlan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(cur);
            Assert.NotNull(fail);
            Assert.Equal(3163, fail!.Number);
        }

        List<object?[]> unionMemo = ReadRows(db, "SELECT M FROM BigMemo UNION SELECT M FROM BigMemo", ResultKind.Snapshot);
        object?[] onlyUnionRow = Assert.Single(unionMemo);
        Assert.Equal(new string('m', 255), onlyUnionRow[0]);
    }

    private static void Exec(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(outcome.Succeeded, $"{sql}: {outcome.Failure}");
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(fail is null, $"{sql}: {fail}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static List<object?[]> ReadRows(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cursor = SelectCursor.Open(plan, db, kind, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql} ({kind}): {openFail}");
        Assert.NotNull(cursor);
        var rows = new List<object?[]>();
        for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            var row = new object?[cursor.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), $"{sql}: {rf}");
                row[c] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.R8 => v.Double,
                    VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                    VarType.Bool => (short)v.Int64 != 0,
                    _ => v.Vt.ToString(),
                };
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }
}
