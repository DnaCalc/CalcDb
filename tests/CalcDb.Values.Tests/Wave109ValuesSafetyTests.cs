using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 109 Track 2 Values memory-safety &amp; stand-in hardening tests (W-02, II-02 §§3–4, T-INT-25, T-INT-37..41):
/// self-aliased <see cref="ByRefVariants.TryWriteBackMoving"/>, null/overflowing SAFEARRAY handling in
/// <see cref="SafeArrays"/>, <see cref="ValueCapture"/>, and <see cref="ManagedVariantProjection"/>,
/// <see cref="StandIns"/> multi-dimensional allocation overflow and wide digits-only coercion, and
/// <see cref="ScalarFormat"/> / <see cref="Bstrs.FromBytes"/> empty BSTR allocation safety.
/// </summary>
public sealed unsafe class Wave109ValuesSafetyTests
{
    private const uint EnUsLcid = 1033;

    [Fact]
    public void ByRefVariants_TryWriteBackMoving_handles_self_aliased_Variant_Bstr_SafeArray_and_Object_safely()
    {
        // 1. Self-aliased VT_BYREF | VT_VARIANT pointing directly at newValue's own cell (BSTR payload).
        using (OwnedVariant bstrVar = OwnedVariant.FromText("keep\0me"))
        using (OwnedVariant selfRef = ByRefVariants.CreateReference(VarType.Variant, (nint)bstrVar.Pointer))
        {
            NativeVariant* cellPtr = bstrVar.Pointer;
            Assert.True(ByRefVariants.TryWriteBackMoving(selfRef.Pointer, bstrVar, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(OwnershipState.MovedFrom, bstrVar.State);
            Assert.Equal((ushort)VarType.Bstr, cellPtr->Vt);
            Assert.Equal("keep\0me", new string(Bstrs.Chars(cellPtr->Pointer)));
            // Clear the moved-out payload manually before bstrVar.Dispose() frees only the cell memory.
            Assert.Equal(OleAut.S_OK, OleAut.VariantClear(cellPtr));
        }

        // 2. Self-aliased VT_BYREF | VT_BSTR pointing at &newValue.Pointer->Pointer (and distinct slot with same BSTR).
        using (OwnedVariant bstrVar = OwnedVariant.FromText("self-bstr"))
        using (OwnedVariant selfBstrRef = ByRefVariants.CreateReference(VarType.Bstr, (nint)(&bstrVar.Pointer->Pointer)))
        {
            nint* slotPtr = &bstrVar.Pointer->Pointer;
            Assert.True(ByRefVariants.TryWriteBackMoving(selfBstrRef.Pointer, bstrVar, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(OwnershipState.MovedFrom, bstrVar.State);
            Assert.Equal("self-bstr", new string(Bstrs.Chars(*slotPtr)));
            Bstrs.Free(*slotPtr);
            *slotPtr = 0;
        }

        // 3. Self-aliased VT_BYREF | VT_ARRAY | VT_I4 pointing at &newValue.Pointer->Pointer.
        nint psa = SafeArrays.Create(VarType.I4, (0, 2));
        *(int*)SafeArrays.ElementPointer(psa, 0) = 42;
        *(int*)SafeArrays.ElementPointer(psa, 1) = 99;
        using (OwnedVariant arrVar = OwnedVariant.TakeArray(psa, VarType.I4))
        using (OwnedVariant selfArrRef = ByRefVariants.CreateReference(VarType.Array | VarType.I4, (nint)(&arrVar.Pointer->Pointer)))
        {
            nint* slotPtr = &arrVar.Pointer->Pointer;
            Assert.True(ByRefVariants.TryWriteBackMoving(selfArrRef.Pointer, arrVar, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(OwnershipState.MovedFrom, arrVar.State);
            Assert.Equal(psa, *slotPtr);
            Assert.Equal(42, *(int*)SafeArrays.ElementPointer(*slotPtr, 0));
            Assert.Equal(99, *(int*)SafeArrays.ElementPointer(*slotPtr, 1));
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(*slotPtr));
            *slotPtr = 0;
        }

        // 4. Self-aliased VT_BYREF | VT_UNKNOWN pointing at &newValue.Pointer->Pointer keeps refcount intact (no premature Release).
        using var obj1 = new TestObject();
        _ = OleAut.AddRef(obj1.Pointer); // refcount = 2 (test + objVar)
        using (OwnedVariant objVar = OwnedVariant.TakeObject(obj1.Pointer, VarType.Unknown))
        using (OwnedVariant selfObjRef = ByRefVariants.CreateReference(VarType.Unknown, (nint)(&objVar.Pointer->Pointer)))
        {
            nint* slotPtr = &objVar.Pointer->Pointer;
            Assert.True(ByRefVariants.TryWriteBackMoving(selfObjRef.Pointer, objVar, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(OwnershipState.MovedFrom, objVar.State);
            Assert.Equal(obj1.Pointer, *slotPtr);
            Assert.Equal(2, obj1.RefCount); // test + transferred slot
            _ = OleAut.Release(*slotPtr);
            *slotPtr = 0;
            Assert.Equal(1, obj1.RefCount);
        }

        // 5. Distinct VT_BYREF | VT_UNKNOWN slot holding same COM object releases its old ref (refcount 3 -> 2, no leak).
        using var obj2 = new TestObject();
        _ = OleAut.AddRef(obj2.Pointer); // ref for distinctSlot
        _ = OleAut.AddRef(obj2.Pointer); // ref for objVar2 (total = 3)
        nint distinctSlot = obj2.Pointer;
        using (OwnedVariant objVar2 = OwnedVariant.TakeObject(obj2.Pointer, VarType.Unknown))
        using (OwnedVariant distinctRef = ByRefVariants.CreateReference(VarType.Unknown, (nint)(&distinctSlot)))
        {
            Assert.True(ByRefVariants.TryWriteBackMoving(distinctRef.Pointer, objVar2, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(OwnershipState.MovedFrom, objVar2.State);
            Assert.Equal(obj2.Pointer, distinctSlot);
            Assert.Equal(2, obj2.RefCount); // test + distinctSlot
            _ = OleAut.Release(distinctSlot);
            distinctSlot = 0;
            Assert.Equal(1, obj2.RefCount);
        }

        // 6. Locked target array fails DISP_E_ARRAYISLOCKED and leaves newValue Owned (never moved/leaked).
        nint lockedPsa = SafeArrays.Create(VarType.I4, (0, 1));
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(lockedPsa));
        NativeVariant lockedVar = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = lockedPsa };
        try
        {
            using OwnedVariant refLocked = ByRefVariants.CreateReference(VarType.Variant, (nint)(&lockedVar));
            using OwnedVariant replacement = OwnedVariant.FromText("stays-owned");
            Assert.False(ByRefVariants.TryWriteBackMoving(refLocked.Pointer, replacement, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, hr);
            Assert.Equal(OwnershipState.Owned, replacement.State);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(lockedPsa));
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(lockedPsa));
        }
    }

    [Fact]
    public void ValueCapture_ManagedProjection_and_SafeArrays_guard_null_zero_dim_and_overflowing_bounds()
    {
        // 1. Null source pointer in ValueCapture.Capture returns InvalidSource (never NullReferenceException).
        CaptureResult nullRes = ValueCapture.Capture(null, CaptureContract.ByValue, AllocationBudget.Unbounded());
        Assert.False(nullRes.Succeeded);
        Assert.Equal(CaptureFailureKind.InvalidSource, nullRes.Failure!.Kind);

        // 2. Null PSA in SafeArrays.Shape / TryGetShape.
        Assert.Throws<ArgumentException>(() => SafeArrays.Shape(0));
        Assert.False(SafeArrays.TryGetShape(0, out _, out int nullHr, out _));
        Assert.Equal(OleAut.E_INVALIDARG, nullHr);
        Assert.Equal(0, SafeArrays.ElementCount([]));

        // 3. Bounds-to-count arithmetic guards both > Int32.MaxValue and wrapped-negative ranges.
        Assert.True(SafeArrays.TryComputeDimensionCount(0, -1, out int emptyCount));
        Assert.Equal(0, emptyCount);
        Assert.True(SafeArrays.TryComputeDimensionCount(int.MinValue, int.MinValue, out int minOne));
        Assert.Equal(1, minOne);
        Assert.True(SafeArrays.TryComputeDimensionCount(0, int.MaxValue - 1, out int maxCount));
        Assert.Equal(int.MaxValue, maxCount);
        Assert.False(SafeArrays.TryComputeDimensionCount(0, int.MaxValue, out _));       // 2147483648L > Int32.MaxValue
        Assert.False(SafeArrays.TryComputeDimensionCount(-1, int.MaxValue - 1, out _));  // 2147483648L > Int32.MaxValue
        Assert.False(SafeArrays.TryComputeDimensionCount(0, int.MinValue, out _));       // wrapped negative
        Assert.Throws<OverflowException>(() => SafeArrays.ElementCount([(0, -1)]));

        // 4. Forged cElements > int.MaxValue fail closed across Shape, TryGetShape, ValueCapture, and ManagedVariantProjection.
        (int Lower, uint ForgedCount)[] overflowCases =
        [
            (-1, 0x8000_0000u),
            (0, 0x8000_0000u),
            (0, 0x8000_0001u),
            (int.MinValue, 0xFFFF_FFFFu),
        ];
        foreach ((int lower, uint forgedCount) in overflowCases)
        {
            nint psa = SafeArrays.Create(VarType.UI1, (lower, 0));
            SafeArrayBound* bounds = (SafeArrayBound*)((byte*)psa + TargetDeclarations.WindowsX64.SafeArray.BoundsOffset);
            var budget = new AllocationBudget(1_000_000);
            try
            {
                bounds[0].Count = forgedCount;

                int uboundHr = OleAut.SafeArrayGetUBound(psa, 1, out _);
                if (uboundHr == OleAut.S_OK)
                {
                    Assert.Throws<OverflowException>(() => SafeArrays.Shape(psa));
                }
                else
                {
                    AutomationServiceException ex = Assert.Throws<AutomationServiceException>(() => SafeArrays.Shape(psa));
                    Assert.Equal(uboundHr, ex.HResult);
                }

                Assert.False(SafeArrays.TryGetShape(psa, out _, out int shapeHr, out string? shapeFail));
                Assert.Equal(OleAut.DISP_E_OVERFLOW, shapeHr);
                Assert.NotNull(shapeFail);

                var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
                CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, budget);
                Assert.False(cap.Succeeded);
                Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);
                Assert.Equal(0, budget.Reserved);

                Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
                Assert.Null(proj);
                Assert.NotNull(refusal);
            }
            finally
            {
                bounds[0].Count = 0;
                Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(psa));
            }
        }

        // 5. Forged 0-dimension SAFEARRAY fails closed in ValueCapture and ManagedVariantProjection (never uncaught ArgumentException).
        nint zeroDimPsa = SafeArrays.Create(VarType.UI1, (0, 0));
        ushort* cDimsPtr = (ushort*)zeroDimPsa;
        try
        {
            *cDimsPtr = 0;
            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = zeroDimPsa };
            CaptureResult cap = ValueCapture.Capture(&src, CaptureContract.ByValue, AllocationBudget.Unbounded());
            Assert.False(cap.Succeeded);
            Assert.Equal(CaptureFailureKind.InvalidSource, cap.Failure!.Kind);

            Assert.False(ManagedVariantProjection.TryFromVariant(&src, out ManagedVariantProjection? proj, out string? refusal));
            Assert.Null(proj);
            Assert.NotNull(refusal);
        }
        finally
        {
            *cDimsPtr = 1;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(zeroDimPsa));
        }
    }

    [Fact]
    public void StandIns_SafeArrayCreate_rejects_multidimensional_overflow_without_allocating_one_byte_buffer()
    {
        OleAutTable stand = StandIns.Table;

        // 1_073_741_823 * 0xFFFF_FFFF * 2 wraps signed Int64 negative in unchecked arithmetic.
        SafeArrayBound* wrapBounds = stackalloc SafeArrayBound[2];
        wrapBounds[0] = new SafeArrayBound { Lower = 0, Count = 1_073_741_823 };
        wrapBounds[1] = new SafeArrayBound { Lower = 0, Count = uint.MaxValue };
        Assert.Equal(0, stand.SafeArrayCreate((ushort)VarType.I2, 2, wrapBounds));

        // Single-dimension > int.MaxValue must fail.
        SafeArrayBound singleHuge = new() { Lower = 0, Count = 0x8000_0001u };
        Assert.Equal(0, stand.SafeArrayCreate((ushort)VarType.UI1, 1, &singleHuge));

        // dims > ushort.MaxValue must fail cleanly.
        SafeArrayBound one = new() { Lower = 0, Count = 1 };
        Assert.Equal(0, stand.SafeArrayCreate((ushort)VarType.UI1, 0x10000u, &one));
    }

    [WindowsFact]
    public void StandIns_VariantChangeTypeEx_digits_only_matches_real_oleaut32_across_wide_integers()
    {
        Assert.True(OleAutTable.TryPlatform(out OleAutTable real));
        OleAutTable stand = StandIns.Table;

        string[] inputs =
        [
            "0", "-0", "1", "-1", "255", "256",
            "32767", "32768", "-32768", "-32769",
            "2147483647", "2147483648", "2147483649",
            "-2147483648", "-2147483649",
            "922337203685477", "-922337203685477",
            "922337203685478", "-922337203685478",
            "999999999999999999999999999999",
            "-999999999999999999999999999999",
            "1" + new string('0', 400),
        ];
        VarType[] targets = [VarType.I2, VarType.I4, VarType.UI1, VarType.R4, VarType.R8, VarType.Currency, VarType.Bool];

        foreach (string text in inputs)
        {
            byte[] utf16 = MemoryMarshal.AsBytes(text.AsSpan()).ToArray();
            fixed (byte* p = utf16)
            {
                nint realBstr = real.SysAllocStringByteLen(p, (uint)utf16.Length);
                nint standBstr = stand.SysAllocStringByteLen(p, (uint)utf16.Length);
                try
                {
                    NativeVariant realSrc = new() { Vt = (ushort)VarType.Bstr, Pointer = realBstr };
                    NativeVariant standSrc = new() { Vt = (ushort)VarType.Bstr, Pointer = standBstr };
                    foreach (VarType target in targets)
                    {
                        NativeVariant a = default;
                        NativeVariant b = default;
                        int hrReal = real.VariantChangeTypeEx(&a, &realSrc, EnUsLcid, 0, (ushort)target);
                        int hrStand = stand.VariantChangeTypeEx(&b, &standSrc, EnUsLcid, 0, (ushort)target);
                        Assert.Equal((text, target, OleAut.Hr(hrReal)), (text, target, OleAut.Hr(hrStand)));
                        if (hrReal == OleAut.S_OK)
                        {
                            Assert.Equal(a.Vt, b.Vt);
                            switch (target)
                            {
                                case VarType.UI1:
                                    Assert.Equal(*(byte*)&a.Int64, *(byte*)&b.Int64);
                                    break;
                                case VarType.I2:
                                case VarType.Bool:
                                    Assert.Equal(*(short*)&a.Int64, *(short*)&b.Int64);
                                    break;
                                case VarType.I4:
                                    Assert.Equal(*(int*)&a.Int64, *(int*)&b.Int64);
                                    break;
                                case VarType.R4:
                                    Assert.Equal(*(int*)&a.Int64, *(int*)&b.Int64);
                                    break;
                                case VarType.R8:
                                case VarType.Currency:
                                    Assert.Equal(a.Int64, b.Int64);
                                    break;
                            }
                            _ = real.VariantClear(&a);
                            _ = stand.VariantClear(&b);
                        }
                    }
                }
                finally
                {
                    real.SysFreeString(realBstr);
                    stand.SysFreeString(standBstr);
                }
            }
        }

        // Odd-byte BSTR returns NotAvailableOnPlatform rather than silently truncating trailing byte.
        byte[] odd = [0x31, 0x00, 0x32];
        fixed (byte* pOdd = odd)
        {
            nint oddBstr = stand.SysAllocStringByteLen(pOdd, (uint)odd.Length);
            try
            {
                NativeVariant oddSrc = new() { Vt = (ushort)VarType.Bstr, Pointer = oddBstr };
                NativeVariant dst = default;
                Assert.Equal(OleAut.NotAvailableOnPlatform, stand.VariantChangeTypeEx(&dst, &oddSrc, EnUsLcid, 0, (ushort)VarType.I4));
            }
            finally
            {
                stand.SysFreeString(oddBstr);
            }
        }
    }

    [WindowsFact]
    public void ScalarFormat_and_Bstrs_FromBytes_allocate_non_null_empty_BSTRs_and_preserve_odd_bytes()
    {
        foreach (int mode in new[] { 0, 1, 2, 3, 64, 128 })
        {
            ScalarOutcome outcome = ScalarFormat.StrConv(default, bstrInput: 0, mode, EnUsLcid, EnUsLcid);
            try
            {
                Assert.True(outcome.Succeeded, $"StrConv(null, {mode}) failed.");
                Assert.Equal((ushort)VarType.Bstr, outcome.Value.Vt);
                Assert.NotEqual(0, outcome.Value.Pointer);
                Assert.Equal(0u, OleAut.SysStringByteLen(outcome.Value.Pointer));
            }
            finally
            {
                outcome.Clear();
            }
        }

        Assert.True(ScalarFormat.TryMapCase(ReadOnlySpan<char>.Empty, upper: true, EnUsLcid, out nint emptyCase));
        try
        {
            Assert.NotEqual(0, emptyCase);
            Assert.Equal(0u, OleAut.SysStringByteLen(emptyCase));
        }
        finally
        {
            Bstrs.Free(emptyCase);
        }

        nint emptyRaw = Bstrs.FromBytes(ReadOnlySpan<byte>.Empty);
        try
        {
            Assert.NotEqual(0, emptyRaw);
            Assert.Equal(0u, OleAut.SysStringByteLen(emptyRaw));
        }
        finally
        {
            Bstrs.Free(emptyRaw);
        }

        byte[] oddPayload = [0x41, 0x42, 0x43];
        nint oddBstr = Bstrs.FromBytes(oddPayload);
        try
        {
            Assert.NotEqual(0, oddBstr);
            Assert.Equal(oddPayload, Bstrs.Bytes(oddBstr).ToArray());
        }
        finally
        {
            Bstrs.Free(oddBstr);
        }
    }
}
