using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 41 Track A crosstab (<c>TRANSFORM ... PIVOT</c>) SQL syntax, binding, parameter, and execution parity tests
/// citing retained oracle evidence records.
/// </summary>
public sealed class Wave41CrosstabSqlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Sql23SelAccdbSha = "5d31b97ff489f35a6ad7ed5ffe8265894faeb8f5d3eed2c2d1840bd8ee0bbc34";

    private static string? TextOf(in NativeVariant v) => v.Vt switch
    {
        (ushort)VarType.Null or (ushort)VarType.Empty => null,
        (ushort)VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        _ => v.Vt.ToString(CultureInfo.InvariantCulture),
    };

    private static double? NumOf(in NativeVariant v) => v.Vt switch
    {
        (ushort)VarType.Null or (ushort)VarType.Empty => null,
        (ushort)VarType.I2 => (short)v.Int64,
        (ushort)VarType.I4 => (int)v.Int64,
        (ushort)VarType.R4 => BitConverter.Int32BitsToSingle(unchecked((int)v.Int64)),
        (ushort)VarType.R8 => v.Double,
        _ => null,
    };

    [Fact]
    public void Crosstab_syntax_errors_and_top_rejection_match_oracle()
    {
        // evidence/r-def-expr-sql/crosstab-syntax-errors & r-sql-13b/pivot-in-list-forms & r-sql-13b/pivot-clause-forms:
        // TOP in TRANSFORM -> 3318; IN () / IN 'a','b' / double IN -> 3143; IN (UCase('a'),'b') & IN ('a' 'b') -> 3075.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PV (id LONG, g TEXT(10), p TEXT(10), amt DOUBLE)", db).Succeeded);

        Assert.Null(BoundSelect.Prepare("TRANSFORM Sum(amt) SELECT TOP 1 g FROM PV GROUP BY g PIVOT p", db, out SqlFailure? topFail));
        Assert.Equal(3318, topFail!.Number);

        foreach (string bad3143 in new[]
        {
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ()",
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN 'a', 'b'",
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ('x') IN ('y')",
        })
        {
            Assert.Null(BoundSelect.Prepare(bad3143, db, out SqlFailure? f3143));
            Assert.Equal(3143, f3143!.Number);
        }

        foreach (string bad3075 in new[]
        {
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN (UCase('a'), 'b')",
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ('a' 'b')",
        })
        {
            Assert.Null(BoundSelect.Prepare(bad3075, db, out SqlFailure? f3075));
            Assert.Equal(3075, f3075!.Number);
        }
    }

    [Fact]
    public void Crosstab_in_list_literal_forms_duplicate_3104_and_255_limit_3205_match_oracle()
    {
        // evidence/r-sql-13b/pivot-in-list-forms: quote/bracket/SELECT-like headings preserve exact ACE names;
        // evidence/r-q-expr-sql/pivot-typed-collisions: duplicate fixed heading fails 3104 quoting first spelling;
        // evidence/r-sql-2-3/pivot-limit: > 255 total columns fails 3205.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PV (id LONG, g TEXT(10), p TEXT(25), amt DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PV VALUES (1, 'g1', 'a'' & ''', 5)", db).Succeeded);

        using BoundSelect? plan = BoundSelect.Prepare(
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ('a' & '', [p1], SELECT p FROM PV)",
            db,
            out SqlFailure? f);
        Assert.Null(f);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.Equal(["g", "a' & '", "_p1_", "SELECT p FROM PV"], cursor!.Columns.Select(c => c.Name).ToArray());

        Assert.Null(BoundSelect.Prepare(
            "TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ('Alpha', 'alpha')",
            db,
            out SqlFailure? dupFail));
        Assert.Equal(3104, dupFail!.Number);
        Assert.Contains("'Alpha'", dupFail.Message, StringComparison.Ordinal);

        string tooMany = string.Join(", ", Enumerable.Range(1, 255).Select(i => $"'c{i}'"));
        Assert.Null(BoundSelect.Prepare(
            $"TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p IN ({tooMany})",
            db,
            out SqlFailure? limitFail));
        Assert.Equal(3205, limitFail!.Number);
    }

    [Fact]
    public void Crosstab_parameter_positions_and_undeclared_3070_match_oracle()
    {
        // evidence/r-sql-13b/pivot-parameter-positions (pp0..pp4):
        // Explicit PARAMETERS bind across IN, WHERE, TRANSFORM, and PIVOT, fail 3061 before assignment,
        // and open after assignment (pp0 IN (pa, 'b') keeps literal heading "pa");
        // undeclared [which g] fails 3070 without inferring an implicit parameter.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PV (g TEXT(10), p TEXT(10), amt LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PV VALUES ('g1', 'pa', 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PV VALUES ('g1', 'b', 3)", db).Succeeded);

        using (BoundSelect? pp0 = BoundSelect.Prepare(
            "PARAMETERS pa Text ( 5 ); TRANSFORM Sum(amt) AS s SELECT g FROM PV GROUP BY g PIVOT p IN (pa, 'b');",
            db,
            out SqlFailure? f0))
        {
            Assert.Null(f0);
            Assert.Single(pp0!.Parameters);
            Assert.Null(SelectCursor.Open(pp0, db, ResultKind.Snapshot, [null], out SqlFailure? miss));
            Assert.Equal(3061, miss!.Number);

            NativeVariant pVal = new() { Vt = (ushort)VarType.Bstr, Pointer = Marshal.StringToBSTR("x") };
            try
            {
                using SelectCursor? cur = SelectCursor.Open(pp0, db, ResultKind.Snapshot, [pVal], out SqlFailure? okFail);
                Assert.Null(okFail);
                Assert.Equal(["g", "pa", "b"], cur!.Columns.Select(c => c.Name).ToArray());
                Assert.False(cur.Eof);
                Assert.True(cur.Read(1, out NativeVariant v1, out _));
                Assert.Equal(10.0, NumOf(v1));
                Assert.True(cur.Read(2, out NativeVariant v2, out _));
                Assert.Equal(3.0, NumOf(v2));
                Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
            }
            finally
            {
                Marshal.FreeBSTR(pVal.Pointer);
            }
        }

        Assert.Null(BoundSelect.Prepare(
            "TRANSFORM Sum(amt) AS s SELECT g FROM PV WHERE g = [which g] GROUP BY g PIVOT p;",
            db,
            out SqlFailure? pp4Fail));
        Assert.Equal(3070, pp4Fail!.Number);
        Assert.Contains("[which g]", pp4Fail.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Crosstab_dynamic_discovery_null_pivot_empty_cells_and_sorting_match_oracle()
    {
        // evidence/r-sql-2-3/pivot-empty-null (#5, #13, #21, #29, #37) and r-sql-13b/pivot-heading-sort-order:
        // Dynamic discovery orders Null pivot as "<>" ahead of "a", "b", "c", fills empty cells as Null,
        // and executes zero-row dynamic and fixed-IN shapes over r-sql-2-3-sel-accdb.
        using var db = new WritableSqlFixture(Sql23SelAccdbSha, readOnly: true);

        using (BoundSelect? emptyDyn = BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE 1 = 0 GROUP BY Grp PIVOT Piv", db, out SqlFailure? ef))
        {
            Assert.Null(ef);
            using SelectCursor? cur = SelectCursor.Open(emptyDyn!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.True(cur.Eof);
        }

        using (BoundSelect? emptyFixed = BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE 1 = 0 GROUP BY Grp PIVOT Piv IN ('a', 'b')", db, out SqlFailure? ff))
        {
            Assert.Null(ff);
            using SelectCursor? cur = SelectCursor.Open(emptyFixed!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp", "a", "b"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.True(cur.Eof);
        }

        using (BoundSelect? nullPivot = BoundSelect.Prepare("TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE Piv IS NULL GROUP BY Grp PIVOT Piv", db, out SqlFailure? nf))
        {
            Assert.Null(nf);
            using SelectCursor? cur = SelectCursor.Open(nullPivot!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp", "<>"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant g0, out _));
            Assert.True(cur.Read(1, out NativeVariant v0, out _));
            Assert.Equal("g2", TextOf(g0));
            Assert.Equal(5.0, NumOf(v0));
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.True(cur.Read(0, out NativeVariant g1, out _));
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.Equal("g4", TextOf(g1));
            Assert.Null(NumOf(v1));
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        using (BoundSelect? plan = BoundSelect.Prepare("PARAMETERS pMin Long; TRANSFORM Sum(Amt) AS SA SELECT Grp FROM S WHERE ID >= pMin GROUP BY Grp PIVOT Piv;", db, out SqlFailure? f))
        {
            Assert.Null(f);
            NativeVariant pMin = new() { Vt = (ushort)VarType.I4, Int64 = 0 };
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [pMin], out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["Grp", "<>", "a", "b", "c"], cur!.Columns.Select(c => c.Name).ToArray());

            var seen = new List<(string? Grp, double? NullCol, double? A, double? B, double? C)>();
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant g, out _));
                Assert.True(cur.Read(1, out NativeVariant c1, out _));
                Assert.True(cur.Read(2, out NativeVariant c2, out _));
                Assert.True(cur.Read(3, out NativeVariant c3, out _));
                Assert.True(cur.Read(4, out NativeVariant c4, out _));
                seen.Add((TextOf(g), NumOf(c1), NumOf(c2), NumOf(c3), NumOf(c4)));
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
            Assert.Equal(4, seen.Count);
            Assert.Equal(["g1", "g2", "g3", "g4"], seen.Select(r => r.Grp ?? "").ToArray());
            Assert.Equal((5.0, 7.0, null, null), (seen[1].NullCol, seen[1].A, seen[1].B, seen[1].C));
        }
    }

    [Fact]
    public void Crosstab_typed_fixed_in_collisions_and_boolean_matching_match_oracle()
    {
        // evidence/r-q-expr-sql/pivot-typed-collisions:
        // Long pivot rounds 1.5 half-to-even (2); Boolean pivot matches True/-1 and False/0.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PT (g TEXT(10), pl LONG, pb YESNO, amt LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PT VALUES ('g1', 2, -1, 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PT VALUES ('g1', 1, 0, 5)", db).Succeeded);

        using (BoundSelect? longPlan = BoundSelect.Prepare("TRANSFORM Sum(amt) SELECT g FROM PT GROUP BY g PIVOT pl IN (1.5, 1)", db, out SqlFailure? lf))
        {
            Assert.Null(lf);
            using SelectCursor? cur = SelectCursor.Open(longPlan!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["g", "1_5", "1"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.False(cur.Eof);
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.True(cur.Read(2, out NativeVariant v2, out _));
            Assert.Equal(10.0, NumOf(v1));
            Assert.Equal(5.0, NumOf(v2));
        }

        using (BoundSelect? boolPlan = BoundSelect.Prepare("TRANSFORM Sum(amt) SELECT g FROM PT GROUP BY g PIVOT pb IN (True, False)", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(boolPlan!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.False(cur!.Eof);
            Assert.True(cur.Read(1, out NativeVariant vt, out _));
            Assert.True(cur.Read(2, out NativeVariant vf, out _));
            Assert.Equal(10.0, NumOf(vt));
            Assert.Equal(5.0, NumOf(vf));
        }

        // evidence/r-q-expr-sql/pivot-typed-collisions (rs0 seq 19-74, qualified.md:2643):
        // Dynamic heading collision between distinct text keys ' 1' and '1' exposes single column "1" = 4 (first sorted key), not sum 5.
        Assert.True(ActionExecutor.Execute("CREATE TABLE PvT (Grp TEXT(10), Piv TEXT(10), Amt LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PvT VALUES ('g', '1', 1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PvT VALUES ('g', ' 1', 4)", db).Succeeded);
        using (BoundSelect? dynCol = BoundSelect.Prepare("TRANSFORM Sum(Amt) SELECT Grp FROM PvT GROUP BY Grp PIVOT Piv", db, out SqlFailure? df))
        {
            Assert.Null(df);
            using SelectCursor? cur = SelectCursor.Open(dynCol!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp", "1"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.False(cur.Eof);
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.Equal(4.0, NumOf(v1));
        }

        // evidence/r-sql-13b/pivot-in-list-forms (qs14 seq 1117-1138):
        // Distinct fixed IN entries whose coerced numeric targets collide (1.0, 1 on Long) emit all headings with 0 rows (EOF=True).
        using (BoundSelect? fixedCol = BoundSelect.Prepare("TRANSFORM Sum(amt) AS s SELECT g FROM PT GROUP BY g PIVOT pl IN (1.0, 1)", db, out SqlFailure? ff))
        {
            Assert.Null(ff);
            using SelectCursor? cur = SelectCursor.Open(fixedCol!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["g", "1_0", "1"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.True(cur.Eof);
        }
    }
}
