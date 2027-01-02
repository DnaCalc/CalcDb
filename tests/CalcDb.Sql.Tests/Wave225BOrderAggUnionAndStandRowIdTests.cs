using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave W225B verification tests against the sealed <c>r-q126-order-agg-union</c> ACCDB &amp; Jet 4 MDB fixtures
/// (retiring <c>NotModelled.MixedOrderTypes</c>, <c>NotModelled.AggregateArgumentType</c>,
/// <c>NotModelled.MinEmptyText</c>, <c>NotModelled.MinMaxSpelling</c>, <c>NotModelled.UnionType</c>,
/// <c>NotModelled.UnionConversion</c>, and <c>NotModelled.UnionAllRowFailure</c>) plus
/// <see cref="SelectCursor.TryStandCurrentRowId(out RowId)"/> /
/// <see cref="SelectCursor.TryStandCurrentRowId(int, out RowId)"/>.
/// </summary>
public sealed unsafe class Wave225BOrderAggUnionAndStandRowIdTests
{
    private const string RQ126AccdbSha = "20bcfd11bb056703085ee89f02c51c7f7c7dc4666725b5d57f7166c05824734e";
    private const string RQ126MdbSha = "470434ac57eb6c1e7e444d5950b4547abd2bcefc463a35cd2304f00884a9f583";

    private static SqlFixture OpenAccdb() => new(RQ126AccdbSha);
    private static SqlFixture OpenMdb() => new(RQ126MdbSha);

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(plan is not null, $"{sql}: {fail}");
        Assert.Null(fail);
        return plan!;
    }

    private static SelectCursor Open(ISqlDatabase db, BoundSelect plan, ResultKind kind = ResultKind.Snapshot)
    {
        SelectCursor? cur = SelectCursor.Open(plan, db, kind, out SqlFailure? fail);
        Assert.True(cur is not null, $"{plan.Source}: {fail}");
        Assert.Null(fail);
        return cur!;
    }

    private static List<object?[]> ReadAll(ISqlDatabase db, string sql, out IReadOnlyList<ResultColumn> columns, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(db, plan, kind);
        columns = [.. cur.Columns];
        var rows = new List<object?[]>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.Null(cur.FetchFailure);
            object?[] row = new object?[cur.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"{sql} col {c}: {rf}");
                row[c] = BoxVariant(v);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static object? BoxVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null or VarType.Empty => null,
        VarType.Bool => (short)v.Int64 != 0,
        VarType.UI1 => (byte)v.Int64,
        VarType.I2 => (short)v.Int64,
        VarType.I4 => (int)v.Int64,
        VarType.I8 => v.Int64,
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64),
        VarType.R8 => v.Double,
        VarType.Date => v.Double,
        VarType.Currency => decimal.FromOACurrency(v.Int64),
        VarType.Decimal => OwnedVariant.ReadDecimal(v).ToDecimal(),
        VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        VarType.Array | VarType.UI1 => CopyBytes(v.Pointer),
        _ => throw new InvalidOperationException($"Unexpected VarType {(VarType)v.Vt}"),
    };

    private static byte[] CopyBytes(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        if (shape[0].Count == 0)
        {
            return [];
        }
        byte[] result = new byte[shape[0].Count];
        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), shape[0].Count).CopyTo(result);
        return result;
    }

    private static void AssertAceError(ISqlDatabase db, string sql, int expectedAce, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        if (fail is null)
        {
            using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
            fail = openFail;
        }
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled, $"{sql}: expected ACE {expectedAce}, got {fail}");
        Assert.Equal(expectedAce, fail.Number);
    }

    private static void AssertNotModelled(ISqlDatabase db, string sql, string expectedName, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        if (fail is null)
        {
            using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
            fail = openFail;
        }
        Assert.NotNull(fail);
        Assert.True(fail!.IsNotModelled, $"{sql}: expected {expectedName}, got {fail}");
        Assert.Equal(expectedName, fail.NotModelled);
    }

    // -------------------------------------------------------------------------
    // Track 1: Cross-Type Total Order & RelationalHash Congruence (r-q126 mixed-order)
    // -------------------------------------------------------------------------

    [Fact]
    public void Track1_RelationalOrder_and_RelationalHash_are_exact_and_congruent_across_Decimal_and_all_numeric_types()
    {
        static NativeVariant Dec(decimal d) => OwnedVariant.DecimalCell(DecimalValue.FromDecimal(d));
        static NativeVariant Cy(decimal d) => new() { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(d) };
        static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
        static NativeVariant I8(long v) => new() { Vt = (ushort)VarType.I8, Int64 = v };
        static NativeVariant R8(double v) => new() { Vt = (ushort)VarType.R8, Double = v };

        // Exact cross-type equality + identical 64-bit hash across Decimal/Double/Currency/Int32/Int64.
        (NativeVariant A, NativeVariant B)[] equalPairs =
        [
            (Dec(-5.5m), R8(-5.5)),
            (Dec(-5.5m), Cy(-5.5m)),
            (Dec(0m), R8(0.0)),
            (Dec(0m), I4(0)),
            (Dec(0m), Cy(0m)),
            (Dec(10.25m), R8(10.25)),
            (Dec(0.1m), Cy(0.1m)),
            (Dec(9007199254740993m), I8(9007199254740993L)),
        ];
        foreach ((NativeVariant a, NativeVariant b) in equalPairs)
        {
            Assert.True(RelationalOrder.TryCompare(a, b, null, out int c1));
            Assert.True(RelationalOrder.TryCompare(b, a, null, out int c2));
            Assert.Equal(0, c1);
            Assert.Equal(0, c2);
            Assert.True(RelationalHash.TryHashValue(a, null, seed: 0UL, memoPrefix: false, isGuid: false, out ulong h1));
            Assert.True(RelationalHash.TryHashValue(b, null, seed: 0UL, memoPrefix: false, isGuid: false, out ulong h2));
            Assert.Equal(h1, h2);
        }

        // Strict ordering: -0.0 < 0m == +0.0; 0.1m < (double)0.1 (IEEE 0.1 = 0.10000000000000000555...); 9007199254740993m > 9007199254740992.0.
        Assert.True(RelationalOrder.TryCompare(Dec(0m), R8(-0.0), null, out int cmpNegZero));
        Assert.Equal(1, cmpNegZero);
        Assert.True(RelationalOrder.TryCompare(Dec(0.1m), R8(0.1), null, out int cmpPointOne));
        Assert.Equal(-1, cmpPointOne);
        Assert.True(RelationalOrder.TryCompare(Dec(9007199254740993m), R8(9007199254740992.0), null, out int cmpBig));
        Assert.Equal(1, cmpBig);
        Assert.True(RelationalOrder.TryCompare(Dec(decimal.MaxValue), R8(1e30), null, out int cmpHuge));
        Assert.Equal(-1, cmpHuge);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Track1_r_q126_mixed_order_group_distinct_pivot_and_dmin_match_ace_records(bool accdb)
    {
        SqlFixture db = accdb ? OpenAccdb() : OpenMdb();

        // m01: Switch(Long, Text, Null) ORDER BY 2 -> Text collation ("", "10", "2", "abc").
        List<object?[]> m01 = ReadAll(db, "SELECT Id, Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) AS V FROM TAll ORDER BY 2, Id", out IReadOnlyList<ResultColumn> c01);
        Assert.Equal(10, c01[1].FieldType);
        Assert.Equal([null, "", "10", "2", "abc"], m01.Select(r => r[1]).ToArray());

        // m04: GROUP BY mixed Switch merges CLng(10)+'10' and CLng(2)+'2' into 3 groups (Null, "10", "2").
        List<object?[]> m04 = ReadAll(db, "SELECT Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) AS V, Count(*) AS Cnt FROM TAll GROUP BY Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) ORDER BY 1", out IReadOnlyList<ResultColumn> c04);
        Assert.Equal(10, c04[0].FieldType);
        Assert.Equal([(null, 1), ("10", 2), ("2", 2)], m04.Select(r => (r[0], (int)r[1]!)).ToArray());

        // m05: SELECT DISTINCT mixed Switch deduplicates to Null, "10", "2".
        List<object?[]> m05 = ReadAll(db, "SELECT DISTINCT Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) AS V FROM TAll ORDER BY 1", out _);
        Assert.Equal([null, "10", "2"], m05.Select(r => r[0]).ToArray());

        // m08, m09, m10: Currency+Text, Bool+Text, Date+Text -> Text (10).
        List<object?[]> m09 = ReadAll(db, "SELECT Id, IIf(Id<=2, CBool, CTxt) AS V FROM TAll ORDER BY 2, Id", out IReadOnlyList<ResultColumn> c09);
        Assert.Equal(10, c09[1].FieldType);
        Assert.Equal([null, "", "0", "-1", "abc"], m09.Select(r => r[1]).ToArray());

        // m11, m17, m18: Decimal + Long / Double -> Double (7), dedup/group merges -5.5 == -5.5.
        List<object?[]> m11 = ReadAll(db, "SELECT TAll.Id, IIf(TAll.Id<=2, TDec.D4, TAll.CLng) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2, TAll.Id", out IReadOnlyList<ResultColumn> c11);
        Assert.Equal(7, c11[1].FieldType);
        Assert.Equal([null, -5.5, 0.0, 2.0, 10.25], m11.Select(r => r[1]).ToArray());

        List<object?[]> m18 = ReadAll(db, "SELECT DISTINCT IIf(TAll.Id<=2, TDec.D4, TAll.CDbl) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 1", out _);
        Assert.Equal([null, -5.5, 0.0, 2.0, 10.25], m18.Select(r => r[0]).ToArray());

        // m19, m22: Date + Long/Bool -> Date (8).
        List<object?[]> m22 = ReadAll(db, "SELECT Id, IIf(Id<=2, CDt, CBool) AS V FROM TAll ORDER BY 2, Id", out IReadOnlyList<ResultColumn> c22);
        Assert.Equal(8, c22[1].FieldType);
        Assert.Equal([-1.0, 0.0, 0.0, 45293.0, 45458.5], m22.Select(r => r[1]).ToArray());

        // m24: GROUP BY Bool + Long merges True/-1 and False/0 into 2 groups.
        List<object?[]> m24 = ReadAll(db, "SELECT IIf(Id=1, True, IIf(Id=2, -1, IIf(Id=3, False, 0))) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id=1, True, IIf(Id=2, -1, IIf(Id=3, False, 0))) ORDER BY 1", out IReadOnlyList<ResultColumn> c24);
        Assert.Equal(4, c24[0].FieldType);
        Assert.Equal([(-1, 2), (0, 3)], m24.Select(r => ((int)r[0]!, (int)r[1]!)).ToArray());

        // m26: 5-way numeric Switch (Byte, Int, Single, Currency, Decimal) -> Double (7).
        List<object?[]> m26 = ReadAll(db, "SELECT TAll.Id, Switch(TAll.Id=1, TAll.CByte, TAll.Id=2, TAll.CInt, TAll.Id=3, TAll.CSng, TAll.Id=4, TAll.CCur, TAll.Id=5, TDec.D4) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2, TAll.Id", out IReadOnlyList<ResultColumn> c26);
        Assert.Equal(7, c26[1].FieldType);
        Assert.Equal([null, 0.0, 1.0, 2.0, 10.0], m26.Select(r => r[1]).ToArray());

        // m27, m30, m32: Binary/GUID + Long -> ACE 3464.
        AssertAceError(db, "SELECT Id, IIf(Id<=2, CBin, CLng) AS V FROM TAll ORDER BY 2", 3464);
        AssertAceError(db, "SELECT Id, IIf(Id<=2, CGuid, CLng) AS V FROM TAll ORDER BY 2", 3464);
        AssertAceError(db, "SELECT IIf(Id<=2, CBin, CLng) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id<=2, CBin, CLng)", 3464);

        // m28, m29, m31, m33: Binary+Text, Binary+GUID, GUID+Text -> Text (10) with UTF-16LE raw bytes and unwrapped {guid}.
        List<object?[]> m28 = ReadAll(db, "SELECT Id, IIf(Id<=2, CBin, CTxt) AS V FROM TAll ORDER BY 2, Id", out IReadOnlyList<ResultColumn> c28);
        Assert.Equal(10, c28[1].FieldType);
        Assert.Equal([null, "\u0605\u0807", "", "abc", "\u0201\u0403"], m28.Select(r => r[1]).ToArray());

        List<object?[]> m31 = ReadAll(db, "SELECT Id, IIf(Id<=2, CGuid, CTxt) AS V FROM TAll ORDER BY 2, Id", out IReadOnlyList<ResultColumn> c31);
        Assert.Equal(10, c31[1].FieldType);
        Assert.Equal([null, "", "{00000001-0000-0000-0000-000000000001}", "{00000005-0000-0000-0000-000000000005}", "abc"], m31.Select(r => r[1]).ToArray());

        List<object?[]> m33 = ReadAll(db, "SELECT IIf(Id<=2, CGuid, CTxt) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id<=2, CGuid, CTxt) ORDER BY 1", out IReadOnlyList<ResultColumn> c33);
        Assert.Equal(10, c33[0].FieldType);
        Assert.Equal(5, m33.Count);

        // m34..m38: Dynamic PIVOT over mixed Double/Currency/Date/Bool/Decimal + Text headings.
        ReadAll(db, "TRANSFORM Count(Id) SELECT 1 AS G FROM TAll GROUP BY 1 PIVOT IIf(Id<=2, CDbl, CTxt)", out IReadOnlyList<ResultColumn> p34);
        Assert.Equal(["G", "<>", "10_25", "-5_5", "abc"], p34.Select(c => c.Name).ToArray());

        ReadAll(db, "TRANSFORM Count(Id) SELECT 1 AS G FROM TAll GROUP BY 1 PIVOT IIf(Id<=2, CBool, CTxt)", out IReadOnlyList<ResultColumn> p37);
        Assert.Equal(["G", "<>", "0", "-1", "abc"], p37.Select(c => c.Name).ToArray());

        ReadAll(db, "TRANSFORM Count(TAll.Id) SELECT 1 AS G FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id GROUP BY 1 PIVOT IIf(TAll.Id<=2, TDec.D4, TAll.CTxt)", out IReadOnlyList<ResultColumn> p38);
        Assert.Equal(["G", "<>", "10_25", "-5_5", "abc"], p38.Select(c => c.Name).ToArray());

        // m39, m40: DMin/DMax over mixed Text expression -> (Null, "abc") and Decimal -> ("-5.5", "10.25").
        List<object?[]> m39 = ReadAll(db, "SELECT DMin(\"IIf(Id<=2, CLng, CTxt)\", \"TAll\") AS Mn, DMax(\"IIf(Id<=2, CLng, CTxt)\", \"TAll\") AS Mx FROM One", out _);
        Assert.Equal([null, "abc"], m39[0]);

        List<object?[]> m40 = ReadAll(db, "SELECT DMin(\"D4\", \"TDec\") AS Mn, DMax(\"D4\", \"TDec\") AS Mx FROM One", out _);
        Assert.Equal(["-5.5", "10.25"], m40[0]);

        if (accdb)
        {
            // m41, m45, m48: BigInt + Long (T16), BigInt + Text (T10), DateTime2 + Text (T10).
            List<object?[]> m41 = ReadAll(db, "SELECT TAll.Id, IIf(TAll.Id<=2, TAccdb.CBig, TAll.CLng) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2, TAll.Id", out IReadOnlyList<ResultColumn> c41);
            Assert.Equal(16, c41[1].FieldType);
            Assert.Equal([null, -5L, 0L, 2L, 10L], m41.Select(r => r[1]).ToArray());

            // Gate 4 M-3: m44 (BigInt + StoredDecimal ORDER BY) refuses cleanly rather than diverging from ACE's quirky sort order.
            AssertNotModelled(db, "SELECT TDec.Id, IIf(TDec.Id <= 2, TAccdb.CBig, TDec.D4) AS V FROM TDec INNER JOIN TAccdb ON TDec.Id = TAccdb.Id ORDER BY 2 ASC, TDec.Id", "NotModelled.MixedOrderTypes");

            List<object?[]> m48 = ReadAll(db, "SELECT TAll.Id, IIf(TAll.Id<=2, TAccdb.CDt2, TAll.CTxt) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2, TAll.Id", out IReadOnlyList<ResultColumn> c48);
            Assert.Equal(10, c48[1].FieldType);
            Assert.Equal([null, "", "01/02/2024 00:00:00.0000000", "06/15/2024 12:00:00.0000000", "abc"], m48.Select(r => r[1]).ToArray());
        }

        // Gate 4 M-4 regression: unprojected ORDER BY IIf(Id <= 2, CGuid, CTxt) unwraps GUID branch only,
        // AND plain text literal "{guid {...}}" in a conditional arm is NOT wrongly unwrapped!
        List<object?[]> unprojGuid = ReadAll(db, "SELECT Id FROM TAll ORDER BY IIf(Id<=2, CGuid, CTxt), Id", out _);
        Assert.Equal([5, 4, 1, 2, 3], unprojGuid.Select(r => (int)r[0]!).ToArray());

        List<object?[]> literalGuidText = ReadAll(db, "SELECT Id, IIf(Id = 1, CGuid, '{guid {00000002-0000-0000-0000-000000000002}}') AS V FROM TAll WHERE Id <= 2 ORDER BY 2, Id", out _);
        Assert.Equal(
            [
                (1, "{00000001-0000-0000-0000-000000000001}"),
                (2, "{guid {00000002-0000-0000-0000-000000000002}}"),
            ],
            literalGuidText.Select(r => ((int)r[0]!, (string?)r[1])).ToArray());
    }

    // -------------------------------------------------------------------------
    // Track 2: Mixed-VT Aggregates, MinEmptyText, MinMaxSpelling (r-q126 agg)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Track2_r_q126_mixed_vt_aggregates_tdec38_derived_and_spelling_match_ace_records(bool accdb)
    {
        SqlFixture db = accdb ? OpenAccdb() : OpenMdb();

        // a01, a02, a03: Long+Double (T7), Long+Currency (T5), Currency+Double (T5).
        List<object?[]> a01 = ReadAll(db, "SELECT Sum(IIf(Id<=2, CLng, CDbl)) AS S, Avg(IIf(Id<=2, CLng, CDbl)) AS A, Min(IIf(Id<=2, CLng, CDbl)) AS Mn, Max(IIf(Id<=2, CLng, CDbl)) AS Mx, First(IIf(Id<=2, CLng, CDbl)) AS F, Last(IIf(Id<=2, CLng, CDbl)) AS L FROM TAll", out IReadOnlyList<ResultColumn> ca01);
        Assert.All(ca01, c => Assert.Equal(7, c.FieldType));
        Assert.Equal([7.0, 1.75, -5.0, 10.0, -5.0, null], a01[0]);

        List<object?[]> a03 = ReadAll(db, "SELECT Sum(IIf(Id<=2, CCur, CDbl)) AS S, Avg(IIf(Id<=2, CCur, CDbl)) AS A, Min(IIf(Id<=2, CCur, CDbl)) AS Mn, Max(IIf(Id<=2, CCur, CDbl)) AS Mx FROM TAll", out IReadOnlyList<ResultColumn> ca03);
        Assert.All(ca03, c => Assert.Equal(5, c.FieldType));
        Assert.Equal([6.75m, 1.6875m, -5.5m, 10.25m], a03[0]);

        // a06..a08: Decimal + Long/Double/Currency: Sum -> Double (7), Avg -> Decimal (20, Size 16), Min/Max -> Double (7)!
        List<object?[]> a06 = ReadAll(db, "SELECT Sum(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS S, Avg(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS A, StDev(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Sd, Min(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Mn, Max(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Mx FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id", out IReadOnlyList<ResultColumn> ca06);
        Assert.Equal([7, 20, 7, 7, 7], ca06.Select(c => c.FieldType!.Value).ToArray());
        Assert.Equal(6.75, (double)a06[0][0]!);
        Assert.Equal(1.6875m, (decimal)a06[0][1]!);
        Assert.Equal(-5.5, (double)a06[0][3]!);
        Assert.Equal(10.25, (double)a06[0][4]!);

        // a05, a13..a15, a17, a21..a24: non-numeric text or Binary/GUID in mixed aggregate -> ACE 3464.
        AssertAceError(db, "SELECT Sum(IIf(Id<=2, CCur, 'abc')) AS S FROM TAll", 3464);
        AssertAceError(db, "SELECT Sum(IIf(Id<=2, CLng, 'abc')) AS S FROM TAll", 3464);
        AssertAceError(db, "SELECT Sum(IIf(Id<=2, CLng, '')) AS S FROM TAll", 3464);
        AssertAceError(db, "SELECT Sum(IIf(Id<=2, CLng, CBin)) AS S FROM TAll", 3464);
        AssertAceError(db, "SELECT Min(IIf(Id<=2, CLng, CGuid)) AS Mn FROM TAll", 3464);

        // a16: Min/Max(IIf(Id<=2, CLng, 'abc')) -> Text ("10", "abc").
        List<object?[]> a16 = ReadAll(db, "SELECT Min(IIf(Id<=2, CLng, 'abc')) AS Mn, Max(IIf(Id<=2, CLng, 'abc')) AS Mx FROM TAll", out IReadOnlyList<ResultColumn> ca16);
        Assert.Equal([10, 10], ca16.Select(c => c.FieldType!.Value).ToArray());
        Assert.Equal(["10", "abc"], a16[0]);

        // a19, a20: Switch with Null arm -> Double (7).
        List<object?[]> a19 = ReadAll(db, "SELECT Sum(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS S, Avg(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS A FROM TAll", out _);
        Assert.Equal([7.25, 1.8125], a19[0]);

        // a25..a28: bare Text numeric Sum/Avg/StDev/Var and all-Null / 0-row Text -> Null.
        List<object?[]> a25 = ReadAll(db, "SELECT Sum(CTxtNum) AS S, Avg(CTxtNum) AS A, Var(CTxtNum) AS Vr, VarP(CTxtNum) AS Vp FROM TAll", out _);
        Assert.Equal([7.75, 1.9375, 41.765625, 31.32421875], a25[0]);

        List<object?[]> a27 = ReadAll(db, "SELECT Sum(CTxtNull) AS S, Avg(CTxtNull) AS A, Count(CTxtNull) AS C FROM TAll", out _);
        Assert.Equal([null, null, 0], a27[0]);

        // a42..a46 (Gate 4 B-3): TDec38 Null-only Sum/Min/Max/Count -> (Null, Null, Null, 0),
        // while non-null Precision-38 Min/Max/First/Last cells refuse cleanly as NotModelled.AggregateArgumentType
        // (never fabricating a VT_DECIMAL value) and Count(N) succeeds with 2!
        List<object?[]> a44 = ReadAll(db, "SELECT Sum(N) AS S, Min(N) AS Mn, Max(N) AS Mx, Count(N) AS C FROM TDec38 WHERE Id = 3", out _);
        Assert.Equal([null, null, null, 0], a44[0]);

        using (BoundSelect p42 = Prepare(db, "SELECT Min(N) AS Mn, Max(N) AS Mx, Count(N) AS C, First(N) AS F, Last(N) AS L FROM TDec38 WHERE Id <= 2"))
        using (SelectCursor c42 = Open(db, p42))
        {
            Assert.True(c42.Read(2, out NativeVariant cnt, out _));
            Assert.Equal(2, (int)cnt.Int64);
            foreach (int decColIdx in new[] { 0, 1, 3, 4 })
            {
                Assert.False(c42.Read(decColIdx, out _, out SqlFailure? decFail));
                Assert.NotNull(decFail);
                Assert.True(decFail!.IsNotModelled);
                Assert.Equal("NotModelled.AggregateArgumentType", decFail.NotModelled);
            }
        }

        // Gate 4 M-2 regression: First/Last projection failure propagation (CDbl(1e20) -> Currency overflows ACE 6)
        // AND Min/Max/First/Last over mixed IIf(..., CGuid/CDt2, CTxt).
        AssertAceError(db, "SELECT First(IIf(Id = 1, CDbl(1e20), CCur)) AS F FROM TAll", 6);
        AssertAceError(db, "SELECT Last(IIf(Id = 5, CDbl(1e20), CCur)) AS L FROM TAll", 6);

        List<object?[]> aggGuidTxt = ReadAll(db, "SELECT Min(IIf(Id<=2, CGuid, CTxt)) AS Mn, Max(IIf(Id<=2, CGuid, CTxt)) AS Mx, First(IIf(Id<=2, CGuid, CTxt)) AS F, Last(IIf(Id<=2, CGuid, CTxt)) AS L FROM TAll WHERE Id <= 3", out _);
        Assert.Equal(
            [
                "{00000001-0000-0000-0000-000000000001}",
                "abc",
                "{00000001-0000-0000-0000-000000000001}",
                "abc",
            ],
            aggGuidTxt[0]);

        if (accdb)
        {
            List<object?[]> aggDt2Txt = ReadAll(db, "SELECT Min(IIf(TAll.Id<=2, TAccdb.CDt2, TAll.CTxt)) AS Mn, Max(IIf(TAll.Id<=2, TAccdb.CDt2, TAll.CTxt)) AS Mx, First(IIf(TAll.Id<=2, TAccdb.CDt2, TAll.CTxt)) AS F, Last(IIf(TAll.Id<=2, TAccdb.CDt2, TAll.CTxt)) AS L FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id WHERE TAll.Id <= 3", out _);
            Assert.Equal(
                [
                    "01/02/2024 00:00:00.0000000",
                    "abc",
                    "01/02/2024 00:00:00.0000000",
                    "abc",
                ],
                aggDt2Txt[0]);
        }

        // a48, a50, a51: Expression & derived-table aggregates.
        List<object?[]> a48 = ReadAll(db, "SELECT Sum(D4+1) AS S, Avg(D4+1) AS A, Min(D4+1) AS Mn, Max(D4+1) AS Mx FROM TDec", out IReadOnlyList<ResultColumn> ca48);
        Assert.All(ca48, c => Assert.Equal(20, c.FieldType));
        Assert.Equal([10.7505m, 2.687625m, -4.5m, 11.25m], a48[0]);

        List<object?[]> a50 = ReadAll(db, "SELECT Sum(d.CByte) AS SB, Avg(d.CInt) AS AI, Min(d.CBool) AS MB, Sum(d.E) AS SE, Min(d.E) AS ME FROM (SELECT CByte, CInt, CBool, CLng+1 AS E FROM TAll) AS d", out _);
        Assert.Equal([13.0, 1.75, (short)-1, 11.0, -4], a50[0]);

        // a52..a63: MinEmptyText & MinMaxSpelling across ungrouped, grouped, expression, derived, crosstab!
        List<object?[]> a59 = ReadAll(db, "SELECT Grp, Min(S) AS Mn, Max(S) AS Mx FROM TSpell GROUP BY Grp ORDER BY Grp", out _);
        Assert.Equal(
            [
                (1, " ", "a"),
                (2, null, null),
                (3, "alpha", "beta"),
                (4, "Alpha", "Beta"),
                (5, "ae", "straße"),
                (6, "a", "a"),
                (7, "a  ", "a  "),
            ],
            a59.Select(r => ((int)r[0]!, (string?)r[1], (string?)r[2])).ToArray());

        List<object?[]> a60 = ReadAll(db, "SELECT Min(S & '') AS Mn, Max(S & '') AS Mx FROM TSpell WHERE Grp = 2", out _);
        Assert.Equal([null, null], a60[0]);

        List<object?[]> a62 = ReadAll(db, "SELECT d.Grp, Min(d.S) AS Mn, Max(d.S) AS Mx FROM (SELECT Grp, S FROM TSpell) AS d GROUP BY d.Grp ORDER BY d.Grp", out _);
        Assert.Equal(a59.Select(r => ((int)r[0]!, (string?)r[1], (string?)r[2])).ToArray(), a62.Select(r => ((int)r[0]!, (string?)r[1], (string?)r[2])).ToArray());

        List<object?[]> a63 = ReadAll(db, "TRANSFORM Min(S) SELECT Grp FROM TSpell WHERE Grp IN (1, 2, 3) GROUP BY Grp ORDER BY Grp PIVOT Kind", out _);
        Assert.Equal([(1, " ", "  "), (2, null, null), (3, "alpha", "beta")], a63.Select(r => ((int)r[0]!, (string?)r[1], (string?)r[2])).ToArray());
    }

    // -------------------------------------------------------------------------
    // Track 3: Complete UNION / UNION ALL Types, Decimal & Row-Failure Delivery
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Track3_r_q126_union_types_core_and_decimal_match_ace_records(bool accdb)
    {
        SqlFixture db = accdb ? OpenAccdb() : OpenMdb();

        // u01..u07: Single pairings.
        ReadAll(db, "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBool FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u01);
        Assert.Equal((6, 4), (u01[0].FieldType, u01[0].Size));
        ReadAll(db, "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u04);
        Assert.Equal((7, 8), (u04[0].FieldType, u04[0].Size));
        ReadAll(db, "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CDt FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u06);
        Assert.Equal((10, 255), (u06[0].FieldType, u06[0].Size));

        // u08..u14: Date pairings (Text 10/255 with numeric/bool; Binary 9/8 with CBin, 9/16 with CGuid).
        ReadAll(db, "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u11);
        Assert.Equal((10, 255), (u11[0].FieldType, u11[0].Size));
        ReadAll(db, "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBin FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u13);
        Assert.Equal((9, 8), (u13[0].FieldType, u13[0].Size));
        ReadAll(db, "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CGuid FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u14);
        Assert.Equal((9, 16), (u14[0].FieldType, u14[0].Size));

        // u16..u25: Binary/GUID UNION pairings.
        ReadAll(db, "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBin8 FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u16);
        Assert.Equal((9, 8), (u16[0].FieldType, u16[0].Size));
        ReadAll(db, "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u19);
        Assert.Equal((9, 40), (u19[0].FieldType, u19[0].Size));
        ReadAll(db, "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u20);
        Assert.Equal((11, 4), (u20[0].FieldType, u20[0].Size));
        ReadAll(db, "SELECT CGuid AS X FROM TAll WHERE Id <= 2 UNION SELECT CGuid FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u22);
        Assert.Equal((15, 16), (u22[0].FieldType, u22[0].Size));

        // u26..u33: Memo Field.Size rules.
        ReadAll(db, "SELECT CByte AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u26);
        Assert.Equal((12, 1), (u26[0].FieldType, u26[0].Size));
        ReadAll(db, "SELECT CDbl AS X FROM TAll WHERE Id <= 2 UNION SELECT CMemo FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u33);
        Assert.Equal((12, 0), (u33[0].FieldType, u33[0].Size));

        // u44..u48: Null-first distinct UNION ORDER BY -> ACE 3464.
        AssertAceError(db, "SELECT Null AS X FROM One UNION SELECT CLng FROM TAll WHERE Id <= 2 ORDER BY 1 ASC", 3464);
        AssertAceError(db, "SELECT Null AS X FROM One UNION SELECT CDbl FROM TAll WHERE Id <= 2 ORDER BY 1 ASC", 3464);

        // u49, u50, u53: Yes/No+Null DESC & multi-col; all-Null mixed UNION+UNION ALL -> Text (10, 255).
        List<object?[]> u49 = ReadAll(db, "SELECT CBool AS X FROM TAll WHERE Id <= 2 UNION SELECT Null FROM One ORDER BY 1 DESC", out _);
        Assert.Equal([false, true, false], u49.Select(r => (bool)r[0]!).ToArray());

        List<object?[]> u53 = ReadAll(db, "SELECT Null AS X FROM One UNION SELECT Null FROM One UNION ALL SELECT Null FROM One", out IReadOnlyList<ResultColumn> cu53);
        Assert.Equal((10, 255), (cu53[0].FieldType, cu53[0].Size));
        Assert.Equal(2, u53.Count);

        // d01, d04, d08, d13, d14, d24, d25: Decimal UNION rules & 3761 overflow.
        using (BoundSelect pD01 = Prepare(db, "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT D4 FROM TDec WHERE Id <= 2"))
        {
            Assert.Equal((20, 16, (byte?)20, (byte?)4), (pD01.Columns[0].FieldType, pD01.Columns[0].Size, pD01.Columns[0].DecimalPrecision, pD01.Columns[0].DecimalScale));
            using SelectCursor cD01 = Open(db, pD01);
            Assert.True(cD01.Read(0, out NativeVariant v0, out _));
            Assert.Equal((byte)4, OwnedVariant.ReadDecimal(v0).Scale);
        }
        using (BoundSelect pD04 = Prepare(db, "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT D10 FROM TDec WHERE Id <= 2"))
        {
            Assert.Equal((20, 16, (byte?)26, (byte?)10), (pD04.Columns[0].FieldType, pD04.Columns[0].Size, pD04.Columns[0].DecimalPrecision, pD04.Columns[0].DecimalScale));
        }
        using (BoundSelect pD08 = Prepare(db, "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"))
        {
            Assert.Equal((20, 16, (byte?)22, (byte?)4), (pD08.Columns[0].FieldType, pD08.Columns[0].Size, pD08.Columns[0].DecimalPrecision, pD08.Columns[0].DecimalScale));
            using SelectCursor cD08 = Open(db, pD08);
            Assert.True(cD08.Read(0, out NativeVariant v0, out _));
            Assert.Equal((byte)10, OwnedVariant.ReadDecimal(v0).Scale);
        }
        ReadAll(db, "SELECT CCur AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT D2 FROM TDec WHERE Id <= 2", out IReadOnlyList<ResultColumn> cd14);
        Assert.Equal((5, 8), (cd14[0].FieldType, cd14[0].Size));

        // d25: D28(28,4) + D10(18,10) overflows rescaling -> ACE 3761.
        AssertAceError(db, "SELECT D28 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT D10 FROM TDec WHERE Id <= 2", 3761);

        // Gate 4 M-5: u34 (Null UNION ALL CByte) & u39 (Null UNION CGuid) truncate to [Null] in ACE -> refuse honestly as NotModelled.UnionType.
        AssertNotModelled(db, "SELECT Null AS X FROM One UNION ALL SELECT CByte FROM TAll WHERE Id <= 2", "NotModelled.UnionType");
        AssertNotModelled(db, "SELECT Null AS X FROM One UNION SELECT CGuid FROM TAll WHERE Id <= 2", "NotModelled.UnionType");

        if (accdb)
        {
            // u60, u64, u73..u79: BigInt & DateTime2 UNION rules.
            ReadAll(db, "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u62);
            Assert.Equal((16, 8), (u62[0].FieldType, u62[0].Size));
            ReadAll(db, "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2", out IReadOnlyList<ResultColumn> u64);
            Assert.Equal((7, 8), (u64[0].FieldType, u64[0].Size));
            AssertAceError(db, "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 2", 3464);
            AssertAceError(db, "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2", 3464);

            // Gate 4 B-2: u80 (Null UNION ALL CDt2) & d30 (Decimal UNION ALL CDt2) open as Field.Type 0 in ACE -> refuse as NotModelled.UnionType (never fabricate 3464!).
            AssertNotModelled(db, "SELECT Null AS X FROM One UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 2", "NotModelled.UnionType");
            AssertNotModelled(db, "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 2", "NotModelled.UnionType");
        }
    }

    [Fact]
    public void Gate4_M5_Decimal_scale2_UNION_ALL_Currency_4_fractional_digits_rescales_cleanly_without_spurious_3761()
    {
        using var db = new WritableSqlFixture(RQ126AccdbSha);
        Assert.Null(ActionExecutor.Execute("CREATE TABLE TCur4 (Id LONG PRIMARY KEY, Cy CURRENCY)", db, options: 128).Failure);
        Assert.Null(ActionExecutor.Execute("INSERT INTO TCur4 (Id, Cy) VALUES (1, 1.2345)", db, options: 128).Failure);
        Assert.Null(ActionExecutor.Execute("INSERT INTO TCur4 (Id, Cy) VALUES (2, -0.0001)", db, options: 128).Failure);

        using BoundSelect plan = Prepare(db, "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT Cy FROM TCur4");
        Assert.Equal((20, 16, (byte?)20, (byte?)2), (plan.Columns[0].FieldType, plan.Columns[0].Size, plan.Columns[0].DecimalPrecision, plan.Columns[0].DecimalScale));
        using SelectCursor cur = Open(db, plan);
        var values = new List<(decimal Val, byte Scale)>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            DecimalValue dv = OwnedVariant.ReadDecimal(v);
            values.Add((dv.ToDecimal(), dv.Scale));
        }
        Assert.Equal([(-5.50m, (byte)10), (10.25m, (byte)10), (1.2345m, (byte)10), (-0.0001m, (byte)10)], values);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Track3_r_q126_union_all_row_failures_deliver_exact_ace_codes_across_cursor_kinds_and_navigation(bool accdb)
    {
        SqlFixture db = accdb ? OpenAccdb() : OpenMdb();

        // f01, f03: Row 0 failure on Snapshot/Dynaset fails Open eagerly with 3464 / 11.
        AssertAceError(db, "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 1", 3464, ResultKind.Snapshot);
        AssertAceError(db, "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 1", 3464, ResultKind.Dynaset);
        AssertAceError(db, "SELECT Num / Den AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT Num / Den FROM TErr WHERE Id = 1", 11, ResultKind.Snapshot);

        // f04, f17: ForwardOnly opens even on row 0 failure; MoveNext succeeds; Read(col) returns exact cell error while good cols remain readable.
        using (BoundSelect p17 = Prepare(db, "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)"))
        using (SelectCursor c17 = Open(db, p17, ResultKind.ForwardOnly))
        {
            Assert.True(c17.Read(0, out NativeVariant r0c0, out _));
            Assert.True(c17.Read(1, out NativeVariant r0c1, out _));
            Assert.Equal((1, 100), ((int)r0c0.Int64, (int)r0c1.Int64));

            Assert.Equal(MoveOutcome.Moved, c17.MoveNext());
            Assert.Null(c17.FetchFailure);
            Assert.True(c17.Read(0, out NativeVariant r1c0, out _));
            Assert.Equal(2, (int)r1c0.Int64);
            Assert.False(c17.Read(1, out _, out SqlFailure? r1c1Fail));
            Assert.Equal(3464, r1c1Fail?.Number);

            Assert.Equal(MoveOutcome.Moved, c17.MoveNext());
            Assert.Null(c17.FetchFailure);
            Assert.True(c17.Read(0, out NativeVariant r2c0, out _));
            Assert.True(c17.Read(1, out NativeVariant r2c1, out _));
            Assert.Equal((3, 300), ((int)r2c0.Int64, (int)r2c1.Int64));
        }

        // f14, f24, f27: Multi-column Snapshot/Dynaset & derived-table UNION ALL null ALL columns on 3071 row; WHERE Id = 1 filters cleanly.
        foreach (string sql in new[]
        {
            "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)",
            "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u",
        })
        {
            using BoundSelect p = Prepare(db, sql);
            using SelectCursor c = Open(db, p, ResultKind.Snapshot);
            Assert.True(c.Read(0, out NativeVariant a0, out _) && (int)a0.Int64 == 1);
            Assert.True(c.Read(1, out NativeVariant b0, out _) && (int)b0.Int64 == 100);

            Assert.Equal(MoveOutcome.Moved, c.MoveNext());
            Assert.Equal(3071, c.FetchFailure?.Number);
            Assert.False(c.Eof);
            Assert.True(c.Read(0, out NativeVariant a1, out _) && a1.Vt == (ushort)VarType.Null);
            Assert.True(c.Read(1, out NativeVariant b1, out _) && b1.Vt == (ushort)VarType.Null);

            Assert.Equal(MoveOutcome.Moved, c.MoveNext());
            Assert.Null(c.FetchFailure);
            Assert.True(c.Read(0, out NativeVariant a2, out _) && (int)a2.Int64 == 3);
            Assert.True(c.Read(1, out NativeVariant b2, out _) && (int)b2.Int64 == 300);
        }

        List<object?[]> f27 = ReadAll(db, "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u WHERE Id = 1", out _);
        Assert.Single(f27);
        Assert.Equal([1, 100], f27[0]);

        // Gate 4 M-1(a): derived-table UNION ALL outer WHERE must never silently drop UnionRowMoveFailures[0]
        // or mask a failing column by evaluating WHERE against Null!
        AssertAceError(db, "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u WHERE Id = 2", 3464);
        AssertAceError(db, "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u WHERE V = 100", 3464);
        List<object?[]> whereIdIsNull = ReadAll(db, "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u WHERE Id IS NULL", out _);
        Assert.Empty(whereIdIsNull);

        // f22, f23: Mixed UNION + UNION ALL: trailing UNION ALL defers 3071; UNION prefix fails 3464 at Open.
        AssertAceError(db, "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION SELECT CLng(Txt) FROM TErr WHERE Id = 2 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 3", 3464);
        using (BoundSelect p22 = Prepare(db, "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION SELECT CLng(Txt) FROM TErr WHERE Id = 3 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 2"))
        using (SelectCursor c22 = Open(db, p22, ResultKind.Snapshot))
        {
            Assert.True(c22.Read(0, out NativeVariant v0, out _) && (int)v0.Int64 == 100);
            Assert.Equal(MoveOutcome.Moved, c22.MoveNext());
            Assert.Null(c22.FetchFailure);
            Assert.True(c22.Read(0, out NativeVariant v1, out _) && (int)v1.Int64 == 300);
            Assert.Equal(MoveOutcome.Moved, c22.MoveNext());
            Assert.Equal(3071, c22.FetchFailure?.Number);
            Assert.True(c22.Read(0, out NativeVariant v2, out _) && v2.Vt == (ushort)VarType.Null);
        }

        // f28..f39: MoveLast, MovePrevious, Move(+2)/Move(-1), and ReadBatch good-prefix stop on Snapshot & ForwardOnly.
        const string navSql = "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)";
        using (BoundSelect pNav = Prepare(db, navSql))
        {
            // f28, f30 (Gate 4 M-1(b)): MoveLast stops on failing row 1 with 3071, EOF = False, BOF = False,
            // RecordCount == 1 (good prefix count!), and reads Null.
            foreach (ResultKind lastKind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
            {
                using SelectCursor cLast = Open(db, pNav, lastKind);
                Assert.Equal(MoveOutcome.Moved, cLast.MoveLast());
                Assert.Equal(3071, cLast.FetchFailure?.Number);
                Assert.False(cLast.Eof);
                Assert.False(cLast.Bof);
                Assert.Equal(1L, cLast.RecordCount);
                Assert.True(cLast.TryRecordCount(out long rc, out _, out _));
                Assert.Equal(1L, rc);
                Assert.True(cLast.Read(0, out NativeVariant lv, out _) && lv.Vt == (ushort)VarType.Null);
            }
            // f31: MovePrevious from row 2 skips failing row 1 and lands directly on row 0 (1, 100).
            using (SelectCursor cPrev = Open(db, pNav, ResultKind.Snapshot))
            {
                Assert.Equal(MoveOutcome.Moved, cPrev.MoveNext());
                Assert.Equal(3071, cPrev.FetchFailure?.Number);
                Assert.Equal(MoveOutcome.Moved, cPrev.MoveNext());
                Assert.Null(cPrev.FetchFailure);
                Assert.Equal(MoveOutcome.Moved, cPrev.MovePrevious());
                Assert.Null(cPrev.FetchFailure);
                Assert.True(cPrev.Read(0, out NativeVariant pv0, out _) && (int)pv0.Int64 == 1);
                Assert.Equal(MoveOutcome.ReachedBoundary, cPrev.MovePrevious());
                Assert.True(cPrev.Bof);
            }
            // f33: Move(+2) stops at row 1 (3071); Move(-1) steps back to row 0 (1, 100).
            using (SelectCursor cMove = Open(db, pNav, ResultKind.Snapshot))
            {
                Assert.Equal(MoveOutcome.Moved, cMove.Move(2));
                Assert.Equal(3071, cMove.FetchFailure?.Number);
                Assert.False(cMove.Eof);
                Assert.Equal(MoveOutcome.Moved, cMove.Move(-1));
                Assert.Null(cMove.FetchFailure);
                Assert.True(cMove.Read(0, out NativeVariant mv0, out _) && (int)mv0.Int64 == 1);
            }
            // f35 & f38: ReadBatch(10) stops before failing row 1 and returns good prefix (1 row) with EOF = False!
            foreach (ResultKind batchKind in new[] { ResultKind.Snapshot, ResultKind.ForwardOnly })
            {
                using SelectCursor cBatch = Open(db, pNav, batchKind);
                var buf = new NativeVariant[20];
                try
                {
                    Assert.True(cBatch.ReadBatch(10, buf, out int rowsRead, out SqlFailure? bf), bf?.ToString());
                    Assert.Null(bf);
                    Assert.Equal(1, rowsRead);
                    Assert.False(cBatch.Eof);
                    Assert.Equal(1, (int)buf[0].Int64);
                    Assert.Equal(100, (int)buf[1].Int64);
                }
                finally
                {
                    for (int i = 0; i < buf.Length; i++)
                    {
                        SelectValues.Clear(ref buf[i]);
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Track 4: SelectCursor.TryStandCurrentRowId (Zero-Decode, Zero-Alloc)
    // -------------------------------------------------------------------------

    [Fact]
    public void Track4_TryStandCurrentRowId_resolves_base_and_join_RowIds_without_decoding_or_allocating_and_returns_false_on_non_base_states()
    {
        SqlFixture db = OpenAccdb();

        // 1. Single-table Snapshot / Dynaset / ForwardOnly: exact RowId, zero bytes decoded, zero managed allocations!
        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset, ResultKind.ForwardOnly })
        {
            using BoundSelect plan = Prepare(db, "SELECT Id, CTxt FROM TAll ORDER BY Id");
            using SelectCursor cur = Open(db, plan, kind);
            var ids = new HashSet<RowId>();
            int count = 0;
            // Warm up JIT before measuring per-call allocations.
            Assert.True(cur.TryStandCurrentRowId(out RowId firstId));
            Assert.NotEqual(default, firstId);
            Assert.True(cur.TryStandCurrentRowId(0, out RowId firstIdExplicit));
            Assert.Equal(firstId, firstIdExplicit);
            Assert.False(cur.TryStandCurrentRowId(1, out _));
            Assert.False(cur.TryStandCurrentRowId(-1, out _));

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            bool ok = cur.TryStandCurrentRowId(out RowId zeroAllocId);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(ok);
            Assert.Equal(firstId, zeroAllocId);
            Assert.Equal(0L, allocAfter - allocBefore);

            do
            {
                Assert.True(cur.TryStandCurrentRowId(out RowId rid));
                Assert.NotEqual(default, rid);
                ids.Add(rid);
                count++;
            }
            while (cur.MoveNext() == MoveOutcome.Moved);

            Assert.Equal(5, count);
            Assert.Equal(5, ids.Count);

            // At EOF -> returns false.
            Assert.True(cur.Eof);
            Assert.False(cur.TryStandCurrentRowId(out _));
        }

        // 2. Multi-table INNER JOIN: both source slots 0 and 1 yield non-default distinct RowIds.
        using (BoundSelect joinPlan = Prepare(db, "SELECT TAll.Id, TDec.Id FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY TAll.Id"))
        using (SelectCursor joinCur = Open(db, joinPlan))
        {
            Assert.True(joinCur.TryStandCurrentRowId(0, out RowId r0));
            Assert.True(joinCur.TryStandCurrentRowId(1, out RowId r1));
            Assert.NotEqual(default, r0);
            Assert.NotEqual(default, r1);
            Assert.NotEqual(r0, r1);
            Assert.False(joinCur.TryStandCurrentRowId(2, out _));
        }

        // 3. LEFT JOIN with NULL-extended right side: slot 0 succeeds, NULL-extended slot 1 returns false!
        using (BoundSelect leftPlan = Prepare(db, "SELECT TAll.Id, One.Id FROM TAll LEFT JOIN One ON TAll.Id = One.Id ORDER BY TAll.Id"))
        using (SelectCursor leftCur = Open(db, leftPlan))
        {
            // Row 0: TAll.Id = 1 matches One.Id = 1 -> both slots have RowId.
            Assert.True(leftCur.TryStandCurrentRowId(0, out RowId matchedLeft));
            Assert.True(leftCur.TryStandCurrentRowId(1, out RowId matchedRight));
            Assert.NotEqual(default, matchedLeft);
            Assert.NotEqual(default, matchedRight);

            // Row 1: TAll.Id = 2 has no match in One -> slot 0 true, slot 1 false!
            Assert.Equal(MoveOutcome.Moved, leftCur.MoveNext());
            Assert.True(leftCur.TryStandCurrentRowId(0, out RowId unmatchedLeft));
            Assert.NotEqual(default, unmatchedLeft);
            Assert.False(leftCur.TryStandCurrentRowId(1, out RowId unmatchedRight));
            Assert.Equal(default, unmatchedRight);
        }

        // 4. Non-base-table shapes (Aggregate, UNION, Crosstab, Derived table, FROM-less scalar, empty) -> false!
        foreach (string nonBaseSql in new[]
        {
            "SELECT Count(*) AS C FROM TAll",
            "SELECT Id FROM TAll UNION ALL SELECT Id FROM One",
            "TRANSFORM Count(Id) SELECT 1 AS G FROM TAll GROUP BY 1 PIVOT Id",
            "SELECT Id FROM (SELECT Id FROM TAll) AS d",
            "SELECT 1 AS V",
            "SELECT Id FROM TAll WHERE Id = 999",
        })
        {
            using BoundSelect plan = Prepare(db, nonBaseSql);
            using SelectCursor cur = Open(db, plan);
            Assert.False(cur.TryStandCurrentRowId(out RowId rid), nonBaseSql);
            Assert.Equal(default, rid);
        }

        // 5. Disposed cursor -> returns false cleanly (no throw).
        using BoundSelect dispPlan = Prepare(db, "SELECT Id FROM TAll");
        SelectCursor dispCur = Open(db, dispPlan);
        Assert.True(dispCur.TryStandCurrentRowId(out _));
        dispCur.Dispose();
        Assert.False(dispCur.TryStandCurrentRowId(out RowId dispId));
        Assert.Equal(default, dispId);
    }

    [Fact]
    public void Gate4_B1_TryStandCurrentRowId_succeeds_on_CoveringIndexScanOp_with_exact_RowId_zero_decoded_bytes_and_zero_allocations()
    {
        SqlFixture db = OpenAccdb();

        // Collect ground-truth RowIds from a full non-covering scan (Id + CTxt forces base RowReader).
        var expectedRowIds = new List<RowId>();
        using (BoundSelect fullPlan = Prepare(db, "SELECT Id, CTxt FROM TAll ORDER BY Id"))
        using (SelectCursor fullCur = Open(db, fullPlan, ResultKind.Snapshot))
        {
            Assert.False(fullCur.ExecutedCoveringIndexScan);
            for (MoveOutcome m = fullCur.MoveFirst(); m == MoveOutcome.Moved; m = fullCur.MoveNext())
            {
                Assert.True(fullCur.TryStandCurrentRowId(out RowId expectedRid));
                expectedRowIds.Add(expectedRid);
            }
        }
        Assert.Equal(5, expectedRowIds.Count);

        // Covering PK index scan (SELECT Id FROM TAll ORDER BY Id): _readers[0] is null, ExecutedCoveringIndexScan is true!
        using BoundSelect covPlan = Prepare(db, "SELECT Id FROM TAll ORDER BY Id");
        using SelectCursor covCur = Open(db, covPlan, ResultKind.Snapshot);
        Assert.True(covCur.ExecutedCoveringIndexScan);

        int rootOpId = covCur.InstalledPhysicalPlan!.Root.OperatorId;
        long rootDecodedBefore = covCur.CaptureInstalledPlanDiagnostic().OperatorCounters[rootOpId].BytesDecoded;

        // Warm up JIT before measuring per-call allocations.
        Assert.True(covCur.TryStandCurrentRowId(out RowId warmId));
        Assert.Equal(expectedRowIds[0], warmId);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        bool ok = covCur.TryStandCurrentRowId(out RowId zeroAllocId);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ok);
        Assert.Equal(expectedRowIds[0], zeroAllocId);
        Assert.Equal(0L, allocAfter - allocBefore);

        var actualRowIds = new List<RowId>();
        for (MoveOutcome m = covCur.MoveFirst(); m == MoveOutcome.Moved; m = covCur.MoveNext())
        {
            Assert.True(covCur.TryStandCurrentRowId(out RowId rid));
            actualRowIds.Add(rid);
        }
        Assert.Equal(expectedRowIds, actualRowIds);

        long rootDecodedAfter = covCur.CaptureInstalledPlanDiagnostic().OperatorCounters[rootOpId].BytesDecoded;
        Assert.Equal(0L, rootDecodedAfter - rootDecodedBefore);
        Assert.Equal(0L, rootDecodedAfter);
    }
}
