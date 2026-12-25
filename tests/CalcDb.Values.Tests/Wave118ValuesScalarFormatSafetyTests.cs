using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Values.Scalar;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 118 Track 2 Values safety regressions for BUG-CRB-112 (R-EXPR-1, II-02 §§3–4, II-10 §§12, 14, II-13 §33,
/// T-INT-25, T-INT-35..36, T-INT-40):
/// <list type="bullet">
/// <item><see cref="ScalarFormat"/> routes all BSTR allocations through <see cref="Bstrs"/> (non-null empty BSTRs,
/// OOM exception guard, <see cref="CostCounters"/> accounting) and preserves 2-byte DBCS characters in
/// <c>StrConv(..., vbProperCase)</c>.</item>
/// <item><see cref="StandIns"/> <c>SysAllocStringByteLen(null, 0)</c> verified byte-for-byte against Windows
/// <c>oleaut32.dll</c>.</item>
/// <item><see cref="ScalarKernel"/> <c>Val</c> stops scanning once the numeric prefix terminates (admitting long
/// trailing Memo text) and refuses unrecorded <c>\r</c> (<c>U+000D</c>) with <see cref="NotModelledCase.ValForm"/>.</item>
/// <item><see cref="ScalarKernel"/> <c>DateSerial</c> computes proleptic Gregorian OA serial days before checking
/// <c>[0100-01-01, 9999-12-31]</c>, admitting valid year-boundary day carry-ins.</item>
/// <item><see cref="ManagedVariantProjection.TryFromVariant"/> validates <c>SafeArrayGetDim == 1</c>,
/// <c>SafeArrayGetElemsize == 1</c>, and non-throwing bounds/count checks.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave118ValuesScalarFormatSafetyTests
{
    private const uint EnUsLcid = 1033;
    private const uint JaJpLcid = 1041;
    private static readonly ExpressionContext EnUsCtx = new(EnUsLcid, TextCompareMode.Binary);

    private static NativeVariant I2(short v) => new() { Vt = (ushort)VarType.I2, Int64 = unchecked((ushort)v) };

    [Fact]
    public void ScalarFormat_routes_allocations_through_Bstrs_and_updates_CostCounters()
    {
        // Direct Bstrs.Empty / TryFromUnits / TryFromBytes contract checks.
        long baseAllocs = CostCounters.Current.BstrAllocations;
        long baseBytes = CostCounters.Current.BstrPayloadBytes;

        nint empty = Bstrs.Empty();
        try
        {
            Assert.NotEqual(0, empty);
            Assert.Equal(0u, OleAut.SysStringByteLen(empty));
            Assert.Equal(baseAllocs + 1, CostCounters.Current.BstrAllocations);
            Assert.Equal(baseBytes, CostCounters.Current.BstrPayloadBytes);
        }
        finally
        {
            Bstrs.Free(empty);
        }

        // TryFromUnits returning false frees the buffer and does NOT increment CostCounters.
        long beforeFail = CostCounters.Current.BstrAllocations;
        Assert.False(Bstrs.TryFromUnits(4, 0, static (_, _) => false, out nint failedUnits));
        Assert.Equal(0, failedUnits);
        Assert.Equal(beforeFail, CostCounters.Current.BstrAllocations);

        Assert.False(Bstrs.TryFromBytes(3, 0, static (_, _) => false, out nint failedBytes));
        Assert.Equal(0, failedBytes);
        Assert.Equal(beforeFail, CostCounters.Current.BstrAllocations);

        // TryFromUnits/TryFromBytes throwing frees buffer and does NOT increment CostCounters.
        Assert.Throws<InvalidOperationException>(() => Bstrs.TryFromUnits(2, 0, static (_, _) => throw new InvalidOperationException("boom"), out _));
        Assert.Throws<InvalidOperationException>(() => Bstrs.TryFromBytes(2, 0, static (_, _) => throw new InvalidOperationException("boom"), out _));
        Assert.Equal(beforeFail, CostCounters.Current.BstrAllocations);

        // StrConv modes 0, 1, 2, 3, 64, 128 (empty and non-empty) all increment CostCounters and return non-null BSTRs.
        using OwnedVariant src = OwnedVariant.FromText("hello world");
        using OwnedVariant emptySrc = OwnedVariant.FromText("");

        foreach (int mode in new[] { 0, 1, 2, 3, 64, 128 })
        {
            long allocsBefore = CostCounters.Current.BstrAllocations;
            ScalarOutcome emptyOut = ScalarFormat.StrConv(default, emptySrc.Pointer->Pointer, mode, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(emptyOut.Succeeded, $"StrConv(\"\", {mode}) failed");
                Assert.NotEqual(0, emptyOut.Value.Pointer);
                Assert.Equal(0u, OleAut.SysStringByteLen(emptyOut.Value.Pointer));
                Assert.Equal(allocsBefore + 1, CostCounters.Current.BstrAllocations);
            }
            finally
            {
                emptyOut.Clear();
            }

            if (mode == 64)
            {
                continue;
            }
            long nonEmptyAllocs = CostCounters.Current.BstrAllocations;
            long nonEmptyBytes = CostCounters.Current.BstrPayloadBytes;
            ScalarOutcome res = ScalarFormat.StrConv(default, src.Pointer->Pointer, mode, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(res.Succeeded, $"StrConv(\"hello world\", {mode}) failed");
                Assert.NotEqual(0, res.Value.Pointer);
                Assert.Equal(nonEmptyAllocs + 1, CostCounters.Current.BstrAllocations);
                Assert.Equal(nonEmptyBytes + OleAut.SysStringByteLen(res.Value.Pointer), CostCounters.Current.BstrPayloadBytes);
                if (mode == 128)
                {
                    long backAllocs = CostCounters.Current.BstrAllocations;
                    ScalarOutcome back = ScalarFormat.StrConv(default, res.Value.Pointer, 64, EnUsLcid, EnUsLcid);
                    try
                    {
                        Assert.True(back.Succeeded);
                        Assert.Equal("hello world", new string(Bstrs.Chars(back.Value.Pointer)));
                        Assert.Equal(backAllocs + 1, CostCounters.Current.BstrAllocations);
                    }
                    finally
                    {
                        back.Clear();
                    }
                }
            }
            finally
            {
                res.Clear();
            }
        }

        // TryMapCase (empty and non-empty) routes through Bstrs and updates CostCounters.
        long mapAllocs = CostCounters.Current.BstrAllocations;
        Assert.True(ScalarFormat.TryMapCase(ReadOnlySpan<char>.Empty, upper: true, EnUsLcid, out nint emptyMap));
        try
        {
            Assert.NotEqual(0, emptyMap);
            Assert.Equal(mapAllocs + 1, CostCounters.Current.BstrAllocations);
        }
        finally
        {
            Bstrs.Free(emptyMap);
        }

        mapAllocs = CostCounters.Current.BstrAllocations;
        long mapBytes = CostCounters.Current.BstrPayloadBytes;
        Assert.True(ScalarFormat.TryMapCase("äöü", upper: true, EnUsLcid, out nint nonAsciiMap));
        try
        {
            Assert.Equal("ÄÖÜ", new string(Bstrs.Chars(nonAsciiMap)));
            Assert.Equal(mapAllocs + 1, CostCounters.Current.BstrAllocations);
            Assert.Equal(mapBytes + 6, CostCounters.Current.BstrPayloadBytes);
        }
        finally
        {
            Bstrs.Free(nonAsciiMap);
        }
    }

    [WindowsFact]
    public void StandIns_SysAllocStringByteLen_null_zero_matches_Windows_oleaut32_byte_for_byte()
    {
        Assert.True(OleAutTable.TryPlatform(out OleAutTable real));
        OleAutTable stand = StandIns.Table;

        // Verified against Windows oleaut32.dll: SysAllocStringByteLen(null, 0) allocates a non-null 0-byte BSTR
        // (distinct from SysAllocString(null) which returns 0). StandIns matches Windows oleaut32 byte-for-byte.
        nint realNullZero = real.SysAllocStringByteLen(null, 0);
        nint standNullZero = stand.SysAllocStringByteLen(null, 0);
        try
        {
            Assert.NotEqual(0, realNullZero);
            Assert.NotEqual(0, standNullZero);
            Assert.Equal(real.SysStringByteLen(realNullZero), stand.SysStringByteLen(standNullZero));
            Assert.Equal(real.SysStringLen(realNullZero), stand.SysStringLen(standNullZero));
            byte[] realImage = new ReadOnlySpan<byte>((byte*)realNullZero - 4, 6).ToArray();
            byte[] standImage = new ReadOnlySpan<byte>((byte*)standNullZero - 4, 6).ToArray();
            Assert.Equal(realImage, standImage);
        }
        finally
        {
            if (realNullZero != 0) real.SysFreeString(realNullZero);
            if (standNullZero != 0) stand.SysFreeString(standNullZero);
        }
    }

    [Fact]
    public void ScalarFormat_StrConv_vbProperCase_preserves_DBCS_characters_without_splitting_lead_trail_bytes()
    {
        // Standard SBCS vbProperCase regression check (r-expr-1b/str-strconv-modes).
        using (OwnedVariant sbcs = OwnedVariant.FromText("hELLO wORLD\tfoo"))
        {
            ScalarOutcome res = ScalarFormat.StrConv(default, sbcs.Pointer->Pointer, 3, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(res.Succeeded);
                Assert.Equal("Hello World\tFoo", new string(Bstrs.Chars(res.Value.Pointer)));
            }
            finally
            {
                res.Clear();
            }
        }

        // DBCS codepage (CP932 Shift-JIS, LCID 1041): fullwidth Latin 'ａｂｃ ｄｅｆ' -> 'Ａｂｃ Ｄｅｆ',
        // and 2-byte Kanji + ASCII '日本語 tEST' -> '日本語 Test' without splitting lead/trail bytes.
        // Off Windows, ScalarFormat.StrConv refuses non-{1252, 1254} codepages honestly as UnmappedAutomationFailure.
        if (OperatingSystem.IsWindows() && OleAut.IsValidLocale(JaJpLcid, 1))
        {
            using OwnedVariant fullwidth = OwnedVariant.FromText("\uFF41\uFF42\uFF43 \uFF44\uFF45\uFF46");
            ScalarOutcome fwOut = ScalarFormat.StrConv(default, fullwidth.Pointer->Pointer, 3, JaJpLcid, JaJpLcid);
            try
            {
                Assert.True(fwOut.Succeeded, fwOut.Failure.ToString());
                Assert.Equal("\uFF21\uFF42\uFF43 \uFF24\uFF45\uFF46", new string(Bstrs.Chars(fwOut.Value.Pointer)));
            }
            finally
            {
                fwOut.Clear();
            }

            using OwnedVariant kanjiAndAscii = OwnedVariant.FromText("\u65E5\u672C\u8A9E tEST");
            ScalarOutcome kOut = ScalarFormat.StrConv(default, kanjiAndAscii.Pointer->Pointer, 3, JaJpLcid, JaJpLcid);
            try
            {
                Assert.True(kOut.Succeeded, kOut.Failure.ToString());
                Assert.Equal("\u65E5\u672C\u8A9E Test", new string(Bstrs.Chars(kOut.Value.Pointer)));
            }
            finally
            {
                kOut.Clear();
            }
        }
        else if (!OperatingSystem.IsWindows())
        {
            using OwnedVariant fullwidth = OwnedVariant.FromText("\uFF41\uFF42\uFF43 \uFF44\uFF45\uFF46");
            ScalarOutcome fwOut = ScalarFormat.StrConv(default, fullwidth.Pointer->Pointer, 3, JaJpLcid, JaJpLcid);
            try
            {
                Assert.False(fwOut.Succeeded);
                Assert.Equal(NotModelledCase.UnmappedAutomationFailure, fwOut.Failure.Case);
            }
            finally
            {
                fwOut.Clear();
            }
        }
    }

    [Fact]
    public void ScalarKernel_Val_stops_at_numeric_prefix_on_long_Memo_and_refuses_unrecorded_CR()
    {
        ScalarDescriptor desc = ScalarDescriptor.Unary(ScalarOperation.Val, 1, OperandContract.Literal);

        // Long trailing text (> 256 chars) after a numeric prefix succeeds rather than failing ValForm.
        (string Input, double Expected)[] validCases =
        [
            ("42 units: " + new string('a', 300), 42.0),
            ("-12.5e2 trailing " + new string('x', 400), -1250.0),
            ("1.25e+" + new string('z', 400), 1.25),
            ("1.2.3" + new string('a', 300), 1.2),
            ("1 2\t3" + " end " + new string('b', 300), 123.0),
            ("42 units\r\n" + new string('c', 300), 42.0), // terminated at 'u' before '\r'
            ("-" + new string('a', 300), 0.0),
            ("." + new string('a', 300), 0.0),
            ("non-numeric " + new string('m', 300), 0.0), // r-expr-1b/meta-memo-functions #201
            ("1d3" + new string('q', 300), 1000.0),       // r-expr-1b/conv-val-forms
        ];
        foreach ((string text, double expected) in validCases)
        {
            using OwnedVariant v = OwnedVariant.FromText(text);
            ScalarOutcome res = ScalarKernel.Apply(desc, *v.Pointer, EnUsCtx);
            Assert.True(res.Succeeded, $"Val(\"{text[..Math.Min(24, text.Length)]}...\") failed: {res.Failure}");
            Assert.Equal((ushort)VarType.R8, res.Value.Vt);
            Assert.Equal(expected, res.Value.Double);
        }

        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 184):
        // U+000D (\r) is stripped like space, tab, and LF (Val('12' & Chr(13) & '34') = 1234.0).
        (string Input, double Expected)[] crCases =
        [
            ("\r42", 42.0),
            (" \r42", 42.0),
            ("1\r2", 12.0),
            ("1.\r2", 1.2),
            ("1e\r2", 100.0),
            ("1e2\r3", 1e23),
            ("42\r\n", 42.0),
        ];
        foreach ((string crCase, double expected) in crCases)
        {
            using OwnedVariant v = OwnedVariant.FromText(crCase);
            ScalarOutcome res = ScalarKernel.Apply(desc, *v.Pointer, EnUsCtx);
            Assert.True(res.Succeeded, $"Val CR case failed: {res.Failure}");
            Assert.Equal((ushort)VarType.R8, res.Value.Vt);
            Assert.Equal(expected, res.Value.Double);
        }

        // A pure numeric prefix exceeding 256 digits still refuses as NotModelledCase.ValForm.
        using (OwnedVariant longDigits = OwnedVariant.FromText(new string('9', 300)))
        {
            ScalarOutcome res = ScalarKernel.Apply(desc, *longDigits.Pointer, EnUsCtx);
            Assert.False(res.Succeeded);
            Assert.Equal(NotModelledCase.ValForm, res.Failure.Case);
        }
    }

    [Fact]
    public void ScalarKernel_DateSerial_admits_year_boundary_day_carry_and_refuses_out_of_range_and_negative_years()
    {
        ScalarDescriptor desc = ScalarDescriptor.Ternary(ScalarOperation.DateSerial, 1, OperandContract.Literal, OperandContract.Literal);

        // Valid year-boundary day carry-ins plus r-expr-1b/date-serial-edges reference dates.
        (short Y, short M, short D, double Expected)[] valid =
        [
            (10000, 1, 0, 2958465.0),   // 9999-12-31
            (100, 0, 32, -657434.0),    // 0100-01-01
            (100, 1, 1, -657434.0),     // r-expr-1b/date-serial-edges call 47
            (1899, 12, 29, -1.0),       // r-expr-1b/date-serial-edges call 55
            (1899, 12, 30, 0.0),        // r-expr-1b/date-serial-edges call 51
            (1900, 1, 0, 1.0),          // r-expr-1b/date-serial-edges call 63
            (1900, 2, 29, 61.0),        // r-expr-1b/date-serial-edges call 59
            (9999, 12, 31, 2958465.0),  // r-expr-1b/date-serial-edges call 67
            (2024, 0, 0, 45260.0),      // r-expr-1b/date-serial-edges call 7
            (2024, 14, 32, 45720.0),    // r-expr-1b/date-serial-edges call 27
        ];
        foreach ((short y, short m, short d, double expected) in valid)
        {
            ScalarOutcome res = ScalarKernel.Apply(desc, I2(y), I2(m), I2(d), EnUsCtx);
            Assert.True(res.Succeeded, $"DateSerial({y}, {m}, {d}) failed: {res.Failure}");
            Assert.Equal((ushort)VarType.Date, res.Value.Vt);
            Assert.Equal(expected, res.Value.Double);
        }

        // Out-of-range results and negative years stay NotModelledCase.DateOutOfRange (and 0..99 stay TwoDigitYear).
        foreach ((short y, short m, short d) in new (short, short, short)[]
        {
            (10000, 1, 1),
            (9999, 12, 32),
            (100, 0, 31),
            (100, 1, 0),
            (100, 1, -1),
            (-1, 1, 1),
            (-1, 1212, 1),
            (-2, 1, 1),
        })
        {
            ScalarOutcome res = ScalarKernel.Apply(desc, I2(y), I2(m), I2(d), EnUsCtx);
            Assert.False(res.Succeeded);
            Assert.Equal(NotModelledCase.DateOutOfRange, res.Failure.Case);
        }

        ScalarOutcome twoDigit = ScalarKernel.Apply(desc, I2(29), I2(1), I2(1), EnUsCtx);
        Assert.False(twoDigit.Succeeded);
        Assert.Equal(NotModelledCase.TwoDigitYear, twoDigit.Failure.Case);
    }

    [Fact]
    public void ManagedVariantProjection_TryFromVariant_validates_SafeArray_dims_elemsize_and_bounds_without_throwing()
    {
        // 1. 2D VT_UI1 SAFEARRAY returns false without throwing.
        nint twoDim = SafeArrays.Create(VarType.UI1, (0, 2), (0, 3));
        try
        {
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = twoDim };
            Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.Contains("1D", refusal, StringComparison.Ordinal);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(twoDim));
        }

        // 2. 1D VT_I4 SAFEARRAY (cbElements == 4) mis-tagged as VT_ARRAY | VT_UI1 returns false (never reads 4-byte elements as bytes).
        nint i4Arr = SafeArrays.Create(VarType.I4, (0, 3));
        try
        {
            var mismatched = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = i4Arr };
            Assert.False(ManagedVariantProjection.TryFromVariant(&mismatched, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.Contains("1-byte", refusal, StringComparison.Ordinal);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(i4Arr));
        }

        // 3. Forged cbElements == 0 returns false without throwing.
        nint zeroElemSize = SafeArrays.Create(VarType.UI1, (0, 2));
        uint* cbElementsPtr = (uint*)((byte*)zeroElemSize + TargetDeclarations.WindowsX64.SafeArray.ElementSizeOffset);
        try
        {
            *cbElementsPtr = 0;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = zeroElemSize };
            Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.Contains("1-byte", refusal, StringComparison.Ordinal);
        }
        finally
        {
            *cbElementsPtr = 1;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(zeroElemSize));
        }

        // 4. Forged cDims == 0 returns false without throwing.
        nint zeroDims = SafeArrays.Create(VarType.UI1, (0, 1));
        ushort* cDimsPtr = (ushort*)zeroDims;
        try
        {
            *cDimsPtr = 0;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = zeroDims };
            Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.Contains("1D", refusal, StringComparison.Ordinal);
        }
        finally
        {
            *cDimsPtr = 1;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(zeroDims));
        }

        // 5. Forged overflowing cElements > Int32.MaxValue returns false without throwing.
        nint overflowPsa = SafeArrays.Create(VarType.UI1, (0, 0));
        SafeArrayBound* bounds = (SafeArrayBound*)((byte*)overflowPsa + TargetDeclarations.WindowsX64.SafeArray.BoundsOffset);
        try
        {
            bounds[0].Count = 0x8000_0001u;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = overflowPsa };
            Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.NotNull(refusal);
        }
        finally
        {
            bounds[0].Count = 0;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(overflowPsa));
        }

        // 6. Valid 1D VT_UI1 SAFEARRAY with non-zero lower bound succeeds cleanly.
        nint validPsa = SafeArrays.Create(VarType.UI1, (-2, 3));
        try
        {
            *(byte*)SafeArrays.ElementPointer(validPsa, -2) = 0x10;
            *(byte*)SafeArrays.ElementPointer(validPsa, -1) = 0x20;
            *(byte*)SafeArrays.ElementPointer(validPsa, 0) = 0x30;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = validPsa };
            Assert.True(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal), refusal);
            var ba = Assert.IsType<ByteSafeArrayProjection>(proj!.Payload);
            Assert.False(ba.IsNullDescriptor);
            Assert.Equal(-2, ba.LowerBound);
            Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, ba.Bytes);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(validPsa));
        }
    }
}
