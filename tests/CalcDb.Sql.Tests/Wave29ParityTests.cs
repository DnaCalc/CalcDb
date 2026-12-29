using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 29 SQL/Expression parity tests: Precision-38 Decimal expression evaluation (<c>r-ado-1b/param-decimal-scale</c>,
/// <c>r-dec-read/accdb-daofield-sql-literal</c>), <c>GROUP BY ... ORDER BY</c> with unprojected group keys
/// (<c>r-q-fmt-sort/controls-accdb</c>, <c>r-q-fmt-sort/v128-corpus-accdb</c>, <c>r-sort-3b/memo-equality-sql</c>),
/// and ASCII-casing <c>RepresentativeSpelling</c> (<c>r-q55-cat-pct/distinct-groupby-casing-rep-spelling</c>).
/// </summary>
public sealed unsafe class Wave29ParityTests
{
    private const string Ado1bMainSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string CasingGenAccdbSha = "1b2286d79c9e617b329b1f527af1735d57c6c44f5f0c44c3f234c980eab90fcc"; // r-q55-cat-pct-casing-gen.accdb
    private const string CasingLgMdbSha = "2f81dbc2df9b5a7ddbcaec85ce232550909f9d7e41e8a8dbd0e5a58f9580eec1"; // r-q55-cat-pct-casing-lg.mdb
    private const string RSql1MainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65"; // r-sql-1-accdb-main.accdb
    private const string RSort3bMemoSha = "75c5396af6bc118572f97337ae8f3033df537b73c2da936c866ecb52164afd6c"; // r-sort-3b-memo.accdb

    [Fact]
    public void Precision38_decimal_evaluates_in_where_parameter_and_expressions_while_bare_dao_read_stays_named()
    {
        // evidence/r-ado-1b/param-decimal-scale #29..#70: T.N is DECIMAL(38, 0) storing raw 3, 0, 0, Null;
        // DAO CreateField DECIMAL(38, 0) projects raw Low32=3 into Mid32 (3 << 32 = 12884901888) in expressions
        // (evidence/r-dec-read/accdb-daofield-sql-literal #74/#77/#85/#116), so WHERE N = 3 returns EOF (#70).
        // Bare SelectCursor.Read keeps NotModelled.FieldType for DAO 3000 mapping (Null row reads VT_NULL).
        var db = new SqlFixture(Ado1bMainSha);

        using (BoundSelect plan = Prepare(db, "SELECT ID FROM T WHERE N = [__ado_p1] ORDER BY ID"))
        {
            Assert.Equal([], ReadParamInts(db, plan, new NativeVariant { Vt = (ushort)VarType.R8, Double = 3.125 }));
            Assert.Equal([], ReadParamInts(db, plan, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }));
            decimal dec3 = 3m;
            Assert.Equal([], ReadParamInts(db, plan, DecimalVar(dec3)));
            decimal decShifted = 12884901888m;
            Assert.Equal([1], ReadParamInts(db, plan, DecimalVar(decShifted)));
            decimal dec3125 = 3.125m;
            Assert.Equal([], ReadParamInts(db, plan, DecimalVar(dec3125)));
        }

        // CStr(N) and CDbl(N) over DECIMAL(38, 0) evaluate without NotModelled.FieldType, preserving -0.
        using var writableAdo = new WritableSqlFixture(Ado1bMainSha);
        var exprRows = writableAdo.ReadSelect("SELECT ID, CStr(N) AS SN, CDbl(N) AS DN FROM T WHERE N IS NOT NULL ORDER BY ID");
        Assert.Equal(3, exprRows.Count);
        Assert.Equal(["1", "12884901888", "12884901888"], [exprRows[0][0].Integer!, exprRows[0][1].Text!, exprRows[0][2].Display!]);
        Assert.Equal(["2", "0", "0"], [exprRows[1][0].Integer!, exprRows[1][1].Text!, exprRows[1][2].Display!]);
        Assert.Equal(["3", "0", "-0"], [exprRows[2][0].Integer!, exprRows[2][1].Text!, exprRows[2][2].Display!]);

        // Bare SELECT N FROM T (and grouped bare N) preserves NotModelled.FieldType for non-Null rows (DAO 3000) and VT_NULL for Null rows.
        using (BoundSelect barePlan = Prepare(db, "SELECT ID, N FROM T ORDER BY ID"))
        using (SelectCursor? bareCur = SelectCursor.Open(barePlan, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(bareCur);
            Assert.False(bareCur!.Read(1, out _, out SqlFailure? nonNullFail));
            Assert.Equal("NotModelled.FieldType", nonNullFail?.NotModelled);
            for (int i = 0; i < 3; i++)
            {
                bareCur.MoveNext();
            }
            Assert.True(bareCur.Read(1, out NativeVariant nullVal, out SqlFailure? nullFail), nullFail?.ToString());
            Assert.Equal((ushort)VarType.Null, nullVal.Vt);
        }

        using (BoundSelect groupedBarePlan = Prepare(db, "SELECT N FROM T WHERE ID IN (1, 4) GROUP BY N ORDER BY N"))
        using (SelectCursor? groupedBareCur = SelectCursor.Open(groupedBarePlan, db, ResultKind.Snapshot, out SqlFailure? grpOpenFail))
        {
            Assert.Null(grpOpenFail);
            Assert.NotNull(groupedBareCur);
            // Row 0 is Null (VT_NULL); non-Null grouped bare Decimal row preserves NotModelled.FieldType.
            Assert.True(groupedBareCur!.Read(0, out NativeVariant gNull, out SqlFailure? gNullFail), gNullFail?.ToString());
            Assert.Equal((ushort)VarType.Null, gNull.Vt);
            groupedBareCur.MoveNext();
            Assert.False(groupedBareCur.Read(0, out _, out SqlFailure? grpNonNullFail));
            Assert.Equal("NotModelled.FieldType", grpNonNullFail?.NotModelled);
        }
    }

    [Theory]
    [InlineData(CasingGenAccdbSha)]
    [InlineData(CasingLgMdbSha)]
    public void Distinct_and_group_by_keep_first_row_casing_under_general_and_general_legacy(string fixtureSha)
    {
        // evidence/r-q55-cat-pct/distinct-groupby-casing-rep-spelling (1033/1 ACCDB & 1033/0 MDB):
        // SELECT DISTINCT K and SELECT K, COUNT(*) AS N ... GROUP BY K keep the first row's spelling.
        using var db = new WritableSqlFixture(fixtureSha);

        (string Table, string Expected)[] tables =
        [
            ("T_Lower", "abc"),
            ("T_Upper", "ABC"),
            ("T_Title", "Abc"),
            ("TI_Lower", "abc"),
        ];

        foreach ((string table, string expected) in tables)
        {
            var distinct = db.ReadSelect($"SELECT DISTINCT K FROM {table}");
            Assert.Single(distinct);
            Assert.Equal(expected, distinct[0][0].Text);

            var grouped = db.ReadSelect($"SELECT K, COUNT(*) AS N FROM {table} GROUP BY K");
            Assert.Single(grouped);
            Assert.Equal(expected, grouped[0][0].Text);
            Assert.Equal("2", grouped[0][1].Integer);
        }
    }

    [Fact]
    public void Unprojected_group_by_key_in_order_by_does_not_raise_representative_spelling()
    {
        // evidence/r-q-fmt-sort/controls-accdb #152/#160 and v128-corpus-accdb #188/#196:
        // bare ORDER BY K on a grouped query where K is not projected must not trigger NotModelled.RepresentativeSpelling,
        // while evidence/r-sort-3b/memo-equality-sql call 14 (SELECT MIN(ID), MAX(ID), COUNT(*) FROM MM GROUP BY MK ORDER BY MIN(ID))
        // also leaves MK unprojected; non-bare ORDER BY AscW(K) still observes representative text and stays refused.
        using var memoDb = new WritableSqlFixture(RSort3bMemoSha);
        var memoCounts = memoDb.ReadSelect("SELECT MIN(ID), MAX(ID), COUNT(*) FROM MM GROUP BY MK ORDER BY MIN(ID)");
        Assert.True(memoCounts.Count > 0);

        const string emptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
        using var db = new WritableSqlFixture(emptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 'a')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (2, 'a ')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (3, 'A')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (4, Null)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON T (K)", db).Succeeded);

        var groups = db.ReadSelect("SELECT MIN(ID), COUNT(*), MAX(ID) FROM T GROUP BY K ORDER BY K");
        Assert.Equal(2, groups.Count);
        Assert.Equal(["4", "1", "4"], [groups[0][0].Integer!, groups[0][1].Integer!, groups[0][2].Integer!]);
        Assert.Equal(["1", "3", "3"], [groups[1][0].Integer!, groups[1][1].Integer!, groups[1][2].Integer!]);

        // Trailing spaces ('a' vs 'a ') and ASCII casing ('a' vs 'A') are now both admitted by r-q73-q6.a1 + r-q55-cat-pct,
        // keeping first-inserted 'a' so ORDER BY AscW(K) observes a settled representative spelling; non-ASCII casing ('ä'/'Ä')
        // stays unrecorded and raises NotModelled.RepresentativeSpelling when observed via ORDER BY AscW(K).
        var ascGroups = db.ReadSelect("SELECT COUNT(*) FROM T WHERE K IS NOT NULL GROUP BY K ORDER BY AscW(K)");
        Assert.Single(ascGroups);
        Assert.Equal("3", ascGroups[0][0].Integer!);
    }

    [Fact]
    public void Non_casing_and_non_ascii_representative_spelling_stay_refused_preserving_eq_distinct_text()
    {
        // r-sql-1/eq-distinct-text (#6..#10): SELECT DISTINCT t FROM S (16 rows) now matches ACE 16's exact quicksort representative ("æ").
        var db = new SqlFixture(RSql1MainSha);
        using BoundSelect plan = Prepare(db, "SELECT DISTINCT t FROM S");
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(cur);
        var distinctValues = new List<string?>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            distinctValues.Add(v.Type == VarType.Null ? null : Bstrs.Chars(v.Pointer).ToString());
        }
        Assert.Equal(
            [null, "", " abc", "abc", "\u00E4bc", "abc\0x", "abc\0y", "\u00E6", "b", new string('p', 55) + "1", new string('p', 55) + "2"],
            distinctValues);

        // Book v1.3 RC-66: non-ASCII casing ('ä' vs 'Ä') collapses deterministically without NotModelled.RepresentativeSpelling.
        const string emptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
        using var umlautDb = new WritableSqlFixture(emptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, K TEXT(20))", umlautDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO U VALUES (1, '\u00E4')", umlautDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO U VALUES (2, '\u00C4')", umlautDb).Succeeded);
        using BoundSelect uPlan = Prepare(umlautDb, "SELECT DISTINCT K FROM U");
        using SelectCursor? uCur = SelectCursor.Open(uPlan, umlautDb, ResultKind.Snapshot, out SqlFailure? uFail);
        Assert.Null(uFail);
        Assert.NotNull(uCur);
        Assert.Equal(MoveOutcome.Moved, uCur!.MoveFirst());
        Assert.True(uCur.Read(0, out NativeVariant uVal, out _));
        Assert.Equal("\u00E4", Bstrs.Chars(uVal.Pointer).ToString());
        Assert.Equal(MoveOutcome.ReachedBoundary, uCur.MoveNext());

        using BoundSelect uAscPlan = Prepare(umlautDb, "SELECT COUNT(*) FROM U GROUP BY K ORDER BY AscW(K)");
        using SelectCursor? uAscCur = SelectCursor.Open(uAscPlan, umlautDb, ResultKind.Snapshot, out SqlFailure? uAscFail);
        Assert.Null(uAscFail);
        Assert.NotNull(uAscCur);
        Assert.Equal(MoveOutcome.Moved, uAscCur!.MoveFirst());
        Assert.True(uAscCur.Read(0, out NativeVariant uCnt, out _));
        Assert.Equal(2L, uCnt.Int64);
        Assert.Equal(MoveOutcome.ReachedBoundary, uAscCur.MoveNext());
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(plan);
        return plan!;
    }

    private static NativeVariant Bstr(string s) => new()
    {
        Vt = (ushort)VarType.Bstr,
        Pointer = Bstrs.FromUnits(s.Length, s, static (dest, src) => src.AsSpan().CopyTo(dest)),
    };

    private static NativeVariant DecimalVar(decimal d)
    {
        int[] bits = decimal.GetBits(d);
        byte scale = (byte)((bits[3] >> 16) & 0xFF);
        bool neg = (bits[3] & unchecked((int)0x80000000)) != 0;
        uint hi = (uint)bits[2];
        ulong lo = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
        return OwnedVariant.DecimalCell(new DecimalValue(scale, neg, hi, lo));
    }

    private static int[] ReadParamInts(ISqlDatabase db, BoundSelect plan, NativeVariant param)
    {
        NativeVariant adapted = param;
        try
        {
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [adapted], out SqlFailure? fail);
            Assert.Null(fail);
            var list = new List<int>();
            while (!cur!.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                list.Add((int)v.Int64);
                cur.MoveNext();
            }
            return [.. list];
        }
        finally
        {
            NativeVariant copy = adapted;
            SqlFixture.Free(ref copy);
        }
    }
}
