using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;
using System.Runtime.Versioning;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 122 Track 2 (BUG-CRB-103): SAFEARRAY descriptor validation in <see cref="ValueCapture"/> / <see cref="SafeArrays"/>,
/// exact non-rounding 96-bit / scale-28 decimal parsing in <see cref="ScalarLiterals.TryNumber"/>,
/// <see cref="OwnedVariant.TryReadDecimal"/> scale/sign validation, full interval overlap in
/// <see cref="ByRefVariants.AreAliased"/>, and non-throwing <see cref="WindowsTextCollation.TryCompare"/>.
/// </summary>
public sealed unsafe class Wave122ValuesCaptureDecimalByRefTests
{
    private const uint EnUsLcid = 1033;

    // -------------------------------------------------------------------------
    // 1. ValueCapture & SafeArrays: cDims >= 1, stride, and VARTYPE validation
    // -------------------------------------------------------------------------

    [Fact]
    public void SafeArrays_and_ValueCapture_reject_zero_dim_stride_mismatch_and_vartype_mismatch()
    {
        // 1a. 0-dimension SAFEARRAY descriptor fails closed across Shape, TryGetShape, and ValueCapture.
        nint zeroDim = SafeArrays.Create(VarType.I4, (0, 1));
        ushort* cDimsPtr = (ushort*)zeroDim;
        try
        {
            *cDimsPtr = 0;
            Assert.Throws<ArgumentException>(() => SafeArrays.Shape(zeroDim));
            Assert.False(SafeArrays.TryGetShape(zeroDim, out _, out int hr, out string? fail));
            Assert.Equal(OleAut.E_INVALIDARG, hr);
            Assert.NotNull(fail);

            var budget = new AllocationBudget(4096);
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = zeroDim };
            CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, budget);
            Assert.False(cap.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);
            Assert.Equal(0, budget.Reserved);
        }
        finally
        {
            *cDimsPtr = 1;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(zeroDim));
        }

        // 1b. Stride mismatch: VT_ARRAY | VT_UI1 (expected 1B) wrapping a VT_R8 (8B) SAFEARRAY must fail InvalidSource
        // before Buffer.MemoryCopy can overflow the 1B-per-element destination buffer.
        nint r8Psa = SafeArrays.Create(VarType.R8, (0, 8));
        try
        {
            var budget = new AllocationBudget(4096);
            var mismatched = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = r8Psa };
            CaptureResult cap = ValueCapture.Capture(&mismatched, CaptureContract.ByValue, budget);
            Assert.False(cap.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);
            Assert.Equal(0, budget.Reserved);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(r8Psa));
        }

        // 1c. Stride mismatch on BSTR / Variant / Object arrays must fail before dereferencing ((nint*)from)[i] or (NativeVariant*)from + i.
        nint ui1Psa = SafeArrays.Create(VarType.UI1, (0, 4));
        try
        {
            foreach (VarType elem in new[] { VarType.Bstr, VarType.Variant, VarType.Unknown, VarType.Dispatch })
            {
                var src = new NativeVariant { Vt = (ushort)(VarType.Array | elem), Pointer = ui1Psa };
                CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, AllocationBudget.Unbounded());
                Assert.False(cap.Succeeded);
                Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);
            }
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(ui1Psa));
        }

        // 1d. Same stride (4B) but mismatched VARTYPE (VT_ARRAY | VT_I4 wrapping VT_R4 SAFEARRAY; VT_ARRAY | VT_DISPATCH wrapping VT_UNKNOWN).
        nint r4Psa = SafeArrays.Create(VarType.R4, (0, 2));
        nint unkPsa = SafeArrays.Create(VarType.Unknown, (0, 2));
        try
        {
            var i4OverR4 = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = r4Psa };
            CaptureResult r1 = ValueCapture.Capture(&i4OverR4, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.False(r1.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, r1.Failure!.Kind);

            var dispOverUnk = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Dispatch), Pointer = unkPsa };
            CaptureResult r2 = ValueCapture.Capture(&dispOverUnk, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.False(r2.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, r2.Failure!.Kind);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(r4Psa));
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(unkPsa));
        }

        // 1e. Untyped (fFeatures == 0) SAFEARRAY descriptors must be rejected for pointer-bearing/structured types
        // (Bstr/Unknown/Dispatch/Variant) while still permitting matching-stride plain scalars (Gate 4 Finding 1).
        nint raw8 = SafeArrays.Create(VarType.I8, (0, 2));
        nint raw24 = SafeArrays.Create(VarType.Variant, (0, 1));
        ushort* feat8 = (ushort*)((byte*)raw8 + TargetDeclarations.WindowsX64.SafeArray.FeaturesOffset);
        ushort* feat24 = (ushort*)((byte*)raw24 + TargetDeclarations.WindowsX64.SafeArray.FeaturesOffset);
        ushort origFeat8 = *feat8;
        ushort origFeat24 = *feat24;
        try
        {
            *(long*)SafeArrays.ElementPointer(raw8, 0) = 0x1234_5678L;
            *feat8 = 0;
            *feat24 = 0;

            foreach (VarType ptrElem in new[] { VarType.Bstr, VarType.Unknown, VarType.Dispatch })
            {
                var forged = new NativeVariant { Vt = (ushort)(VarType.Array | ptrElem), Pointer = raw8 };
                CaptureResult badCap = ValueCapture.Capture(&forged, CaptureContract.ByValue, AllocationBudget.Unbounded());
                Assert.False(badCap.Succeeded);
                Assert.Equal(CaptureFailureKind.InvalidSource, badCap.Failure!.Kind);
            }

            var forgedVar = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Variant), Pointer = raw24 };
            CaptureResult badVarCap = ValueCapture.Capture(&forgedVar, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.False(badVarCap.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, badVarCap.Failure!.Kind);

            // Untyped plain scalar descriptor with matching 8-byte stride still captures cleanly.
            var untypedScalar = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.I8), Pointer = raw8 };
            CaptureResult okScalar = ValueCapture.Capture(&untypedScalar, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.True(okScalar.Succeeded);
            using OwnedVariant ownedScalar = okScalar.Value!;
            Assert.Equal(0x1234_5678L, *(long*)SafeArrays.ElementPointer(ownedScalar.Pointer->Pointer, 0));
        }
        finally
        {
            *feat8 = origFeat8;
            *feat24 = origFeat24;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(raw8));
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(raw24));
        }

        // 1f. Invalid SAFEARRAY element tags (VT_EMPTY / VT_NULL) fail closed as InvalidSource.
        foreach (VarType bad in new[] { VarType.Empty, VarType.Null })
        {
            Assert.Equal(0u, SafeArrays.ExpectedElementSize(bad));
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | bad), Pointer = 0 };
            CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.False(cap.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);
        }

        // 1f. Valid array still captures cleanly with exact element values and shape.
        nint validI4 = SafeArrays.Create(VarType.I4, (1, 3));
        try
        {
            *(int*)SafeArrays.ElementPointer(validI4, 1) = 10;
            *(int*)SafeArrays.ElementPointer(validI4, 2) = 20;
            *(int*)SafeArrays.ElementPointer(validI4, 3) = 30;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = validI4 };
            CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.True(cap.Succeeded);
            using OwnedVariant owned = cap.Value!;
            nint copied = owned.Pointer->Pointer;
            Assert.Equal([(1, 3)], SafeArrays.Shape(copied));
            Assert.Equal(10, *(int*)SafeArrays.ElementPointer(copied, 1));
            Assert.Equal(30, *(int*)SafeArrays.ElementPointer(copied, 3));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(validI4));
        }
    }

    // -------------------------------------------------------------------------
    // 2. ScalarLiterals.TryNumber: exact non-rounding 96-bit / scale-28 parsing
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("1.000000000000000000000000000001", 1.0)]
    [InlineData("0.00000000000000000000000000001", 1E-29)]
    [InlineData("1E-29", 1E-29)]
    [InlineData("0.12345678901234567890123456789", 0.12345678901234567890123456789)]
    [InlineData("79228162514264337593543950335.5", 79228162514264337593543950335.5)]
    [InlineData("79228162514264337593543950336", 79228162514264337593543950336.0)]
    [InlineData("8.0000000000000000000000000001", 8.0)]
    [InlineData("4.94065645841247E-324", 4.94065645841247E-324)]
    [InlineData("1E308", 1E308)]
    public void ScalarLiterals_TryNumber_falls_through_to_VT_R8_when_exact_decimal_would_round(string spelling, double expected)
    {
        Assert.True(ScalarLiterals.TryNumber(spelling, out NativeVariant v));
        Assert.Equal((ushort)VarType.R8, v.Vt);
        Assert.Equal(expected, v.Double);
    }

    [Fact]
    public void ScalarLiterals_TryNumber_accepts_exact_scale_28_and_96bit_boundaries_without_rounding()
    {
        // Exact 1E-28 (scale 28) fits Decimal with no rounding.
        Assert.True(ScalarLiterals.TryNumber("0.0000000000000000000000000001", out NativeVariant minScale28));
        Assert.Equal((ushort)VarType.Decimal, minScale28.Vt);
        Assert.Equal(28, OwnedVariant.ReadDecimal(minScale28).Scale);
        Assert.Equal(0.0000000000000000000000000001m, OwnedVariant.ReadDecimal(minScale28).ToDecimal());

        // 10E-29 simplifies exactly to 1 * 10^-28 (no non-zero digit lost).
        Assert.True(ScalarLiterals.TryNumber("10E-29", out NativeVariant cancelledScale28));
        Assert.Equal((ushort)VarType.Decimal, cancelledScale28.Vt);
        Assert.Equal(0.0000000000000000000000000001m, OwnedVariant.ReadDecimal(cancelledScale28).ToDecimal());

        // 29 significant digits <= 2^96 - 1 at scale 28 fits Decimal exactly.
        Assert.True(ScalarLiterals.TryNumber("1.0000000000000000000000000001", out NativeVariant exact29Sig));
        Assert.Equal((ushort)VarType.Decimal, exact29Sig.Vt);
        Assert.Equal(28, OwnedVariant.ReadDecimal(exact29Sig).Scale);
        Assert.Equal(1.0000000000000000000000000001m, OwnedVariant.ReadDecimal(exact29Sig).ToDecimal());

        // Max 96-bit Decimal with optional trailing .0 fits Decimal exactly.
        Assert.True(ScalarLiterals.TryNumber("79228162514264337593543950335", out NativeVariant maxDec));
        Assert.Equal((ushort)VarType.Decimal, maxDec.Vt);
        Assert.Equal(decimal.MaxValue, OwnedVariant.ReadDecimal(maxDec).ToDecimal());

        Assert.True(ScalarLiterals.TryNumber("79228162514264337593543950335.0", out NativeVariant maxDecDot0));
        Assert.Equal((ushort)VarType.Decimal, maxDecDot0.Vt);
        Assert.Equal(decimal.MaxValue, OwnedVariant.ReadDecimal(maxDecDot0).ToDecimal());

        // Trailing fractional zeros within scale 28 preserve written scale (e.g. 3.1250 -> scale 4).
        Assert.True(ScalarLiterals.TryNumber("3.1250", out NativeVariant withTrailingZero));
        Assert.Equal((ushort)VarType.Decimal, withTrailingZero.Vt);
        Assert.Equal(4, OwnedVariant.ReadDecimal(withTrailingZero).Scale);
        Assert.Equal(3.1250m, OwnedVariant.ReadDecimal(withTrailingZero).ToDecimal());

        // Exact zero with >28 fractional zeros or extreme negative exponent stays VT_I4 0.
        Assert.True(ScalarLiterals.TryNumber("0.000000000000000000000000000000", out NativeVariant zeroLongFrac));
        Assert.Equal((ushort)VarType.I4, zeroLongFrac.Vt);
        Assert.Equal(0, (int)zeroLongFrac.Int64);

        Assert.True(ScalarLiterals.TryNumber("0E-500", out NativeVariant zeroExp));
        Assert.Equal((ushort)VarType.I4, zeroExp.Vt);
        Assert.Equal(0, (int)zeroExp.Int64);

        // Overflow beyond Double and malformed spellings return false.
        Assert.False(ScalarLiterals.TryNumber("1E309", out _));
        Assert.False(ScalarLiterals.TryNumber("", out _));
        Assert.False(ScalarLiterals.TryNumber(".", out _));
        Assert.False(ScalarLiterals.TryNumber("1.2.3", out _));
        Assert.False(ScalarLiterals.TryNumber("1E", out _));
        Assert.False(ScalarLiterals.TryNumber("-1", out _));
    }

    // -------------------------------------------------------------------------
    // 3. OwnedVariant.TryReadDecimal: Scale <= 28 & canonical sign validation
    // -------------------------------------------------------------------------

    [Fact]
    public void OwnedVariant_TryReadDecimal_validates_scale_and_sign_and_fails_cleanly_in_projection_and_kernel()
    {
        DecimalLayout layout = TargetDeclarations.WindowsX64.Decimal;

        // Valid scale 28 and negative sign 0x80 succeed.
        NativeVariant valid = OwnedVariant.DecimalCell(new DecimalValue(28, Negative: true, 0, 12345));
        Assert.True(OwnedVariant.TryReadDecimal(valid, out DecimalValue parsed, out string? okErr));
        Assert.Null(okErr);
        Assert.Equal(new DecimalValue(28, true, 0, 12345), parsed);

        // Forged scale 29 and non-canonical sign 0x01 fail TryReadDecimal, ReadDecimal, ManagedVariantProjection, and ScalarKernel.
        var ctx = new ExpressionContext(EnUsLcid, TextCompareMode.Binary);
        NativeVariant bigInt = new() { Vt = (ushort)VarType.I8, Int64 = 42 };

        foreach ((byte badScale, byte badSign) in new (byte, byte)[] { (29, 0x00), (255, 0x80), (2, 0x01), (0, 0x7F), (4, 0xFF) })
        {
            NativeVariant corrupt = default;
            byte* b = (byte*)&corrupt;
            b[layout.ScaleOffset] = badScale;
            b[layout.SignOffset] = badSign;
            *(uint*)(b + layout.High32Offset) = 0;
            *(ulong*)(b + layout.Low64Offset) = 123;
            corrupt.Vt = (ushort)VarType.Decimal;

            Assert.False(OwnedVariant.TryReadDecimal(corrupt, out _, out string? fail));
            Assert.NotNull(fail);
            // Raw ReadDecimal remains non-throwing for callers that inspect Scale > 28 directly (e.g. PushdownEquivalence/TempRecordCodec);
            // ToDecimal() still throws ArgumentOutOfRangeException on Scale > 28.
            DecimalValue rawDec = OwnedVariant.ReadDecimal(corrupt);
            Assert.Equal(badScale, rawDec.Scale);
            if (badScale > layout.MaxScale)
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => rawDec.ToDecimal());
            }

            Assert.False(ManagedVariantProjection.TryFromVariant(&corrupt, out ManagedVariantProjection? proj, out string? projRefusal));
            Assert.Null(proj);
            Assert.NotNull(projRefusal);

            // BigInt vs corrupt Decimal in both operand orders must return structured failure (never ArgumentOutOfRangeException).
            ScalarOutcome cmpRight = ScalarKernel.Apply(
                ScalarDescriptor.Binary(ScalarOperation.Equal, 1, OperandContract.Field(VarType.I8), OperandContract.Field(VarType.Decimal)),
                bigInt,
                corrupt,
                ctx);
            Assert.False(cmpRight.Succeeded);

            ScalarOutcome cmpLeft = ScalarKernel.Apply(
                ScalarDescriptor.Binary(ScalarOperation.Less, 2, OperandContract.Field(VarType.Decimal), OperandContract.Field(VarType.I8)),
                corrupt,
                bigInt,
                ctx);
            Assert.False(cmpLeft.Succeeded);

            // Stored Decimal arithmetic admission check must also handle corrupt scale/sign without throwing.
            ScalarOutcome addCorrupt = ScalarKernel.Apply(
                ScalarDescriptor.Binary(ScalarOperation.Add, 3, OperandContract.Field(VarType.Decimal), OperandContract.Field(VarType.Decimal)),
                corrupt,
                valid,
                ctx);
            Assert.False(addCorrupt.Succeeded);
        }
    }

    // -------------------------------------------------------------------------
    // 4. ByRefVariants.AreAliased full interval overlap & WindowsTextCollation.TryCompare
    // -------------------------------------------------------------------------

    [Fact]
    public void ByRefVariants_AreAliased_checks_full_interval_overlap_across_all_referent_widths_without_overflow()
    {
        static NativeVariant RefAt(VarType target, nuint addr) =>
            new() { Vt = (ushort)(VarType.ByRef | target), Pointer = unchecked((nint)addr) };

        // Decimal (16B) at [0x1000, 0x1010) overlaps I8 (8B) at 0x1008 and UI1 (1B) at 0x100F, but not adjacent I8 at 0x1010.
        NativeVariant decRef = RefAt(VarType.Decimal, 0x1000);
        NativeVariant i8Overlap = RefAt(VarType.I8, 0x1008);
        NativeVariant ui1LastByte = RefAt(VarType.UI1, 0x100F);
        NativeVariant i8Adjacent = RefAt(VarType.I8, 0x1010);
        Assert.True(ByRefVariants.AreAliased(&decRef, &i8Overlap));
        Assert.True(ByRefVariants.AreAliased(&i8Overlap, &decRef));
        Assert.True(ByRefVariants.AreAliased(&decRef, &ui1LastByte));
        Assert.False(ByRefVariants.AreAliased(&decRef, &i8Adjacent));
        Assert.False(ByRefVariants.AreAliased(&i8Adjacent, &decRef));

        // Asymmetric overlap: I4 (4B) at [0x0FFE, 0x1002) overlaps Variant (24B) at [0x1000, 0x1018), whereas I4 at 0x0FFC is adjacent.
        NativeVariant i4BeforeOverlap = RefAt(VarType.I4, 0x0FFE);
        NativeVariant i4BeforeAdjacent = RefAt(VarType.I4, 0x0FFC);
        NativeVariant varRef = RefAt(VarType.Variant, 0x1000);
        Assert.True(ByRefVariants.AreAliased(&i4BeforeOverlap, &varRef));
        Assert.True(ByRefVariants.AreAliased(&varRef, &i4BeforeOverlap));
        Assert.False(ByRefVariants.AreAliased(&i4BeforeAdjacent, &varRef));
        Assert.False(ByRefVariants.AreAliased(&varRef, &i4BeforeAdjacent));

        // Pointer/Array/R8 (8B), I4/R4/Error (4B), I2/Bool (2B), UI1 (1B) widths.
        NativeVariant arrRef = RefAt(VarType.Array | VarType.I4, 0x2000);
        NativeVariant r4Inside = RefAt(VarType.R4, 0x2004);
        NativeVariant errAfter = RefAt(VarType.Error, 0x2008);
        Assert.True(ByRefVariants.AreAliased(&arrRef, &r4Inside));
        Assert.False(ByRefVariants.AreAliased(&arrRef, &errAfter));

        NativeVariant boolRef = RefAt(VarType.Bool, 0x3000);
        NativeVariant ui1At1 = RefAt(VarType.UI1, 0x3001);
        NativeVariant ui1At2 = RefAt(VarType.UI1, 0x3002);
        Assert.True(ByRefVariants.AreAliased(&boolRef, &ui1At1));
        Assert.False(ByRefVariants.AreAliased(&boolRef, &ui1At2));

        // Near-nuint.MaxValue addresses must never wrap/overflow.
        NativeVariant highI4 = RefAt(VarType.I4, nuint.MaxValue - 3);
        NativeVariant highUi1 = RefAt(VarType.UI1, nuint.MaxValue);
        NativeVariant lowUi1 = RefAt(VarType.UI1, 0x10);
        Assert.True(ByRefVariants.AreAliased(&highI4, &highUi1));
        Assert.True(ByRefVariants.AreAliased(&highUi1, &highI4));
        Assert.False(ByRefVariants.AreAliased(&highI4, &lowUi1));
        Assert.False(ByRefVariants.AreAliased(&lowUi1, &highI4));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WindowsTextCollation_TryCompare_returns_false_on_invalid_lcid_and_ScalarKernel_fails_structured()
    {
        // Valid LCID (en-US 1033) compares case-insensitively and preserves embedded-NUL ordering.
        WindowsTextCollation enUs = WindowsTextCollation.For(EnUsLcid);
        Assert.True(enUs.TryCompare("Alpha", "alpha", out int eq));
        Assert.Equal(0, eq);
        Assert.True(enUs.TryCompare("a\0", "a", out int nulAfterEnd));
        Assert.Equal(1, nulAfterEnd);

        // Invalid/uninstalled LCID makes CompareStringW return 0 -> TryCompare returns false cleanly even for empty/NUL strings.
        const uint invalidLcid = 0x0000FFFFu;
        WindowsTextCollation bad = WindowsTextCollation.For(invalidLcid);
        Assert.False(bad.TryCompare("a", "b", out int badOrder));
        Assert.Equal(0, badOrder);
        Assert.False(bad.TryCompare("", "", out int badEmptyOrder));
        Assert.Equal(0, badEmptyOrder);
        Assert.False(bad.TryCompare("\0", "", out int badNulOrder));
        Assert.Equal(0, badNulOrder);
        Assert.Throws<InvalidOperationException>(() => bad.Compare("a", "b"));
        Assert.Throws<InvalidOperationException>(() => bad.Compare("", ""));

        // ScalarKernel.TextOrder routes TryCompare == false to structured NotModelledCase.SortOrder refusal (never throws).
        using OwnedVariant a = OwnedVariant.FromText("Alpha");
        using OwnedVariant b = OwnedVariant.FromText("Beta");
        using OwnedVariant emptyStr = OwnedVariant.FromText("");
        var ctx = new ExpressionContext(invalidLcid, TextCompareMode.Text, textOrder: bad);
        ScalarOutcome outcome = ScalarKernel.Apply(
            ScalarDescriptor.Binary(ScalarOperation.Equal, 1, OperandContract.Literal, OperandContract.Literal),
            *a.Pointer,
            *b.Pointer,
            ctx);
        Assert.False(outcome.Succeeded);
        Assert.Equal(NotModelledCase.SortOrder, outcome.Failure.Case);

        ScalarOutcome emptyOutcome = ScalarKernel.Apply(
            ScalarDescriptor.Binary(ScalarOperation.Equal, 2, OperandContract.Literal, OperandContract.Literal),
            *emptyStr.Pointer,
            *emptyStr.Pointer,
            ctx);
        Assert.False(emptyOutcome.Succeeded);
        Assert.Equal(NotModelledCase.SortOrder, emptyOutcome.Failure.Case);
    }
}
