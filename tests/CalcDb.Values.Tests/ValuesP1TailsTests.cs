using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Values.Tests;

/// <summary>
/// P1 tails for W-02/native-declarations-values (b8jm):
/// T-INT-37 (ByRef lvalue ownership, writeback, and aliasing across I2/I4/R8/CY/DATE/BOOL/BSTR/DECIMAL/VARIANT/ARRAY),
/// FND-CONCUR (multi-threaded concurrent stress on Bstrs, SafeArrays, OwnedVariant, ValueCapture, and ByRefVariants),
/// and T-INT-25 (lossless managed projections: Currency, Decimal, Date, Null/Empty/Error, Byte[] SAFEARRAY, BSTR).
/// </summary>
[Collection("PendingCleanup")]
public sealed unsafe class ValuesP1TailsTests
{
    private const uint EnUsLcid = 0x0409;

    // ---- T-INT-37: ByRef lvalue ownership, dereference, writeback, and aliasing -----------------------------------------

    [Fact]
    public void T_INT_37_byref_read_and_writeback_cover_scalars_decimal_bstr_array_variant_and_objects()
    {
        // I2, I4, R8, CY, DATE, BOOL
        short i2 = 123;
        int i4 = 456789;
        double r8 = -1234.5625;
        long cy = 9_223_372_036_854_775_807L / 2;
        double date = 45678.875;
        short vbBool = -1;

        using OwnedVariant refI2 = ByRefVariants.CreateReference(VarType.I2, (nint)(&i2));
        using OwnedVariant refI4 = ByRefVariants.CreateReference(VarType.I4, (nint)(&i4));
        using OwnedVariant refR8 = ByRefVariants.CreateReference(VarType.R8, (nint)(&r8));
        using OwnedVariant refCy = ByRefVariants.CreateReference(VarType.Currency, (nint)(&cy));
        using OwnedVariant refDate = ByRefVariants.CreateReference(VarType.Date, (nint)(&date));
        using OwnedVariant refBool = ByRefVariants.CreateReference(VarType.Bool, (nint)(&vbBool));

        using (OwnedVariant snapI2 = ByRefVariants.CopyIndirect(refI2.Pointer))
        using (OwnedVariant snapI4 = ByRefVariants.CopyIndirect(refI4.Pointer))
        using (OwnedVariant snapR8 = ByRefVariants.CopyIndirect(refR8.Pointer))
        using (OwnedVariant snapCy = ByRefVariants.CopyIndirect(refCy.Pointer))
        using (OwnedVariant snapDate = ByRefVariants.CopyIndirect(refDate.Pointer))
        using (OwnedVariant snapBool = ByRefVariants.CopyIndirect(refBool.Pointer))
        {
            Assert.Equal((short)123, *(short*)&snapI2.Pointer->Int64);
            Assert.Equal(456789, snapI4.AsInt32());
            Assert.Equal(-1234.5625, snapR8.AsDouble());
            Assert.Equal(cy, snapCy.Pointer->Int64);
            Assert.Equal(date, snapDate.Pointer->Double);
            Assert.Equal((short)-1, *(short*)&snapBool.Pointer->Int64);
        }

        using OwnedVariant wI2 = OwnedVariant.FromInt16(-321);
        using OwnedVariant wI4 = OwnedVariant.FromInt32(999_111);
        using OwnedVariant wR8 = OwnedVariant.FromDouble(3.5);
        using OwnedVariant wCy = OwnedVariant.FromCurrency(-123_450_000L);
        using OwnedVariant wDate = OwnedVariant.FromDate(46000.125);
        using OwnedVariant wBool = OwnedVariant.FromBoolean(false);

        Assert.True(ByRefVariants.TryWriteBack(refI2.Pointer, wI2.Pointer, EnUsLcid, coerce: false, out _));
        Assert.True(ByRefVariants.TryWriteBack(refI4.Pointer, wI4.Pointer, EnUsLcid, coerce: false, out _));
        Assert.True(ByRefVariants.TryWriteBack(refR8.Pointer, wR8.Pointer, EnUsLcid, coerce: false, out _));
        Assert.True(ByRefVariants.TryWriteBack(refCy.Pointer, wCy.Pointer, EnUsLcid, coerce: false, out _));
        Assert.True(ByRefVariants.TryWriteBack(refDate.Pointer, wDate.Pointer, EnUsLcid, coerce: false, out _));
        Assert.True(ByRefVariants.TryWriteBack(refBool.Pointer, wBool.Pointer, EnUsLcid, coerce: false, out _));

        Assert.Equal((short)-321, i2);
        Assert.Equal(999_111, i4);
        Assert.Equal(3.5, r8);
        Assert.Equal(-123_450_000L, cy);
        Assert.Equal(46000.125, date);
        Assert.Equal((short)0, vbBool);

        // DECIMAL lvalue (16-byte overlay)
        var decVal = DecimalValue.FromDecimal(-79228162514264337593543.950335m);
        NativeVariant decStorage = OwnedVariant.DecimalCell(decVal);
        using OwnedVariant refDec = ByRefVariants.CreateReference(VarType.Decimal, (nint)(&decStorage));
        using (OwnedVariant snapDec = ValueCapture.Capture(refDec.Pointer, new CaptureContract { DereferenceByRef = true }, AllocationBudget.Unbounded()).Value!)
        {
            Assert.Equal(decVal, snapDec.AsDecimal());
        }
        var decNew = DecimalValue.FromDecimal(-0.00m);
        using OwnedVariant wDec = OwnedVariant.FromDecimal(decNew);
        Assert.True(ByRefVariants.TryWriteBack(refDec.Pointer, wDec.Pointer, EnUsLcid, coerce: false, out _));
        Assert.Equal(decNew, OwnedVariant.ReadDecimal(decStorage));

        // BSTR lvalue: replaced BSTR is freed cleanly; embedded NUL & empty vs null survive; moving writeback transfers ownership.
        nint bstrSlot = Bstrs.FromUnits(3, "a\0b", static (d, s) => s.AsSpan().CopyTo(d));
        using OwnedVariant refBstr = ByRefVariants.CreateReference(VarType.Bstr, (nint)(&bstrSlot));
        try
        {
            using (OwnedVariant snapBstr = ByRefVariants.CopyIndirect(refBstr.Pointer))
            {
                Assert.Equal(MemoryMarshal.AsBytes("a\0b".AsSpan()).ToArray(), snapBstr.BstrBytes());
            }
            OwnedVariant replacementBstr = OwnedVariant.FromText("xy\0z");
            Assert.True(ByRefVariants.TryWriteBackMoving(refBstr.Pointer, replacementBstr, EnUsLcid, coerce: false, out _));
            Assert.Equal(OwnershipState.MovedFrom, replacementBstr.State);
            replacementBstr.Dispose();
            Assert.Equal("xy\0z", new string(Bstrs.Chars(bstrSlot)));

            // Replace with null BSTR
            using OwnedVariant nullBstr = OwnedVariant.NullBstr();
            Assert.True(ByRefVariants.TryWriteBack(refBstr.Pointer, nullBstr.Pointer, EnUsLcid, coerce: false, out _));
            Assert.Equal(0, bstrSlot);
        }
        finally
        {
            Bstrs.Free(bstrSlot);
        }

        // SAFEARRAY lvalue: replaced array is destroyed cleanly; CaptureValueStructural dereferences VT_BYREF | VT_ARRAY | VT_I4.
        nint psaSlot = SafeArrays.Create(VarType.I4, (-2, 3));
        *(int*)SafeArrays.ElementPointer(psaSlot, -2) = 11;
        *(int*)SafeArrays.ElementPointer(psaSlot, -1) = 22;
        *(int*)SafeArrays.ElementPointer(psaSlot, 0) = 33;
        using OwnedVariant refArr = ByRefVariants.CreateReference(VarType.Array | VarType.I4, (nint)(&psaSlot));
        try
        {
            CaptureResult capArr = ValueCapture.Capture(refArr.Pointer, new CaptureContract { DereferenceByRef = true }, AllocationBudget.Unbounded());
            Assert.True(capArr.Succeeded);
            using (OwnedVariant ownedArr = capArr.Value!)
            {
                nint copiedPsa = ownedArr.Pointer->Pointer;
                Assert.NotEqual(psaSlot, copiedPsa);
                Assert.Equal(22, *(int*)SafeArrays.ElementPointer(copiedPsa, -1));
            }

            nint nextPsa = SafeArrays.Create(VarType.I4, (1, 2));
            *(int*)SafeArrays.ElementPointer(nextPsa, 1) = 777;
            *(int*)SafeArrays.ElementPointer(nextPsa, 2) = 888;
            OwnedVariant newArr = OwnedVariant.TakeArray(nextPsa, VarType.I4);
            Assert.True(ByRefVariants.TryWriteBackMoving(refArr.Pointer, newArr, EnUsLcid, coerce: false, out _));
            Assert.Equal(OwnershipState.MovedFrom, newArr.State);
            newArr.Dispose();
            Assert.Equal(777, *(int*)SafeArrays.ElementPointer(psaSlot, 1));
            Assert.Equal(888, *(int*)SafeArrays.ElementPointer(psaSlot, 2));
        }
        finally
        {
            if (psaSlot != 0)
            {
                _ = OleAut.SafeArrayDestroy(psaSlot);
            }
        }

        // VARIANT lvalue: holds owned BSTR then replaced with Scalar, then IUnknown object.
        using var obj = new TestObject();
        NativeVariant varSlot = default;
        OleAut.VariantInit(&varSlot);
        using OwnedVariant refVar = ByRefVariants.CreateReference(VarType.Variant, (nint)(&varSlot));
        try
        {
            using OwnedVariant firstStr = OwnedVariant.FromText("hello\0world");
            Assert.True(ByRefVariants.TryWriteBack(refVar.Pointer, firstStr.Pointer, EnUsLcid, coerce: false, out _));
            Assert.Equal((ushort)VarType.Bstr, varSlot.Vt);

            using OwnedVariant objVal = OwnedVariant.TakeObject(obj.Pointer, VarType.Unknown);
            _ = OleAut.AddRef(obj.Pointer);
            Assert.True(ByRefVariants.TryWriteBack(refVar.Pointer, objVal.Pointer, EnUsLcid, coerce: false, out _));
            Assert.Equal((ushort)VarType.Unknown, varSlot.Vt);
            Assert.Equal(3, obj.RefCount); // test + objVal + varSlot
        }
        finally
        {
            _ = OleAut.VariantClear(&varSlot);
        }
    }

    [Fact]
    public void T_INT_37_aliased_byref_writeback_and_self_alias_do_not_double_free_or_drop_locked_targets()
    {
        // Two VT_BYREF | VT_VARIANT wrappers pointing to the same NativeVariant lvalue.
        NativeVariant shared = default;
        OleAut.VariantInit(&shared);
        using OwnedVariant aliasA = ByRefVariants.CreateReference(VarType.Variant, (nint)(&shared));
        using OwnedVariant aliasB = ByRefVariants.CreateReference(VarType.Variant, (nint)(&shared));
        Assert.True(ByRefVariants.AreAliased(aliasA.Pointer, aliasB.Pointer));
        Assert.Equal((nint)(&shared), ByRefVariants.CanonicalReferentAddress(aliasA.Pointer));

        // Interior payload alias: VT_BYREF | VT_BSTR pointing at &shared.Pointer while shared holds VT_BSTR.
        using OwnedVariant initialText = OwnedVariant.FromText("alpha");
        Assert.True(ByRefVariants.TryWriteBack(aliasA.Pointer, initialText.Pointer, EnUsLcid, coerce: false, out _));
        using OwnedVariant interiorAlias = ByRefVariants.CreateReference(VarType.Bstr, (nint)(&shared.Pointer));
        Assert.True(ByRefVariants.AreAliased(aliasA.Pointer, interiorAlias.Pointer));

        // Self-aliased writeback: writing aliasB (which points to shared) back into aliasA (same shared)
        // must stage a fresh BSTR copy before clearing shared, leaving a valid owned BSTR with zero UAF/double-free.
        Assert.True(ByRefVariants.TryWriteBack(aliasA.Pointer, aliasB.Pointer, EnUsLcid, coerce: false, out _));
        Assert.Equal((ushort)VarType.Bstr, shared.Vt);
        Assert.Equal("alpha", new string(Bstrs.Chars(shared.Pointer)));

        // Self-aliased object writeback: AddRef happens before Release so RefCount never hits 0 prematurely.
        using var obj = new TestObject();
        _ = OleAut.AddRef(obj.Pointer);
        using (OwnedVariant objHolder = OwnedVariant.TakeObject(obj.Pointer, VarType.Unknown))
        {
            Assert.True(ByRefVariants.TryWriteBack(aliasA.Pointer, objHolder.Pointer, EnUsLcid, coerce: false, out _));
        }
        Assert.Equal(2, obj.RefCount); // test + shared
        Assert.True(ByRefVariants.TryWriteBack(aliasA.Pointer, aliasB.Pointer, EnUsLcid, coerce: false, out _));
        Assert.Equal(2, obj.RefCount);
        _ = OleAut.VariantClear(&shared);
        Assert.Equal(1, obj.RefCount);

        // Locked SAFEARRAY target in VT_BYREF | VT_VARIANT: writeback must fail with DISP_E_ARRAYISLOCKED,
        // keep the locked array intact, and not leak the replacement BSTR.
        nint lockedPsa = SafeArrays.Create(VarType.I4, (0, 2));
        shared.Vt = (ushort)(VarType.Array | VarType.I4);
        shared.Pointer = lockedPsa;
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(lockedPsa));
        using (OwnedVariant replacement = OwnedVariant.FromText("should-not-overwrite"))
        {
            Assert.False(ByRefVariants.TryWriteBack(aliasA.Pointer, replacement.Pointer, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, hr);
            Assert.Equal((ushort)(VarType.Array | VarType.I4), shared.Vt);
            Assert.Equal(lockedPsa, shared.Pointer);
        }
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(lockedPsa));
        Assert.Equal(OleAut.S_OK, OleAut.VariantClear(&shared));

        // Nested ByRef (VT_BYREF | VT_VARIANT pointing to another VT_BYREF | VT_I4) is refused at 1 level.
        int innerInt = 42;
        NativeVariant innerRef = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&innerInt) };
        using OwnedVariant nestedRef = ByRefVariants.CreateReference(VarType.Variant, (nint)(&innerRef));
        Assert.False(ByRefVariants.TryDereference(nestedRef.Pointer, out _, out string? why));
        Assert.Contains("Nested ByRef", why);
        Assert.Equal(CaptureFailureKind.InvalidSource, ValueCapture.Capture(nestedRef.Pointer, new CaptureContract { DereferenceByRef = true }, AllocationBudget.Unbounded()).Failure!.Kind);

        // Disposing ByRef wrapper never frees the underlying lvalue.
        int sentinel = 77;
        OwnedVariant shortLived = ByRefVariants.CreateReference(VarType.I4, (nint)(&sentinel));
        shortLived.Dispose();
        Assert.Equal(77, sentinel);
    }

    // ---- T-INT-25: Lossless managed value projections -------------------------------------------------------------------

    [Fact]
    public void T_INT_25_managed_projections_preserve_exact_values_bits_bounds_and_tags()
    {
        // 1. Currency: exact scaled 64-bit integer without double precision loss (> 2^53).
        const long maxPrecisionCy = 922_337_203_685_477_580L; // 92,233,720,368,547.7580 (> 53-bit double precision)
        using (OwnedVariant vCy = OwnedVariant.FromCurrency(maxPrecisionCy))
        {
            ManagedVariantProjection proj = ManagedVariantProjection.FromVariant(vCy);
            Assert.Equal(VarType.Currency, proj.VariantType);
            var cy = Assert.IsType<CurrencyProjection>(proj.Payload);
            Assert.Equal(maxPrecisionCy, cy.ScaledUnits);
            Assert.Equal(92233720368547.7580m, cy.ToDecimal());
            using OwnedVariant roundTrip = proj.ToOwnedVariant();
            Assert.Equal(VarType.Currency, roundTrip.Type);
            Assert.Equal(maxPrecisionCy, roundTrip.Pointer->Int64);
        }

        // 2. Decimal: full 96-bit magnitude + scale + negative zero (-0.00).
        var full96 = new DecimalValue(Scale: 6, Negative: true, High32: 0xFFFFFFFFu, Low64: 0xFFFFFFFF_FFFFFFFFUL);
        var negZero = new DecimalValue(Scale: 2, Negative: true, High32: 0, Low64: 0);
        foreach (DecimalValue d in new[] { full96, negZero })
        {
            using OwnedVariant vDec = OwnedVariant.FromDecimal(d);
            ManagedVariantProjection proj = ManagedVariantProjection.FromVariant(vDec);
            Assert.Equal(VarType.Decimal, proj.VariantType);
            var back = Assert.IsType<DecimalValue>(proj.Payload);
            Assert.Equal(d, back);
            Assert.True(back.Negative);
            using OwnedVariant roundTrip = proj.ToOwnedVariant();
            Assert.Equal(d, roundTrip.AsDecimal());
        }

        // 3. Date: exact IEEE-754 double bit pattern (including negative zero and sub-microsecond ULP bits).
        long[] dateBits =
        [
            BitConverter.DoubleToInt64Bits(45678.123456789012),
            BitConverter.DoubleToInt64Bits(-0.0),
            BitConverter.DoubleToInt64Bits(double.Epsilon),
        ];
        foreach (long bits in dateBits)
        {
            using OwnedVariant vDate = OwnedVariant.FromDate(BitConverter.Int64BitsToDouble(bits));
            ManagedVariantProjection proj = ManagedVariantProjection.FromVariant(vDate);
            Assert.Equal(VarType.Date, proj.VariantType);
            var dv = Assert.IsType<OleDateProjection>(proj.Payload);
            Assert.Equal(bits, dv.Bits);
            using OwnedVariant roundTrip = proj.ToOwnedVariant();
            Assert.Equal(VarType.Date, roundTrip.Type);
            Assert.Equal(bits, roundTrip.Pointer->Int64);
        }

        // 4. Null vs Empty vs VT_ERROR (including Missing DISP_E_PARAMNOTFOUND).
        using (OwnedVariant vEmpty = OwnedVariant.Empty())
        using (OwnedVariant vNull = OwnedVariant.Null())
        using (OwnedVariant vMissing = OwnedVariant.Missing())
        using (OwnedVariant vErr = OwnedVariant.FromError(unchecked((int)0x8002000A)))
        {
            ManagedVariantProjection pEmpty = ManagedVariantProjection.FromVariant(vEmpty);
            ManagedVariantProjection pNull = ManagedVariantProjection.FromVariant(vNull);
            ManagedVariantProjection pMissing = ManagedVariantProjection.FromVariant(vMissing);
            ManagedVariantProjection pErr = ManagedVariantProjection.FromVariant(vErr);

            Assert.Equal(VarType.Empty, pEmpty.VariantType);
            Assert.Equal(VarType.Null, pNull.VariantType);
            Assert.NotEqual(pEmpty, pNull);
            Assert.Equal(VarType.Error, pMissing.VariantType);
            Assert.True(Assert.IsType<AutomationErrorProjection>(pMissing.Payload).IsMissing);
            Assert.False(Assert.IsType<AutomationErrorProjection>(pErr.Payload).IsMissing);
            Assert.Equal(unchecked((int)0x8002000A), ((AutomationErrorProjection)pErr.Payload!).SCode);

            using OwnedVariant rtEmpty = pEmpty.ToOwnedVariant();
            using OwnedVariant rtNull = pNull.ToOwnedVariant();
            using OwnedVariant rtMissing = pMissing.ToOwnedVariant();
            Assert.Equal(VarType.Empty, rtEmpty.Type);
            Assert.Equal(VarType.Null, rtNull.Type);
            Assert.Equal(VarType.Error, rtMissing.Type);
            Assert.Equal(AutomationErrorProjection.MissingSCode, *(int*)&rtMissing.Pointer->Int64);
        }

        // 5. Byte[] SAFEARRAY: null descriptor vs empty 0-element vs non-zero lower bound.
        using (OwnedVariant vNullArr = OwnedVariant.TakeArray(0, VarType.UI1))
        {
            ManagedVariantProjection pNullArr = ManagedVariantProjection.FromVariant(vNullArr);
            var ba = Assert.IsType<ByteSafeArrayProjection>(pNullArr.Payload);
            Assert.True(ba.IsNullDescriptor);
            using OwnedVariant rt = pNullArr.ToOwnedVariant();
            Assert.Equal(0, rt.Pointer->Pointer);
        }
        {
            nint emptyPsa = SafeArrays.Create(VarType.UI1, (5, 0));
            using OwnedVariant vEmptyArr = OwnedVariant.TakeArray(emptyPsa, VarType.UI1);
            ManagedVariantProjection pEmptyArr = ManagedVariantProjection.FromVariant(vEmptyArr);
            var ba = Assert.IsType<ByteSafeArrayProjection>(pEmptyArr.Payload);
            Assert.False(ba.IsNullDescriptor);
            Assert.Equal(5, ba.LowerBound);
            Assert.Empty(ba.Bytes);
            using OwnedVariant rt = pEmptyArr.ToOwnedVariant();
            Assert.Equal([(5, 0)], SafeArrays.Shape(rt.Pointer->Pointer));
        }
        {
            byte[] data = [0x00, 0x7F, 0x80, 0xFF];
            nint nonZeroPsa = SafeArrays.Create(VarType.UI1, (-3, data.Length));
            for (int i = 0; i < data.Length; i++)
            {
                *(byte*)SafeArrays.ElementPointer(nonZeroPsa, -3 + i) = data[i];
            }
            using OwnedVariant vArr = OwnedVariant.TakeArray(nonZeroPsa, VarType.UI1);
            ManagedVariantProjection pArr = ManagedVariantProjection.FromVariant(vArr);
            var ba = Assert.IsType<ByteSafeArrayProjection>(pArr.Payload);
            Assert.False(ba.IsNullDescriptor);
            Assert.Equal(-3, ba.LowerBound);
            Assert.Equal(data, ba.Bytes);
            using OwnedVariant rt = pArr.ToOwnedVariant();
            Assert.Equal([(-3, data.Length)], SafeArrays.Shape(rt.Pointer->Pointer));
            for (int i = 0; i < data.Length; i++)
            {
                Assert.Equal(data[i], *(byte*)SafeArrays.ElementPointer(rt.Pointer->Pointer, -3 + i));
            }
        }

        // 6. BSTR: null vs allocated empty "" vs embedded NUL "a\0b" vs odd-byte binary BSTR.
        using (OwnedVariant vNullBstr = OwnedVariant.NullBstr())
        using (OwnedVariant vEmptyBstr = OwnedVariant.FromText(""))
        using (OwnedVariant vNulText = OwnedVariant.FromText("a\0b"))
        using (OwnedVariant vOddBytes = OwnedVariant.FromBstrBytes([0x41, 0x00, 0xFF]))
        {
            var pNull = Assert.IsType<BstrProjection>(ManagedVariantProjection.FromVariant(vNullBstr).Payload);
            var pEmpty = Assert.IsType<BstrProjection>(ManagedVariantProjection.FromVariant(vEmptyBstr).Payload);
            var pNul = Assert.IsType<BstrProjection>(ManagedVariantProjection.FromVariant(vNulText).Payload);
            var pOdd = Assert.IsType<BstrProjection>(ManagedVariantProjection.FromVariant(vOddBytes).Payload);

            Assert.True(pNull.IsNull);
            Assert.Null(pNull.ToText());
            Assert.False(pEmpty.IsNull);
            Assert.Equal(string.Empty, pEmpty.ToText());
            Assert.NotEqual(pNull, pEmpty);
            Assert.Equal("a\0b", pNul.ToText());
            Assert.Equal(new byte[] { 0x41, 0x00, 0xFF }, pOdd.Bytes);
            Assert.Throws<InvalidOperationException>(() => pOdd.ToText());

            using OwnedVariant rtNull = ManagedVariantProjection.FromBstr(pNull).ToOwnedVariant();
            using OwnedVariant rtEmpty = ManagedVariantProjection.FromBstr(pEmpty).ToOwnedVariant();
            using OwnedVariant rtNul = ManagedVariantProjection.FromBstr(pNul).ToOwnedVariant();
            Assert.Null(rtNull.BstrBytes());
            Assert.NotEqual(0, rtEmpty.Pointer->Pointer);
            Assert.Equal(Array.Empty<byte>(), rtEmpty.BstrBytes());
            Assert.Equal(MemoryMarshal.AsBytes("a\0b".AsSpan()).ToArray(), rtNul.BstrBytes());
        }
    }

    // ---- FND-CONCUR: Multi-threaded concurrent stress --------------------------------------------------------------------

    [Fact]
    public void FND_CONCUR_parallel_workers_exercise_Bstrs_SafeArrays_OwnedVariant_ValueCapture_and_ByRef_with_zero_leaks()
    {
        const int ThreadCount = 8;
        const int IterationsPerThread = 250;
        int baselinePending = PendingCleanup.Count;

        using var startBarrier = new Barrier(ThreadCount);
        using var sharedObject = new ConcurrentTestObject();
        var errors = new ConcurrentQueue<Exception>();

        Thread[] workers = new Thread[ThreadCount];
        for (int t = 0; t < ThreadCount; t++)
        {
            int workerId = t;
            workers[t] = new Thread(() =>
            {
                try
                {
                    startBarrier.SignalAndWait();
                    for (int iter = 0; iter < IterationsPerThread; iter++)
                    {
                        // 1. BSTR direct fill with embedded NUL & lone surrogate + round-trip projection.
                        string text = $"w{workerId}\0#{iter}\uD800!";
                        nint rawBstr = Bstrs.FromUnits(text.Length, text, static (dest, s) => s.AsSpan().CopyTo(dest));
                        try
                        {
                            Assert.Equal(text, new string(Bstrs.Chars(rawBstr)));
                        }
                        finally
                        {
                            Bstrs.Free(rawBstr);
                        }

                        // 2. OwnedVariant BSTR + ValueCapture + ManagedVariantProjection round-trip.
                        using OwnedVariant bstrVariant = OwnedVariant.FromText(text);
                        CaptureResult bstrCap = ValueCapture.Capture(bstrVariant.Pointer, CaptureContract.ByValue, AllocationBudget.Unbounded());
                        Assert.True(bstrCap.Succeeded);
                        using OwnedVariant capturedBstr = bstrCap.Value!;
                        Assert.Equal(bstrVariant.BstrBytes(), capturedBstr.BstrBytes());

                        ManagedVariantProjection projBstr = ManagedVariantProjection.FromVariant(capturedBstr);
                        using OwnedVariant rtBstr = projBstr.ToOwnedVariant();
                        Assert.Equal(bstrVariant.BstrBytes(), rtBstr.BstrBytes());

                        // 3. Multidimensional nonzero-lower-bound SAFEARRAY of VARIANTs + shared thread-safe IUnknown.
                        nint psa = SafeArrays.Create(VarType.Variant, (-1, 2), (3, 2));
                        var v0 = (NativeVariant*)SafeArrays.ElementPointer(psa, -1, 3);
                        v0->Vt = (ushort)VarType.Decimal;
                        *v0 = OwnedVariant.DecimalCell(new DecimalValue((byte)(iter % 28), (iter & 1) != 0, (uint)workerId, (ulong)iter + 1));

                        var v1 = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 3);
                        using OwnedVariant innerBstr = OwnedVariant.FromText($"cell-{workerId}-{iter}");
                        innerBstr.TransferTo(v1);

                        var v2 = (NativeVariant*)SafeArrays.ElementPointer(psa, -1, 4);
                        v2->Vt = (ushort)VarType.Currency;
                        v2->Int64 = (workerId * 1_000_000L) + iter;

                        var v3 = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 4);
                        _ = OleAut.AddRef(sharedObject.Pointer);
                        v3->Vt = (ushort)VarType.Unknown;
                        v3->Pointer = sharedObject.Pointer;

                        using OwnedVariant arrayOwner = OwnedVariant.TakeArray(psa, VarType.Variant);
                        CaptureResult arrCap = ValueCapture.Capture(arrayOwner.Pointer, CaptureContract.ByValue, AllocationBudget.Unbounded());
                        Assert.True(arrCap.Succeeded);
                        Assert.Equal(CaptureBranch.ElementwiseCallout, arrCap.Branch);
                        using OwnedVariant copiedArrayOwner = arrCap.Value!;
                        nint copiedPsa = copiedArrayOwner.Pointer->Pointer;
                        Assert.Equal([(-1, 2), (3, 2)], SafeArrays.Shape(copiedPsa));

                        var c0 = (NativeVariant*)SafeArrays.ElementPointer(copiedPsa, -1, 3);
                        Assert.Equal(OwnedVariant.ReadDecimal(*v0), OwnedVariant.ReadDecimal(*c0));
                        var c1 = (NativeVariant*)SafeArrays.ElementPointer(copiedPsa, 0, 3);
                        Assert.Equal($"cell-{workerId}-{iter}", new string(Bstrs.Chars(c1->Pointer)));
                        var c2 = (NativeVariant*)SafeArrays.ElementPointer(copiedPsa, -1, 4);
                        Assert.Equal(v2->Int64, c2->Int64);
                        var c3 = (NativeVariant*)SafeArrays.ElementPointer(copiedPsa, 0, 4);
                        Assert.Equal(sharedObject.Pointer, c3->Pointer);

                        // 4. ByRef writeback on thread-local VARIANT lvalue.
                        NativeVariant lvalue = default;
                        OleAut.VariantInit(&lvalue);
                        using OwnedVariant lvalueRef = ByRefVariants.CreateReference(VarType.Variant, (nint)(&lvalue));
                        try
                        {
                            Assert.True(ByRefVariants.TryWriteBack(lvalueRef.Pointer, bstrVariant.Pointer, EnUsLcid, coerce: false, out _));
                            Assert.True(ByRefVariants.TryWriteBack(lvalueRef.Pointer, arrayOwner.Pointer, EnUsLcid, coerce: false, out _));
                        }
                        finally
                        {
                            _ = OleAut.VariantClear(&lvalue);
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })
            {
                IsBackground = true,
            };
            workers[t].Start();
        }

        foreach (Thread worker in workers)
        {
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "Worker thread timed out.");
        }

        Assert.Empty(errors);
        Assert.Equal(1, sharedObject.RefCount);
        Assert.Equal(baselinePending, PendingCleanup.Count);
    }

    [Fact]
    public void FND_CONCUR_parallel_PendingCleanup_settles_locked_arrays_without_loss_or_double_free()
    {
        const int ThreadCount = 4;
        const int ItemsPerThread = 25;
        int baseline = PendingCleanup.Count;

        var lockedArrays = new ConcurrentBag<nint>();
        using var allPending = new Barrier(ThreadCount);
        var errors = new ConcurrentQueue<Exception>();

        Thread[] producers = new Thread[ThreadCount];
        for (int t = 0; t < ThreadCount; t++)
        {
            producers[t] = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < ItemsPerThread; i++)
                    {
                        nint psa = SafeArrays.Create(VarType.I4, (0, 4));
                        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(psa));
                        lockedArrays.Add(psa);
                        OwnedVariant owner = OwnedVariant.TakeArray(psa, VarType.I4);
                        owner.Dispose(); // Clear fails with DISP_E_ARRAYISLOCKED -> queued in PendingCleanup
                        owner.Dispose(); // Second Dispose must be a safe no-op without duplicating PendingCleanup entry
                    }
                    allPending.SignalAndWait();
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })
            { IsBackground = true };
            producers[t].Start();
        }

        foreach (Thread p in producers)
        {
            Assert.True(p.Join(TimeSpan.FromSeconds(15)));
        }
        Assert.Empty(errors);
        Assert.Equal(baseline + (ThreadCount * ItemsPerThread), PendingCleanup.Count);

        // Unlock all arrays and race RetryAll() concurrently from multiple threads.
        foreach (nint psa in lockedArrays)
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(psa));
        }

        using var retryBarrier = new Barrier(ThreadCount);
        Thread[] settlers = new Thread[ThreadCount];
        for (int t = 0; t < ThreadCount; t++)
        {
            settlers[t] = new Thread(() =>
            {
                try
                {
                    retryBarrier.SignalAndWait();
                    _ = PendingCleanup.RetryAll();
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })
            { IsBackground = true };
            settlers[t].Start();
        }

        foreach (Thread s in settlers)
        {
            Assert.True(s.Join(TimeSpan.FromSeconds(15)));
        }
        Assert.Empty(errors);
        Assert.Equal(baseline, PendingCleanup.RetryAll());
    }

    private sealed class ConcurrentTestObject : IDisposable
    {
        private static readonly nint* Vtable = CreateVtable();
        private static readonly ConcurrentDictionary<nint, ConcurrentTestObject> Live = new();

        private readonly nint _native;
        private int _refCount = 1;

        public ConcurrentTestObject()
        {
            _native = (nint)NativeMemory.AllocZeroed(16);
            *(nint*)_native = (nint)Vtable;
            Live[_native] = this;
        }

        public nint Pointer => _native;

        public int RefCount => Volatile.Read(ref _refCount);

        public void Dispose()
        {
            Live.TryRemove(_native, out _);
            NativeMemory.Free((void*)_native);
        }

        private static nint* CreateVtable()
        {
            nint* table = (nint*)NativeMemory.Alloc(3, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
            table[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
            table[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release;
            return table;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(nint self, Guid* iid, nint* result)
        {
            *result = 0;
            return unchecked((int)0x80004002);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(nint self) => (uint)Interlocked.Increment(ref Live[self]._refCount);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(nint self) => (uint)Interlocked.Decrement(ref Live[self]._refCount);
    }

    [Fact]
    public void ScalarFormat_StrConv_and_TryMapCase_roundtrip_non_empty_and_empty_inputs()
    {
        using OwnedVariant src = OwnedVariant.FromText("Abc Straße");
        nint bstr = src.Pointer->Pointer;

        foreach (int conv in new[] { 0, 1, 2, 3, 128 })
        {
            ScalarOutcome res = ScalarFormat.StrConv(default, bstr, conv, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(res.Succeeded, $"{conv}: {res.Failure}");
                Assert.Equal((ushort)VarType.Bstr, res.Value.Vt);
                Assert.NotEqual((nint)0, res.Value.Pointer);

                if (conv == 128)
                {
                    ScalarOutcome back = ScalarFormat.StrConv(default, res.Value.Pointer, 64, EnUsLcid, EnUsLcid);
                    try
                    {
                        Assert.True(back.Succeeded, back.Failure.ToString());
                        Assert.Equal("Abc Straße", new string(Bstrs.Chars(back.Value.Pointer)));
                    }
                    finally
                    {
                        if (back.Value.Pointer != 0) Bstrs.Free(back.Value.Pointer);
                    }
                }
            }
            finally
            {
                if (res.Value.Pointer != 0) Bstrs.Free(res.Value.Pointer);
            }
        }

        // Empty BSTR paths (all allocate 0-byte non-null BSTR and check for null allocation / non-negative length).
        using OwnedVariant empty = OwnedVariant.FromText("");
        foreach (int conv in new[] { 0, 1, 2, 3, 64, 128 })
        {
            ScalarOutcome res = ScalarFormat.StrConv(default, empty.Pointer->Pointer, conv, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(res.Succeeded, $"empty {conv}: {res.Failure}");
                Assert.Equal((ushort)VarType.Bstr, res.Value.Vt);
                Assert.NotEqual((nint)0, res.Value.Pointer);
                Assert.Equal(0u, OleAut.SysStringByteLen(res.Value.Pointer));
            }
            finally
            {
                if (res.Value.Pointer != 0) Bstrs.Free(res.Value.Pointer);
            }
        }

        Assert.True(CalcDb.Values.Scalar.ScalarFormat.TryMapCase("", upper: true, EnUsLcid, out nint emptyUpper));
        try
        {
            Assert.NotEqual((nint)0, emptyUpper);
            Assert.Equal("", new string(Bstrs.Chars(emptyUpper)));
        }
        finally
        {
            OleAut.SysFreeString(emptyUpper);
        }

        Assert.True(ScalarFormat.TryMapCase("straße äöü", upper: true, EnUsLcid, out nint mapped));
        try
        {
            Assert.NotEqual((nint)0, mapped);
            Assert.Equal("STRAßE ÄÖÜ", new string(Bstrs.Chars(mapped)));
        }
        finally
        {
            OleAut.SysFreeString(mapped);
        }
    }
}
