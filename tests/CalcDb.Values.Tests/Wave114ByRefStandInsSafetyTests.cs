using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 114 Track 2 safety regressions for BUG-CRB-056:
/// <see cref="ByRefVariants.TryWriteBack"/> 1-level <c>VT_BYREF</c> dereference across all target categories and
/// null-descriptor <c>SAFEARRAY</c> writeback, plus <see cref="StandIns"/> <c>VariantCopyInd</c> null-pointer guards
/// and stage-before-clear self-aliased UAF prevention (I-02, II-02 §§3-4, I-13, II-13 §9, W-02, T-INT-37).
/// </summary>
public sealed unsafe class Wave114ByRefStandInsSafetyTests
{
    private const uint EnUsLcid = 0x0409;

    [WindowsFact]
    public void BugCrb056_ByRefVariants_TryWriteBack_dereferences_one_level_and_rejects_nested_or_null_byref()
    {
        // 1. 1-level VT_BYREF | VT_VARIANT source pointing to VT_I4(123) writes back cleanly across all target kinds.
        NativeVariant innerVal = new() { Vt = (ushort)VarType.I4, Int64 = 123 };
        using OwnedVariant byRefVariantSrc = ByRefVariants.CreateReference(VarType.Variant, (nint)(&innerVal));

        // 1a. Target VT_BYREF | VT_VARIANT
        NativeVariant varDest = default;
        OleAut.VariantInit(&varDest);
        using OwnedVariant varTarget = ByRefVariants.CreateReference(VarType.Variant, (nint)(&varDest));
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(varTarget.Pointer, byRefVariantSrc.Pointer, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal((ushort)VarType.I4, varDest.Vt);
            Assert.Equal(123, (int)varDest.Int64);
        }
        finally
        {
            _ = OleAut.VariantClear(&varDest);
        }

        // 1b. Target VT_BYREF | VT_BSTR (coerce: true converts dereferenced &effective I4 -> "123")
        nint bstrSlot = OwnedVariant.FromText("old").TransferBstr();
        using OwnedVariant bstrTarget = ByRefVariants.CreateReference(VarType.Bstr, (nint)(&bstrSlot));
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(bstrTarget.Pointer, byRefVariantSrc.Pointer, EnUsLcid, coerce: true, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal("123", new string(Bstrs.Chars(bstrSlot)));
        }
        finally
        {
            Bstrs.Free(bstrSlot);
        }

        // 1c. Target VT_BYREF | VT_DECIMAL (coerce: true converts dereferenced &effective I4 -> 123m)
        NativeVariant decSlot = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(0m));
        using OwnedVariant decTarget = ByRefVariants.CreateReference(VarType.Decimal, (nint)(&decSlot));
        Assert.True(ByRefVariants.TryWriteBack(decTarget.Pointer, byRefVariantSrc.Pointer, EnUsLcid, coerce: true, out int decHr));
        Assert.Equal(OleAut.S_OK, decHr);
        Assert.Equal(DecimalValue.FromDecimal(123m), OwnedVariant.ReadDecimal(decSlot));

        // 1d. Target VT_BYREF | VT_R8 (coerce: true converts dereferenced &effective I4 -> 123.0)
        double r8Slot = -1.0;
        using OwnedVariant r8Target = ByRefVariants.CreateReference(VarType.R8, (nint)(&r8Slot));
        Assert.True(ByRefVariants.TryWriteBack(r8Target.Pointer, byRefVariantSrc.Pointer, EnUsLcid, coerce: true, out int r8Hr));
        Assert.Equal(OleAut.S_OK, r8Hr);
        Assert.Equal(123.0, r8Slot);

        // 1e. Target VT_BYREF | VT_ARRAY | VT_I4 with 1-level VT_BYREF | VT_VARIANT pointing to a SAFEARRAY.
        nint srcPsa = SafeArrays.Create(VarType.I4, (0, 2));
        *(int*)SafeArrays.ElementPointer(srcPsa, 0) = 10;
        *(int*)SafeArrays.ElementPointer(srcPsa, 1) = 20;
        NativeVariant innerArr = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = srcPsa };
        using OwnedVariant byRefArrVarSrc = ByRefVariants.CreateReference(VarType.Variant, (nint)(&innerArr));
        nint destPsa = SafeArrays.Create(VarType.I4, (0, 1));
        using OwnedVariant arrTarget = ByRefVariants.CreateReference(VarType.Array | VarType.I4, (nint)(&destPsa));
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(arrTarget.Pointer, byRefArrVarSrc.Pointer, EnUsLcid, coerce: false, out int arrHr));
            Assert.Equal(OleAut.S_OK, arrHr);
            Assert.NotEqual(0, destPsa);
            Assert.NotEqual(srcPsa, destPsa);
            Assert.Equal(10, *(int*)SafeArrays.ElementPointer(destPsa, 0));
            Assert.Equal(20, *(int*)SafeArrays.ElementPointer(destPsa, 1));
        }
        finally
        {
            _ = OleAut.SafeArrayDestroy(srcPsa);
            if (destPsa != 0)
            {
                _ = OleAut.SafeArrayDestroy(destPsa);
            }
        }

        // 1f. Target VT_BYREF | VT_UNKNOWN with 1-level VT_BYREF | VT_VARIANT pointing to an IUnknown.
        using var comObj = new RefCountedTestObject();
        NativeVariant innerObj = new() { Vt = (ushort)VarType.Unknown, Pointer = comObj.Pointer };
        using OwnedVariant byRefObjVarSrc = ByRefVariants.CreateReference(VarType.Variant, (nint)(&innerObj));
        nint objSlot = 0;
        using OwnedVariant objTarget = ByRefVariants.CreateReference(VarType.Unknown, (nint)(&objSlot));
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(objTarget.Pointer, byRefObjVarSrc.Pointer, EnUsLcid, coerce: false, out int objHr));
            Assert.Equal(OleAut.S_OK, objHr);
            Assert.Equal(comObj.Pointer, objSlot);
            Assert.Equal(2, comObj.RefCount);
        }
        finally
        {
            if (objSlot != 0)
            {
                _ = OleAut.Release(objSlot);
            }
        }
        Assert.Equal(1, comObj.RefCount);

        // 2. 2-level nested ByRef MUST be rejected even when writing into VT_BYREF | VT_VARIANT!
        int scalar = 99;
        NativeVariant level1 = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&scalar) };
        using OwnedVariant nested = ByRefVariants.CreateReference(VarType.Variant, (nint)(&level1));
        NativeVariant untouched = new() { Vt = (ushort)VarType.I4, Int64 = 7 };
        using OwnedVariant untouchedTarget = ByRefVariants.CreateReference(VarType.Variant, (nint)(&untouched));
        Assert.False(ByRefVariants.TryWriteBack(untouchedTarget.Pointer, nested.Pointer, EnUsLcid, coerce: false, out int nestedHr));
        Assert.Equal(OleAut.DISP_E_BADVARTYPE, nestedHr);
        Assert.Equal((ushort)VarType.I4, untouched.Vt);
        Assert.Equal(7, (int)untouched.Int64);

        // 3. Null-referent ByRef source MUST fail cleanly with E_INVALIDARG without touching destination.
        NativeVariant nullRefSrc = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = 0 };
        Assert.False(ByRefVariants.TryWriteBack(untouchedTarget.Pointer, &nullRefSrc, EnUsLcid, coerce: false, out int nullRefHr));
        Assert.Equal(OleAut.E_INVALIDARG, nullRefHr);
        Assert.Equal(7, (int)untouched.Int64);
    }

    [WindowsFact]
    public void BugCrb056_ByRefVariants_TryWriteBack_handles_null_descriptor_safearray_cleanly()
    {
        // 1. Target VT_BYREF | VT_ARRAY | VT_I4 holding an existing array overwritten by null-descriptor SAFEARRAY.
        nint psaSlot = SafeArrays.Create(VarType.I4, (0, 2));
        using OwnedVariant arrTarget = ByRefVariants.CreateReference(VarType.Array | VarType.I4, (nint)(&psaSlot));
        NativeVariant nullArray = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = 0 };
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(arrTarget.Pointer, &nullArray, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal(0, psaSlot);
        }
        finally
        {
            if (psaSlot != 0)
            {
                _ = OleAut.SafeArrayDestroy(psaSlot);
            }
        }

        // 2. Locked target array rejects null-descriptor overwrite with DISP_E_ARRAYISLOCKED and keeps target intact.
        nint lockedPsa = SafeArrays.Create(VarType.I4, (0, 1));
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(lockedPsa));
        nint lockedSlot = lockedPsa;
        using OwnedVariant lockedTarget = ByRefVariants.CreateReference(VarType.Array | VarType.I4, (nint)(&lockedSlot));
        try
        {
            Assert.False(ByRefVariants.TryWriteBack(lockedTarget.Pointer, &nullArray, EnUsLcid, coerce: false, out int lockHr));
            Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, lockHr);
            Assert.Equal(lockedPsa, lockedSlot);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(lockedPsa));
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(lockedPsa));
        }

        // 3. Target VT_BYREF | VT_VARIANT overwritten by null-descriptor SAFEARRAY via VT_BYREF | VT_ARRAY | VT_I4.
        nint nullPsaHandle = 0;
        NativeVariant byRefNullArr = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.Array | VarType.I4),
            Pointer = (nint)(&nullPsaHandle),
        };
        NativeVariant varSlot = default;
        OleAut.VariantInit(&varSlot);
        varSlot.Vt = (ushort)VarType.Bstr;
        varSlot.Pointer = OwnedVariant.FromText("clear-me").TransferBstr();
        using OwnedVariant varTarget = ByRefVariants.CreateReference(VarType.Variant, (nint)(&varSlot));
        try
        {
            Assert.True(ByRefVariants.TryWriteBack(varTarget.Pointer, &byRefNullArr, EnUsLcid, coerce: false, out int hr));
            Assert.Equal(OleAut.S_OK, hr);
            Assert.Equal((ushort)(VarType.Array | VarType.I4), varSlot.Vt);
            Assert.Equal(0, varSlot.Pointer);
        }
        finally
        {
            _ = OleAut.VariantClear(&varSlot);
        }
    }

    [Fact]
    public void BugCrb056_StandIns_VariantCopyInd_guards_nulls_and_prevents_self_aliased_uaf()
    {
        OleAutTable stand = StandIns.Table;

        // 1. Null dest, null src, and null ByRef referent all return E_INVALIDARG.
        NativeVariant dummy = default;
        NativeVariant nullRef = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = 0 };
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(null, &dummy));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(&dummy, null));
        Assert.Equal(OleAut.E_INVALIDARG, stand.VariantCopyInd(&dummy, &nullRef));

        // 2. Self-aliased VT_BYREF | VT_BSTR pointing at &dest.Pointer must copy BEFORE Clear(dest) (no UAF!).
        byte[] payload = [(byte)'H', 0, 0, 0, (byte)'i', 0, 0xAB]; // embedded NUL + odd byte count
        nint initialBstr;
        fixed (byte* p = payload)
        {
            initialBstr = stand.SysAllocStringByteLen(p, (uint)payload.Length);
        }
        NativeVariant destBstr = new() { Vt = (ushort)VarType.Bstr, Pointer = initialBstr };
        NativeVariant selfByRefBstr = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.Bstr),
            Pointer = (nint)(&destBstr.Pointer),
        };
        try
        {
            Assert.Equal(OleAut.S_OK, stand.VariantCopyInd(&destBstr, &selfByRefBstr));
            Assert.Equal((ushort)VarType.Bstr, destBstr.Vt);
            Assert.NotEqual(0, destBstr.Pointer);
            uint outLen = stand.SysStringByteLen(destBstr.Pointer);
            Assert.Equal((uint)payload.Length, outLen);
            byte[] copied = new ReadOnlySpan<byte>((void*)destBstr.Pointer, (int)outLen).ToArray();
            Assert.Equal(payload, copied);
        }
        finally
        {
            _ = stand.VariantClear(&destBstr);
        }

        // 3. Self-aliased VT_BYREF | VT_DISPATCH pointing at &dest.Pointer holding the SOLE reference (RefCount == 1):
        // AddRef MUST run before Clear(dest)'s Release so RefCount never hits 0 (zero UAF!).
        using var soleObj = new RefCountedTestObject();
        Assert.Equal(1, soleObj.RefCount);
        NativeVariant destDisp = new() { Vt = (ushort)VarType.Dispatch, Pointer = soleObj.Pointer };
        NativeVariant selfByRefDisp = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.Dispatch),
            Pointer = (nint)(&destDisp.Pointer),
        };
        // Transfer the test's sole reference temporarily into destDisp (RefCount == 1).
        Assert.Equal(OleAut.S_OK, stand.VariantCopyInd(&destDisp, &selfByRefDisp));
        Assert.False(soleObj.HitZero);
        Assert.Equal(1, soleObj.RefCount);
        Assert.Equal((ushort)VarType.Dispatch, destDisp.Vt);
        Assert.Equal(soleObj.Pointer, destDisp.Pointer);
        // Re-add one ref for soleObj.Dispose() and clear destDisp cleanly.
        _ = OleAut.AddRef(soleObj.Pointer);
        Assert.Equal(OleAut.S_OK, stand.VariantClear(&destDisp));
        Assert.Equal(1, soleObj.RefCount);

        // 4. Self-aliased VT_BYREF | VT_ARRAY | VT_I4 pointing at &dest.Pointer stages array copy before Clear(dest).
        SafeArrayBound bound = new() { Count = 2, Lower = 0 };
        nint psa = stand.SafeArrayCreate((ushort)VarType.I4, 1, &bound);
        void* dataPtr = null;
        Assert.Equal(OleAut.S_OK, stand.SafeArrayAccessData(psa, &dataPtr));
        ((int*)dataPtr)[0] = 42;
        ((int*)dataPtr)[1] = 84;
        Assert.Equal(OleAut.S_OK, stand.SafeArrayUnaccessData(psa));

        NativeVariant destArr = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = psa };
        NativeVariant selfByRefArr = new()
        {
            Vt = (ushort)(VarType.ByRef | VarType.Array | VarType.I4),
            Pointer = (nint)(&destArr.Pointer),
        };
        try
        {
            Assert.Equal(OleAut.S_OK, stand.VariantCopyInd(&destArr, &selfByRefArr));
            Assert.Equal((ushort)(VarType.Array | VarType.I4), destArr.Vt);
            Assert.NotEqual(0, destArr.Pointer);
            void* copiedData = null;
            Assert.Equal(OleAut.S_OK, stand.SafeArrayAccessData(destArr.Pointer, &copiedData));
            Assert.Equal(42, ((int*)copiedData)[0]);
            Assert.Equal(84, ((int*)copiedData)[1]);
            Assert.Equal(OleAut.S_OK, stand.SafeArrayUnaccessData(destArr.Pointer));

            // Locking destArr causes Clear(dest) to return DISP_E_ARRAYISLOCKED, leaving destArr intact.
            Assert.Equal(OleAut.S_OK, stand.SafeArrayLock(destArr.Pointer));
            nint lockedHandle = destArr.Pointer;
            Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, stand.VariantCopyInd(&destArr, &selfByRefArr));
            Assert.Equal(lockedHandle, destArr.Pointer);
            Assert.Equal(OleAut.S_OK, stand.SafeArrayUnlock(destArr.Pointer));
        }
        finally
        {
            _ = stand.VariantClear(&destArr);
        }
    }

    private sealed class RefCountedTestObject : IDisposable
    {
        private static readonly nint* s_vtable = AllocateVtable();
        private readonly nint* _instance;
        private readonly GCHandle _handle;
        private int _refCount = 1;
        private bool _disposed;

        public RefCountedTestObject()
        {
            _handle = GCHandle.Alloc(this);
            _instance = (nint*)NativeMemory.AllocZeroed(2 * (nuint)sizeof(nint));
            _instance[0] = (nint)s_vtable;
            _instance[1] = GCHandle.ToIntPtr(_handle);
        }

        public nint Pointer => (nint)_instance;

        public int RefCount => Volatile.Read(ref _refCount);

        public bool HitZero { get; private set; }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _ = ReleaseManaged();
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
            NativeMemory.Free(_instance);
        }

        private uint AddRefManaged() => (uint)Interlocked.Increment(ref _refCount);

        private uint ReleaseManaged()
        {
            int count = Interlocked.Decrement(ref _refCount);
            if (count == 0)
            {
                HitZero = true;
            }
            return (uint)Math.Max(0, count);
        }

        private static nint* AllocateVtable()
        {
            nint* v = (nint*)NativeMemory.AllocZeroed(3 * (nuint)sizeof(nint));
            v[0] = (nint)(delegate* unmanaged[Stdcall]<nint*, Guid*, nint*, int>)&QueryInterface;
            v[1] = (nint)(delegate* unmanaged[Stdcall]<nint*, uint>)&AddRef;
            v[2] = (nint)(delegate* unmanaged[Stdcall]<nint*, uint>)&Release;
            return v;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(nint* self, Guid* riid, nint* ppv)
        {
            if (ppv is null)
            {
                return OleAut.E_INVALIDARG;
            }
            *ppv = (nint)self;
            var obj = (RefCountedTestObject)GCHandle.FromIntPtr(self[1]).Target!;
            _ = obj.AddRefManaged();
            return OleAut.S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(nint* self)
        {
            var obj = (RefCountedTestObject)GCHandle.FromIntPtr(self[1]).Target!;
            return obj.AddRefManaged();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(nint* self)
        {
            var obj = (RefCountedTestObject)GCHandle.FromIntPtr(self[1]).Target!;
            return obj.ReleaseManaged();
        }
    }
}
