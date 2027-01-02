using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 107 Track 1 ACE 16 SQL micro-closer parity tests (<c>W-06/R-SQL-1/R-SQL-3/R-PAR-1</c>):
/// <list type="bullet">
///   <item><c>r-sql-13b/params-positions</c> (#245..#286): declared outer parameters inside derived tables
///     (<c>FROM (SELECT x FROM CX WHERE x &lt;= p) AS d</c>) and <c>UNION</c> arms.</item>
///   <item><c>r-fix-expr-sql/eq-decimal-bigint-groups</c> (#76..#145) &amp; <c>r-fix-expr-sql/union-types-decimal</c> (#25, #61):
///     derived <c>UNION ALL</c> (<c>ND.x UNION ALL N.c</c>) in <c>GROUP BY</c> normalizes Decimal values to scale 4 while
///     top-level <c>UNION ALL</c> keeps scale 10.</item>
///   <item><c>r-par-1/err-union-bad-late-arm</c> (#5, #27, #49, #71, #93, #115): top-level <c>UNION ALL ... ORDER BY</c>
///     eagerly materializes and surfaces ACE <c>3464</c> at open while preserving lazy <c>3071</c> on unordered
///     <c>UNION ALL</c> and <c>TOP 5</c> arms.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave107SqlMicroClosersTests
{
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string FixSql1Sha = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7";
    private const string Par1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";

    // ---- Target 1: r-sql-13b/params-positions (#245..#286) --------------------------------------------------------

    [Fact]
    public void Target1_DerivedTableAndUnionParameters_MatchParamsPositionsCalls245To286()
    {
        var db = new SqlFixture(Sql13bMainSha);

        // Call 245..265 (ps10): PARAMETERS p Long; SELECT d.x FROM (SELECT x FROM CX WHERE x <= p) AS d;
        using (BoundSelect ps10 = Prepare(db, "PARAMETERS p Long; SELECT d.x FROM (SELECT x FROM CX WHERE x <= p) AS d;"))
        {
            Assert.Single(ps10.Parameters);
            Assert.Equal("p", ps10.Parameters[0].Name);
            Assert.Equal(4, ps10.Parameters[0].DaoType);
            Assert.True(ps10.Parameters[0].Declared);

            Assert.Single(ps10.Columns);
            Assert.Equal("x", ps10.Columns[0].Name);
            Assert.Equal(4, ps10.Columns[0].FieldType);
            Assert.Equal(4, ps10.Columns[0].Size);

            NativeVariant?[] param2 = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
            Assert.Equal([1, 2], ReadSingleColumnInts(db, ps10, param2));

            // Missing parameter fails ACE 3061 at open.
            using SelectCursor? missingCur = SelectCursor.Open(ps10, db, ResultKind.Snapshot, parameters: null, out SqlFailure? missingFail);
            Assert.Null(missingCur);
            Assert.NotNull(missingFail);
            Assert.False(missingFail!.IsNotModelled);
            Assert.Equal(3061, missingFail.Number);
        }

        // Call 269..286 (ps11): PARAMETERS p Long; SELECT x FROM CX UNION SELECT p FROM ONE;
        using (BoundSelect ps11 = Prepare(db, "PARAMETERS p Long; SELECT x FROM CX UNION SELECT p FROM ONE;"))
        {
            Assert.Single(ps11.Parameters);
            Assert.Equal("p", ps11.Parameters[0].Name);
            Assert.Equal(4, ps11.Parameters[0].DaoType);

            Assert.Single(ps11.Columns);
            Assert.Equal("x", ps11.Columns[0].Name);
            Assert.Equal(4, ps11.Columns[0].FieldType);
            Assert.Equal(4, ps11.Columns[0].Size);

            NativeVariant?[] param2 = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
            Assert.Equal([1, 2], ReadSingleColumnInts(db, ps11, param2));
        }

        // Joined derived table also forwards outer parameters.
        using (BoundSelect joined = Prepare(db, "PARAMETERS p Long; SELECT d.x FROM (SELECT x FROM CX WHERE x <= p) AS d INNER JOIN ONE ON d.x = ONE.x;"))
        {
            NativeVariant?[] param2 = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }];
            Assert.Equal([1], ReadSingleColumnInts(db, joined, param2));
        }

        // evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1 calls 39, 64, 137):
        // aliased derived table in a comma FROM list is admitted; unaliased derived table in a comma FROM stays NotModelled.Subquery.
        using (BoundSelect commaDerived = Prepare(db, "SELECT a.x FROM CX AS a, (SELECT x FROM CX) AS b WHERE a.x = b.x ORDER BY a.x"))
        {
            Assert.Equal([1, 2], ReadSingleColumnInts(db, commaDerived, []));
        }

        // Sealed in r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (o18_der_unali_c):
        // unaliased derived table in comma FROM is admitted and cross-joins with CX.
        using (BoundSelect multi = Prepare(db, "SELECT a.x FROM CX AS a, (SELECT x FROM CX) ORDER BY a.x"))
        {
            Assert.Equal([1, 1, 2, 2], ReadSingleColumnInts(db, multi, []));
        }
    }

    // ---- Target 2: r-fix-expr-sql/eq-decimal-bigint-groups (#76..#145) --------------------------------------------

    [Fact]
    public void Target2_DerivedUnionAllGroupByDecimalScale_NormalizesToScale4()
    {
        var db = new SqlFixture(FixSql1Sha);

        // Calls 94..105 (rs6): SELECT v, Count(*) AS n FROM (SELECT x AS v FROM ND UNION ALL SELECT c FROM N) GROUP BY v
        using (BoundSelect rs6 = Prepare(db, "SELECT v, Count(*) AS n FROM (SELECT x AS v FROM ND UNION ALL SELECT c FROM N) GROUP BY v"))
        {
            Assert.Equal(2, rs6.Columns.Count);
            Assert.Equal("v", rs6.Columns[0].Name);
            Assert.Equal(20, rs6.Columns[0].FieldType);
            Assert.Equal(16, rs6.Columns[0].Size);
            Assert.Equal((byte)22, rs6.Columns[0].DecimalPrecision);
            Assert.Equal((byte)4, rs6.Columns[0].DecimalScale);

            using SelectCursor? cur = SelectCursor.Open(rs6, db, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(fail);
            var groups = new List<(decimal? Value, byte? Scale, int Count)>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant vVar, out SqlFailure? f0), f0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant nVar, out SqlFailure? f1), f1?.ToString());
                Assert.Equal((ushort)VarType.I4, nVar.Vt);
                if (vVar.Vt == (ushort)VarType.Null)
                {
                    groups.Add((null, null, (int)nVar.Int64));
                }
                else
                {
                    Assert.Equal((ushort)VarType.Decimal, vVar.Vt);
                    DecimalValue dv = OwnedVariant.ReadDecimal(vVar);
                    groups.Add((dv.ToDecimal(), dv.Scale, (int)nVar.Int64));
                }
            }
            Assert.Null(cur.FetchFailure);
            Assert.Equal(6, groups.Count);
            Assert.Equal((null, null, 2), groups[0]);
            Assert.Equal((0.0000m, (byte)4, 2), groups[1]);
            Assert.Equal((0.1000m, (byte)4, 2), groups[2]);
            Assert.Equal((1.0000m, (byte)4, 4), groups[3]);
            Assert.Equal((99999999999999.9999m, (byte)4, 1), groups[4]);
            Assert.Equal((922337203685477.5807m, (byte)4, 1), groups[5]);
        }

        // Calls 76..87 (rs5): Currency first -> Type 5 Size 8 VT_CY.
        using (BoundSelect rs5 = Prepare(db, "SELECT v, Count(*) AS n FROM (SELECT c AS v FROM N UNION ALL SELECT x FROM ND) GROUP BY v"))
        {
            Assert.Equal(5, rs5.Columns[0].FieldType);
            Assert.Equal(8, rs5.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(rs5, db, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(fail);
            var groups = new List<(long? RawCy, int Count)>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant vVar, out SqlFailure? f0), f0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant nVar, out SqlFailure? f1), f1?.ToString());
                groups.Add((vVar.Vt == (ushort)VarType.Null ? null : vVar.Int64, (int)nVar.Int64));
            }
            Assert.Null(cur.FetchFailure);
            Assert.Equal(6, groups.Count);
            Assert.Equal((null, 2), groups[0]);
            Assert.Equal((0L, 2), groups[1]);
            Assert.Equal((1_000L, 2), groups[2]);
            Assert.Equal((10_000L, 4), groups[3]);
            Assert.Equal((999_999_999_999_999_999L, 1), groups[4]);
            Assert.Equal((long.MaxValue, 1), groups[5]);
        }

        // Calls 112..145 (rs7, rs8): BigInt UNION ALL Double -> Double (7, Size 8), 9007199254740992 counted 2.
        foreach (string sql in new[]
        {
            "SELECT v, Count(*) AS n FROM (SELECT v FROM NB UNION ALL SELECT d FROM N) GROUP BY v",
            "SELECT v, Count(*) AS n FROM (SELECT d AS v FROM N UNION ALL SELECT v FROM NB) GROUP BY v",
        })
        {
            using BoundSelect plan = Prepare(db, sql);
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(8, plan.Columns[0].Size);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
            Assert.Null(fail);
            int rows = 0;
            int countFor2Pow53 = -1;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                rows++;
                Assert.True(cur.Read(0, out NativeVariant vVar, out _));
                Assert.True(cur.Read(1, out NativeVariant nVar, out _));
                if (vVar.Vt == (ushort)VarType.R8 && vVar.Double == 9007199254740992.0)
                {
                    countFor2Pow53 = (int)nVar.Int64;
                }
            }
            Assert.Equal(6, rows);
            Assert.Equal(2, countFor2Pow53);
        }

        // Regression guard for r-fix-expr-sql/union-types-decimal (#61): top-level UNION ALL keeps scale 10.
        using (BoundSelect topLevel = Prepare(db, "SELECT x AS v FROM ND UNION ALL SELECT c FROM N"))
        using (SelectCursor? cur = SelectCursor.Open(topLevel, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v0, out _));
            Assert.Equal((byte)10, OwnedVariant.ReadDecimal(v0).Scale);
        }
    }

    // ---- Target 3: r-par-1/err-union-bad-late-arm (#5..#131) -----------------------------------------------------

    [Fact]
    public void Target3_UnionAllOrderBy_FailsOpenWithAce3464_WhileUnorderedAndTop5PreserveBehavior()
    {
        var db = new SqlFixture(Par1ErrorSha);

        // Call 5 (u0): A UNION ALL B opens, delivers 108 rows, raises 3071 at row 108 and reads Null, then continues.
        using (BoundSelect u0 = Prepare(db, "SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER"))
        using (SelectCursor? cur = SelectCursor.Open(u0, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            for (int row = 0; row < 107; row++)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                int expected = row < 49 ? row + 1 : 1;
                Assert.Equal(expected, (int)v.Int64);
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Null(cur.FetchFailure);
            }
            Assert.True(cur.Read(0, out NativeVariant row107, out _));
            Assert.Equal(1, (int)row107.Int64);

            // Moving into row 108 (id = 60, tx = 'x') raises ACE 3071 and reads VT_NULL.
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.NotNull(cur.FetchFailure);
            Assert.Equal(3071, cur.FetchFailure!.Number);
            Assert.True(cur.Read(0, out NativeVariant badRow, out _));
            Assert.Equal((ushort)VarType.Null, badRow.Vt);
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Null(cur.FetchFailure);
        }

        // Call 27 (u1): distinct UNION fails Open with ACE 3464.
        AssertOpenAce3464(db, "SELECT id AS v FROM ER WHERE id < 50 UNION SELECT CLng(tx) AS v FROM ER");

        // Call 49 (u2): B UNION ALL A opens, raises 3071 at row 59 and reads Null.
        using (BoundSelect u2 = Prepare(db, "SELECT CLng(tx) AS v FROM ER UNION ALL SELECT id AS v FROM ER WHERE id < 50"))
        using (SelectCursor? cur = SelectCursor.Open(u2, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            for (int row = 0; row < 58; row++)
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Null(cur.FetchFailure);
            }
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.NotNull(cur.FetchFailure);
            Assert.Equal(3071, cur.FetchFailure!.Number);
            Assert.True(cur.Read(0, out NativeVariant badRow, out _));
            Assert.Equal((ushort)VarType.Null, badRow.Vt);
        }

        // Call 71 (u3): UNION ALL ... ORDER BY v materializes eagerly and fails Open with ACE 3464.
        AssertOpenAce3464(db, "SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER ORDER BY v");

        // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f18..f20):
        // multi-column UNION ALL ... ORDER BY with a failing non-ORDER-BY projection fails Open with ACE 3464.
        AssertOpenAce3464(db, "SELECT id AS k, id AS v FROM ER WHERE id < 50 UNION ALL SELECT id, CLng(tx) FROM ER ORDER BY k");

        // Call 93 (u4): derived-table UNION ALL under outer Snapshot TOP 5 stops before arm 2 and returns [1..5].
        using (BoundSelect u4 = Prepare(db, "SELECT TOP 5 v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER)"))
        {
            Assert.Equal([1, 2, 3, 4, 5], ReadSingleColumnInts(db, u4, parameters: null));
        }

        // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f24..f26):
        // outer TOP reaching the failing row in arm 2 opens and surfaces ACE 3071 on MoveNext into that row.
        using (BoundSelect u4Deep = Prepare(db, "SELECT TOP 120 v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER)"))
        using (SelectCursor? cur = SelectCursor.Open(u4Deep, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cur);
            bool saw3071 = false;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                if (cur.FetchFailure is { Number: 3071 })
                {
                    saw3071 = true;
                    break;
                }
            }
            Assert.True(saw3071);
        }

        // Call 115 (u5): SELECT TOP 5 ... UNION ALL SELECT TOP 5 ... returns 10 rows cleanly.
        using (BoundSelect u5 = Prepare(db, "SELECT TOP 5 id AS v FROM ER WHERE id < 50 UNION ALL SELECT TOP 5 CLng(tx) FROM ER"))
        {
            Assert.Equal([1, 2, 3, 4, 5, 1, 1, 1, 1, 1], ReadSingleColumnInts(db, u5, parameters: null));
        }
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.True(plan is not null, $"{sql}: {failure}");
        Assert.Null(failure);
        return plan!;
    }

    private static int[] ReadSingleColumnInts(ISqlDatabase db, BoundSelect plan, NativeVariant?[]? parameters)
    {
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters, out SqlFailure? openFail);
        Assert.True(cur is not null, openFail?.ToString());
        Assert.Null(openFail);
        var values = new List<int>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.Null(cur.FetchFailure);
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            values.Add((int)v.Int64);
        }
        Assert.Null(cur.FetchFailure);
        return [.. values];
    }

    private static void AssertOpenAce3464(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(cur);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled);
        Assert.Equal(3464, fail.Number);
        Assert.Equal("Data type mismatch in criteria expression.", fail.Message);
    }
}
