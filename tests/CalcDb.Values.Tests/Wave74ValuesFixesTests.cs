using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Regression tests for BUG-CRB-130 (ScalarFormat LCID normalization & explicit-locale refusal,
/// ScalarKernel boolean runtime-tag / dual-boolean / finite out-of-decimal-range comparisons,
/// OwnedVariant guards, ExpressionContext isolated/atomic RndState, and StandIns null-pointer & BSTR->BSTR guards).
/// </summary>
public sealed class Wave74ValuesFixesTests
{
    private static readonly ExpressionContext GeneralCtx =
        new(7177, TextCompareMode.Database, new DatabaseCollation(SortDescriptors.General, "1033/1"));

    private static NativeVariant BoolLit(bool v) => new() { Vt = (ushort)VarType.I2, Int64 = v ? (ushort)0xFFFF : 0 };
    private static NativeVariant YesNo(bool v) => new() { Vt = (ushort)VarType.Bool, Int64 = v ? (ushort)0xFFFF : 0 };
    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
    private static NativeVariant R4(float v) => new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(v) };
    private static NativeVariant R8(double v) => new() { Vt = (ushort)VarType.R8, Double = v };
    private static NativeVariant Dec(decimal v) => OwnedVariant.DecimalCell(DecimalValue.FromDecimal(v));

    [Fact]
    public unsafe void ScalarFormat_normalizes_zero_lcid_and_refuses_mismatched_explicit_format_lcid()
    {
        // StrConv with requestedLcid=0 and defaultLcid=0 normalizes to user default LCID instead of failing on LCID 0.
        using OwnedVariant text = OwnedVariant.FromText("hello world");
        ScalarOutcome upper = ScalarFormat.StrConv(default, text.Pointer->Pointer, 1, requestedLcid: 0, defaultLcid: 0);
        try
        {
            Assert.True(upper.Succeeded);
            Assert.Equal("HELLO WORLD", Bstrs.Chars(upper.Value.Pointer).ToString());
        }
        finally
        {
            upper.Clear();
        }

        // TryMapCase with lcid=0 normalizes to user default LCID instead of failing LCMapStringW(0, ...).
        Assert.True(ScalarFormat.TryMapCase("straße äöü", upper: true, lcid: 0, out nint mapped));
        try
        {
            Assert.Equal("STRAßE ÄÖÜ", Bstrs.Chars(mapped).ToString());
        }
        finally
        {
            OleAut.SysFreeString(mapped);
        }

        // GetAnsiCodePage normalizes lcid=0 via ResolveEffectiveLcid: matches explicit user default LCID.
        uint userLcid = OleAut.GetUserDefaultLCID();
        bool zeroChr = ScalarFormat.TryChrCp1252(128, lcid: 0, out char chZero);
        bool userChr = ScalarFormat.TryChrCp1252(128, lcid: userLcid, out char chUser);
        Assert.Equal(userChr, zeroChr);
        Assert.Equal(chUser, chZero);

        // Format*/WeekdayName/MonthName accept lcid=0 and userLcid, and refuse an unsupported/mismatched explicit LCID honestly.
        // Off Windows, StandIns resolves lcid=0 to 1033 and profiles common Western LCIDs (including 1031), so use unprofiled 0x0411 (ja-JP).
        uint mismatchedLcid = OperatingSystem.IsWindows()
            ? (userLcid == 1031u ? 1033u : 1031u)
            : 0x0411u;
        NativeVariant num = I4(1234);

        ScalarOutcome okFmt = ScalarFormat.Format(default, num, "0.00", 1, 1, lcid: userLcid);
        try
        {
            Assert.True(okFmt.Succeeded);
        }
        finally
        {
            okFmt.Clear();
        }

        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.Format(default, num, "0.00", 1, 1, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.FormatNumber(default, num, 2, -2, -2, -2, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.FormatCurrency(default, num, 2, -2, -2, -2, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.FormatPercent(default, num, 2, -2, -2, -2, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.FormatDateTime(default, new NativeVariant { Vt = (ushort)VarType.Date, Double = 45000.0 }, 0, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.WeekdayName(default, 1, false, 1, lcid: mismatchedLcid).Failure.Case);
        Assert.Equal(NotModelledCase.FormatLocale, ScalarFormat.MonthName(default, 1, false, lcid: mismatchedLcid).Failure.Case);
    }

    [Fact]
    public unsafe void ScalarKernel_refuses_mismatched_boolean_runtime_tags_and_parameter_or_derived_boolean_pairs()
    {
        using OwnedVariant str = OwnedVariant.FromText("abc");
        NativeVariant badI4 = I4(1), badR8 = R8(1.5), badI2 = BoolLit(true);

        // Runtime non-Bool with Field(VarType.Bool) refuses as NotModelledCase.BooleanComparison instead of reading garbage bits.
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 1, OperandContract.Field(VarType.Bool), OperandContract.Literal), *str.Pointer, I4(0), GeneralCtx).Failure.Case);
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 2, OperandContract.Field(VarType.Bool), OperandContract.Literal), badI4, I4(1), GeneralCtx).Failure.Case);
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 3, OperandContract.Field(VarType.Bool), OperandContract.Literal), badI2, I4(-1), GeneralCtx).Failure.Case);

        // Runtime non-Bool/non-I2 with BooleanLiteral / BooleanExpression refuses cleanly.
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 4, OperandContract.BooleanLiteral, OperandContract.Literal), *str.Pointer, I4(0), GeneralCtx).Failure.Case);
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 5, OperandContract.BooleanExpression, OperandContract.Literal), badR8, I4(1), GeneralCtx).Failure.Case);

        // Recorded equality of Bit parameter against stored YESNO / Boolean literal admits (r-oledb-odbc, r-q75),
        // while unrecorded Parameter/Derived boolean pairs and non-Bool runtime tags on Parameter refuse by name.
        NativeVariant yt = YesNo(true);
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 6, OperandContract.Parameter(VarType.Bool), OperandContract.BooleanLiteral), yt, BoolLit(true), GeneralCtx).Value.Int64);
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 7, OperandContract.Field(VarType.Bool), OperandContract.Parameter(VarType.Bool)), yt, yt, GeneralCtx).Value.Int64);
        Assert.Equal(
            NotModelledCase.BooleanComparison,
            ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 8, OperandContract.Parameter(VarType.Bool), OperandContract.BooleanLiteral), *str.Pointer, BoolLit(true), GeneralCtx).Failure.Case);
        // evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb} (bp_lt_fld, bp_eq_pb, bd_bool):
        // Bit parameter and derived Boolean pairs compare numerically (-1 < 0 is -1, -1 = -1 is -1).
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Less, 9, OperandContract.Parameter(VarType.Bool), OperandContract.BooleanLiteral), yt, BoolLit(false), GeneralCtx).Value.Int64);
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 10, OperandContract.Parameter(VarType.Bool), OperandContract.Parameter(VarType.Bool)), yt, yt, GeneralCtx).Value.Int64);
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 11, OperandContract.Derived(VarType.Bool), OperandContract.Field(VarType.Bool)), yt, yt, GeneralCtx).Value.Int64);
        Assert.Equal(
            -1,
            (short)ScalarKernel.Apply(ScalarDescriptor.Binary(ScalarOperation.Equal, 12, OperandContract.Parameter(VarType.Bool), OperandContract.Derived(VarType.Bool)), yt, yt, GeneralCtx).Value.Int64);
    }

    [Fact]
    public void ScalarKernel_NumericOrder_matches_r86_float_vs_decimal_rules_and_refuses_nonfinite_floats()
    {
        // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 57..70)
        // and evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 call 195):
        // In-range Single/Double convert via VarDecFromR4/VarDecFromR8 (7/15 sig digits, |x| < 0.5E-28 -> 0) and
        // compare as Decimal; Decimal overflow falls back to VarR8FromDec and compares as Double; non-finite stays refused.
        NativeVariant dZero = Dec(0.0m);
        NativeVariant dOne = Dec(1.0m);
        NativeVariant dVal = Dec(42.5m);
        NativeVariant dMax = Dec(decimal.MaxValue);
        NativeVariant dMaxM1 = Dec(decimal.MaxValue - 1m);
        NativeVariant inRangeR8 = R8(100.0);
        NativeVariant posBigR8 = R8(1e30);
        NativeVariant negBigR8 = R8(-1e30);
        NativeVariant posBigR4 = R4(1e30f);

        ScalarDescriptor gt = ScalarDescriptor.Binary(ScalarOperation.Greater, 1, OperandContract.Literal, OperandContract.Literal);
        ScalarDescriptor lt = ScalarDescriptor.Binary(ScalarOperation.Less, 2, OperandContract.Literal, OperandContract.Literal);
        ScalarDescriptor eq = ScalarDescriptor.Binary(ScalarOperation.Equal, 3, OperandContract.Literal, OperandContract.Literal);

        // In-range Double/Single vs Decimal (VarDecFromR8 / VarDecFromR4).
        Assert.Equal(-1, (short)ScalarKernel.Apply(gt, inRangeR8, dVal, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(lt, dVal, inRangeR8, GeneralCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(eq, R8(Math.Atan(1.0) * 4.0), Dec(3.141592653589793m), GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(lt, R8(Math.Atan(1.0) * 4.0), Dec(3.141592653589793m), GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R8(3.141592653589793), Dec(3.14159265358979m), GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R8(1e-29), dZero, GeneralCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(gt, R8(1e-29), dZero, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(gt, R8(1e-28), dZero, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(lt, R8(7.92281625142643e28), dMax, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R4(0.1f), Dec(0.1m), GeneralCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(gt, R4(0.1f), Dec(0.1m), GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R4(1.2345678f), Dec(1.234568m), GeneralCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(eq, R4(1.2345678f), Dec(1.2345678m), GeneralCtx).Value.Int64);

        // Out-of-Decimal-range finite floats fall back to VarR8FromDec and compare as Double (calls 65..70).
        Assert.Equal(-1, (short)ScalarKernel.Apply(gt, posBigR8, dVal, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(lt, dVal, posBigR8, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(lt, negBigR8, dVal, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(gt, R8(1e308), dOne, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(gt, posBigR4, dMax, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R8((double)decimal.MaxValue), dMax, GeneralCtx).Value.Int64);
        Assert.Equal(-1, (short)ScalarKernel.Apply(eq, R8((double)decimal.MaxValue), dMaxM1, GeneralCtx).Value.Int64);
        Assert.Equal(0, (short)ScalarKernel.Apply(gt, R8((double)decimal.MaxValue), dMaxM1, GeneralCtx).Value.Int64);

        // Non-finite floats (NaN, +/-Infinity) against Decimal remain refused by name (unprobed).
        foreach ((ScalarDescriptor op, NativeVariant a, NativeVariant b) in new[]
        {
            (eq, R8(double.NaN), dOne),
            (gt, dOne, R8(double.NaN)),
            (gt, R8(double.PositiveInfinity), dOne),
            (lt, R8(double.NegativeInfinity), dOne),
            (eq, R4(float.NaN), dOne),
            (gt, R4(float.PositiveInfinity), dOne),
            (lt, dOne, R4(float.NegativeInfinity)),
        })
        {
            ScalarOutcome outcome = ScalarKernel.Apply(op, a, b, GeneralCtx);
            Assert.False(outcome.Succeeded);
            Assert.Equal(NotModelledCase.FloatingAgainstDecimalCompare, outcome.Failure.Case);
        }
    }

    [Fact]
    public void OwnedVariant_validates_TakeArray_element_type_guards_CleanupPending_TransferBstr_and_clears_MoveTo_CleanupFailure()
    {
        // TakeArray rejects modifier flags and Empty/Null element types.
        Assert.Throws<ArgumentException>(() => OwnedVariant.TakeArray(0, VarType.Empty));
        Assert.Throws<ArgumentException>(() => OwnedVariant.TakeArray(0, VarType.Null));
        Assert.Throws<ArgumentException>(() => OwnedVariant.TakeArray(0, VarType.Array | VarType.I4));
        Assert.Throws<ArgumentException>(() => OwnedVariant.TakeArray(0, VarType.ByRef | VarType.UI1));

        // TransferBstr refuses CleanupPending state, and MoveTo clears stale CleanupFailure on destination.
        nint psa = SafeArrays.Create(VarType.I4, (0, 2));
        using OwnedVariant locked = OwnedVariant.TakeArray(psa, VarType.I4);
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(psa));
        try
        {
            Assert.NotEqual(OleAut.S_OK, locked.Clear());
            Assert.Equal(OwnershipState.CleanupPending, locked.State);
            Assert.NotNull(locked.CleanupFailure);

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => locked.TransferBstr());
            Assert.Contains("cleanup failed", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(psa));
        }

        // Once settled, MoveTo into destination ensures CleanupFailure is cleared.
        Assert.Equal(OleAut.S_OK, locked.Clear());
        Assert.Equal(OwnershipState.Empty, locked.State);
        using OwnedVariant src = OwnedVariant.FromInt32(99);
        src.MoveTo(locked);
        Assert.Equal(OwnershipState.Owned, locked.State);
        Assert.Null(locked.CleanupFailure);
        Assert.Equal(99, locked.AsInt32());
    }

    [Fact]
    public async Task ExpressionContext_isolates_Folding_RndState_and_advances_NextRndState_atomically()
    {
        var ctx = new ExpressionContext(1033, TextCompareMode.Binary);
        uint initial = ctx.GetRndState();
        Assert.Equal(0x50000u, initial);

        // Mutating Folding's Rnd state must never affect parent context's Rnd state.
        ExpressionContext folding = ctx.Folding;
        Assert.True(folding.FoldsAtOpen);
        uint foldNext = folding.NextRndState();
        Assert.NotEqual(initial, foldNext);
        Assert.Equal(initial, ctx.GetRndState());
        folding.SetRndState(0x12345u);
        Assert.Equal(initial, ctx.GetRndState());

        // Concurrent NextRndState calls advance atomically with exact final state after N total steps.
        const int workers = 4;
        const int stepsPerWorker = 500;
        Task[] tasks = Enumerable.Range(0, workers)
            .Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < stepsPerWorker; i++)
                {
                    ctx.NextRndState();
                }
            }))
            .ToArray();
        await Task.WhenAll(tasks);

        uint expected = initial;
        for (int i = 0; i < workers * stepsPerWorker; i++)
        {
            expected = (uint)(((ulong)expected * 1140671485UL + 12820163UL) & 0xFFFFFFUL);
        }
        Assert.Equal(expected, ctx.GetRndState());
    }

    [Fact]
    public unsafe void StandIns_guard_null_pointers_with_E_INVALIDARG_and_support_Bstr_to_Bstr_change_type()
    {
        OleAutTable stand = StandIns.Table;
        NativeVariant dummy = default;
        OleUDate udate = default;

        // Null-pointer guards must return E_INVALIDARG (and VariantInit(null) must be a no-op).
        stand.VariantInit(null);
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantClear(null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopy(null, &dummy));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopy(&dummy, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(null, &dummy));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(&dummy, null));

        var nullByRef = new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = 0 };
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(&dummy, &nullByRef));

        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantChangeTypeEx(null, &dummy, 0, 0, (ushort)VarType.I4));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantChangeTypeEx(&dummy, null, 0, 0, (ushort)VarType.I4));
        Assert.Equal(OleAut.E_INVALIDARG, stand.CreateErrorInfo(null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.CreateTypeLib2(0, null, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.LoadTypeLibEx(null, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarFormat(&dummy, null, 1, 1, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarFormatNumber(&dummy, -1, -2, -2, -2, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarFormatDateTime(&dummy, 0, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarWeekdayName(1, 0, 1, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarMonthName(1, 0, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarUdateFromDate(0, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarDateFromUdate(null, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarDateFromUdate(&udate, 0, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VarDateFromStr(null, 0, 0, null));

        // VT_BSTR -> VT_BSTR via CopyBstr (distinct dest/src, in-place dest==src, and null BSTR).
        byte[] raw = [(byte)'A', 0, (byte)'B', 0, 0xFF]; // odd byte count preserved
        nint bstr;
        fixed (byte* p = raw)
        {
            bstr = stand.SysAllocStringByteLen(p, (uint)raw.Length);
        }
        var src = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
        NativeVariant dst = default;
        try
        {
            Assert.Equal(OleAut.S_OK, stand.VariantChangeTypeEx(&dst, &src, 0, 0, (ushort)VarType.Bstr));
            Assert.Equal((ushort)VarType.Bstr, dst.Vt);
            Assert.NotEqual(src.Pointer, dst.Pointer);
            Assert.Equal((uint)raw.Length, stand.SysStringByteLen(dst.Pointer));
            Assert.Equal(raw, new ReadOnlySpan<byte>((void*)dst.Pointer, raw.Length).ToArray());

            // In-place dest == src succeeds without corrupting payload.
            nint before = dst.Pointer;
            Assert.Equal(OleAut.S_OK, stand.VariantChangeTypeEx(&dst, &dst, 0, 0, (ushort)VarType.Bstr));
            Assert.Equal((ushort)VarType.Bstr, dst.Vt);
            Assert.NotEqual(before, dst.Pointer);
            Assert.Equal(raw, new ReadOnlySpan<byte>((void*)dst.Pointer, raw.Length).ToArray());

            // Null BSTR -> Null BSTR.
            var nullSrc = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = 0 };
            NativeVariant nullDst = default;
            Assert.Equal(OleAut.S_OK, stand.VariantChangeTypeEx(&nullDst, &nullSrc, 0, 0, (ushort)VarType.Bstr));
            Assert.Equal((ushort)VarType.Bstr, nullDst.Vt);
            Assert.Equal(0, nullDst.Pointer);
        }
        finally
        {
            _ = stand.VariantClear(&src);
            _ = stand.VariantClear(&dst);
        }
    }
}
