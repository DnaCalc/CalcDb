using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 103 Track 2 ACE 16 SQL fast-lane parity tests (<c>W-06/R-SQL-1/R-SQL-3/R-PAR-1</c>):
/// <list type="bullet">
///   <item><c>r-sql-1/agg-first-last</c> (#46): single-page filtered Snapshot <c>GROUP BY</c> over an indexed key
///     (<c>AGI WHERE g IN (4, 8, 9) GROUP BY g</c>) scans in physical page order, and multi-page filtered /
///     Dynaset indexed <c>GROUP BY</c> executes deterministically in physical scan order (Book v1.3 RC-66).</item>
///   <item><c>r-sql-13b/pivot-in-list-forms</c> (#95, #105): <c>PIVOT p IN ('')</c> produces heading <c>"&lt;&gt;"</c>
///     and matches <c>Null</c> pivot rows identically to <c>IN (Null)</c>.</item>
///   <item><c>r-sql-13b/params-positions</c> (#197): <c>BoundSelect.Prepare</c> rejects a declared parameter inside
///     a <c>JOIN ... ON</c> predicate with DAO 3296 (<c>"JOIN expression not supported."</c>).</item>
///   <item><c>r-q-expr-sql/sqlb-limit-length</c> (#7, #18, #29, #40) &amp; <c>r-sql-1/b-limit-length</c> (#106, #116):
///     statement text lengths up to 65000 UTF-16 units parse, 65001..65533 refuse as
///     <c>NotModelled.StatementLength</c>, and &gt;= 65534 fail DAO 3035.</item>
///   <item><c>r-sql-1/union-types</c> (#26, #46), <c>r-sql-1/union-types-mdb</c> (#26, #46) &amp;
///     <c>r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold</c>: 19-row <c>L UNION S</c> matches ACE 16's
///     exact quicksort representative (<c>'æ'</c> at <c>#50[8]</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave103SqlFastParityTests
{
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Sql1MdbMainSha = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string Par1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";
    private const string QExprSqlMainSha = "bd6c4e90988859170c0750bd1982c30a7ea8e484c1fbc81478c25ffcf7198f5a";

    [Fact]
    public void Rule1_SinglePageFilteredIndexedGroupBy_MatchesAggFirstLast_MultiPageRefused()
    {
        // evidence/r-sql-1/agg-first-last (#46): AGI (1 page, IX_AGI_gd on (g, d DESC)) with WHERE g IN (4, 8, 9)
        // in Snapshot mode scans in physical page order and matches AG (#6) values.
        var sql1 = new SqlFixture(Sql1AccdbMainSha);
        var rows = ReadRows(sql1, "SELECT g, First(d) AS f, Last(d) AS l FROM AGI WHERE g IN (4, 8, 9) GROUP BY g");
        Assert.Equal(3, rows.Count);
        Assert.Equal([4, null, null], rows[0]);
        Assert.Equal([8, null, 4.0], rows[1]);
        Assert.Equal([9, 2.0, null], rows[2]);

        // Book v1.3 RC-66: Dynaset and multi-page filtered indexed GROUP BY execute deterministically in physical scan order.
        var dynasetRows = ReadRows(sql1, "SELECT g, First(d) AS f, Last(d) AS l FROM AGI WHERE g IN (4, 8, 9) GROUP BY g", ResultKind.Dynaset);
        Assert.Equal(3, dynasetRows.Count);
        Assert.Equal([4, null, null], dynasetRows[0]);
        Assert.Equal([8, null, 4.0], dynasetRows[1]);
        Assert.Equal([9, 2.0, null], dynasetRows[2]);

        var par1 = new SqlFixture(Par1Fold2Sha);
        var fliFiltered = ReadRows(par1, "SELECT g, Sum(d) AS s FROM FLI WHERE g >= 2 GROUP BY g", ResultKind.Snapshot);
        Assert.Equal(2, fliFiltered.Count);
        Assert.Equal(2, fliFiltered[0][0]);
        Assert.Equal(3, fliFiltered[1][0]);
        Assert.Equal(9007199254745088.0, Convert.ToDouble(fliFiltered[0][1]));
        Assert.Equal(1360.0, Convert.ToDouble(fliFiltered[1][1]));
    }

    [Fact]
    public void Rule2_PivotInEmptyString_MatchesNullHeadingAndValues()
    {
        // evidence/r-sql-13b/pivot-in-list-forms (#95 qs10, #105 qs11):
        // PIVOT p IN ('') emits field name "<>" and aggregates Null pivot rows identically to IN (Null).
        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect plan = Prepare(db, "TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('')");
        using (SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cursor);
            Assert.Equal(["g", "<>"], cursor!.Columns.Select(static c => c.Name).ToArray());
        }

        var rows = ReadRows(db, "TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('')");
        Assert.Equal(4, rows.Count);
        Assert.Equal([null, null], rows[0]);
        Assert.Equal(["g1", null], rows[1]);
        Assert.Equal(["g2", null], rows[2]);
        Assert.Equal(["g3", 60.0], rows[3]);

        // Duplicate "<>" headings from IN ('', Null) fail DAO 3104 at bind.
        using BoundSelect? dup = BoundSelect.Prepare("TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN ('', Null)", db, out SqlFailure? dupFail);
        Assert.Null(dup);
        Assert.NotNull(dupFail);
        Assert.False(dupFail!.IsNotModelled);
        Assert.Equal(3104, dupFail.Number);
    }

    [Fact]
    public void Rule3_DeclaredParameterInJoinOn_BindsToAce3296()
    {
        // evidence/r-sql-13b/params-positions (#197):
        // PARAMETERS p Long; SELECT x, y FROM CX INNER JOIN CY ON CX.x = p; -> 3296 "JOIN expression not supported."
        var db = new SqlFixture(Sql13bMainSha);
        using BoundSelect? bad = BoundSelect.Prepare("PARAMETERS p Long; SELECT x, y FROM CX INNER JOIN CY ON CX.x = p;", db, out SqlFailure? fail);
        Assert.Null(bad);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled);
        Assert.Equal(SqlPhase.Bind, fail.Phase);
        Assert.Equal(3296, fail.Number);
        Assert.Equal("JOIN expression not supported.", fail.Message);

        // Valid neighbour: declared parameter in WHERE binds cleanly (#5).
        using BoundSelect ok = Prepare(db, "PARAMETERS p Long; SELECT x FROM CX WHERE x = p;");
        Assert.Single(ok.Parameters);
    }

    [Fact]
    public void Rule4_SqlLengthLimits_65000Admitted_65001To65533Refused_65534Ace3035()
    {
        // evidence/r-q-expr-sql/sqlb-limit-length (#7: 64500, #18: 65000, #29/#40: 65534) &
        // evidence/r-sql-1/b-limit-length (#106/#116): ACE opens <= 65000, fails 3035 at >= 65534;
        // unprobed 65001..65533 stays NotModelled.StatementLength.
        var db = new SqlFixture(QExprSqlMainSha);
        const string prefix = "SELECT ID FROM One";
        Assert.Equal([1], Assert.Single(ReadRows(db, prefix + new string(' ', 64500 - prefix.Length))));
        Assert.Equal([1], Assert.Single(ReadRows(db, prefix + new string(' ', 65000 - prefix.Length))));

        using BoundSelect? unprobed = BoundSelect.Prepare(prefix + new string(' ', 65001 - prefix.Length), db, out SqlFailure? unprobedFail);
        Assert.Null(unprobed);
        Assert.NotNull(unprobedFail);
        Assert.Equal("NotModelled.StatementLength", unprobedFail!.NotModelled);

        using BoundSelect? overLimit = BoundSelect.Prepare(prefix + new string(' ', 65534 - prefix.Length), db, out SqlFailure? limitFail);
        Assert.Null(overLimit);
        Assert.NotNull(limitFail);
        Assert.False(limitFail!.IsNotModelled);
        Assert.Equal(3035, limitFail.Number);
        Assert.Equal("System resource exceeded.", limitFail.Message);
    }

    [Theory]
    [InlineData(Sql1AccdbMainSha)]
    [InlineData(Sql1MdbMainSha)]
    public void Rule5_UnionTypes_19RowRepresentativeSpelling_MatchesAce16(string fixtureSha)
    {
        // evidence/r-sql-1/union-types (#26, #46), union-types-mdb (#26, #46) &
        // evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold:
        // Long + Text union opens (#26) and 19-row L UNION S matches ACE 16's quicksort representative ('æ' in #50[8]).
        var db = new SqlFixture(fixtureSha);
        var ut3 = ReadRows(db, "SELECT l AS v FROM N UNION SELECT t FROM N");
        Assert.Equal(6, ut3.Count);
        Assert.Equal("max", ut3[^1][0]);

        // 19-row L UNION S now matches ACE 16's exact quicksort representative ('æ' in #50[8]):
        var ut5 = ReadRows(db, "SELECT name AS v FROM L UNION SELECT t FROM S");
        Assert.Equal(13, ut5.Count);
        Assert.Equal("\u00E6", ut5[8][0]);
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(plan);
        return plan!;
    }

    private static List<object?[]> ReadRows(ISqlDatabase db, string sql, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cursor = SelectCursor.Open(plan, db, kind, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        var rows = new List<object?[]>();
        for (MoveOutcome move = cursor!.MoveFirst(); move == MoveOutcome.Moved; move = cursor.MoveNext())
        {
            var row = new object?[cursor.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[c] = Unbox(v);
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }

    private static object? Unbox(in NativeVariant v) => (VarType)v.Vt switch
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
