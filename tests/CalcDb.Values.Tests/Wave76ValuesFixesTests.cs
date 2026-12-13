using System.Runtime.CompilerServices;

using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Values.Tests;

/// <summary>
/// Regression tests for BUG-CRB-121 (OwnedVariant finalizer with MTA COM safety and ChangeType Empty state,
/// ScalarOutcome.Clear across all owned Automation payloads, ValueCapture reservation release / CopyElementwise
/// overflow &amp; allocation catches / SafeArrayAccessData checks, and ScalarLiterals VT_I4 sign extension).
/// </summary>
public sealed unsafe class Wave76ValuesFixesTests
{
    [Fact]
    public void OwnedVariant_finalizer_skips_COM_Release_on_MTA_finalizer_thread_and_explicit_Dispose_releases_COM()
    {
        using var directDisp = new TestObject();
        using var directUnk = new TestObject();
        using var arrayUnk = new TestObject();
        using var variantArrayUnk = new TestObject();

        // Leak OwnedVariants holding non-COM payloads (VT_BSTR, VT_ARRAY|VT_I4, VT_ARRAY|VT_VARIANT of scalars/BSTR)
        // and COM-bearing payloads (VT_DISPATCH, VT_UNKNOWN, VT_ARRAY|VT_UNKNOWN, VT_ARRAY|VT_VARIANT with VT_UNKNOWN).
        nint unkPsa = SafeArrays.Create(VarType.Unknown, (0, 1));
        *(nint*)SafeArrays.ElementPointer(unkPsa, 0) = arrayUnk.Pointer;

        nint varObjPsa = SafeArrays.Create(VarType.Variant, (0, 1));
        var varElem = (NativeVariant*)SafeArrays.ElementPointer(varObjPsa, 0);
        varElem->Vt = (ushort)VarType.Unknown;
        varElem->Pointer = variantArrayUnk.Pointer;

        LeakVariants(directDisp.Pointer, directUnk.Pointer, unkPsa, varObjPsa);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Finalizer must NOT call IUnknown::Release on STA COM interfaces or object-bearing SAFEARRAYs from the MTA
        // finalizer thread.
        Assert.Equal(1, directDisp.RefCount);
        Assert.Equal(1, directUnk.RefCount);
        Assert.Equal(1, arrayUnk.RefCount);
        Assert.Equal(1, variantArrayUnk.RefCount);

        // Detach test object pointers and clean up the leaked SAFEARRAY descriptors owned by the test.
        *(nint*)SafeArrays.ElementPointer(unkPsa, 0) = 0;
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(unkPsa));
        varElem->Vt = (ushort)VarType.Empty;
        varElem->Pointer = 0;
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(varObjPsa));

        // Explicit Dispose() on the caller's thread MUST release COM interfaces cleanly.
        _ = OleAut.AddRef(directDisp.Pointer);
        Assert.Equal(2, directDisp.RefCount);
        using (OwnedVariant owned = OwnedVariant.TakeObject(directDisp.Pointer, VarType.Dispatch))
        {
            Assert.Equal(OwnershipState.Owned, owned.State);
        }
        Assert.Equal(1, directDisp.RefCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeakVariants(nint dispPtr, nint unkPtr, nint unkPsa, nint varObjPsa)
    {
        _ = OwnedVariant.FromText("leaked-bstr-payload");
        _ = OwnedVariant.TakeArray(SafeArrays.Create(VarType.I4, (0, 4)), VarType.I4);

        nint varNonComPsa = SafeArrays.Create(VarType.Variant, (0, 2));
        var e0 = (NativeVariant*)SafeArrays.ElementPointer(varNonComPsa, 0);
        e0->Vt = (ushort)VarType.I4;
        e0->Int64 = 123;
        var e1 = (NativeVariant*)SafeArrays.ElementPointer(varNonComPsa, 1);
        e1->Vt = (ushort)VarType.Bstr;
        e1->Pointer = AllocBstr("nested-bstr");
        _ = OwnedVariant.TakeArray(varNonComPsa, VarType.Variant);

        _ = OwnedVariant.TakeObject(dispPtr, VarType.Dispatch);
        _ = OwnedVariant.TakeObject(unkPtr, VarType.Unknown);
        _ = OwnedVariant.TakeArray(unkPsa, VarType.Unknown);
        _ = OwnedVariant.TakeArray(varObjPsa, VarType.Variant);
    }

    [WindowsFact]
    public void OwnedVariant_ChangeType_sets_Empty_state_for_VT_EMPTY_target()
    {
        using OwnedVariant src = OwnedVariant.FromInt32(42);
        using OwnedVariant? toEmpty = OwnedVariant.ChangeType(src.Pointer, VarType.Empty, 1033, out int hrEmpty);
        Assert.Equal(OleAut.S_OK, hrEmpty);
        Assert.NotNull(toEmpty);
        Assert.Equal(VarType.Empty, toEmpty.Type);
        Assert.Equal(OwnershipState.Empty, toEmpty.State);

        using OwnedVariant? toBstr = OwnedVariant.ChangeType(src.Pointer, VarType.Bstr, 1033, out int hrBstr);
        Assert.Equal(OleAut.S_OK, hrBstr);
        Assert.NotNull(toBstr);
        Assert.Equal(VarType.Bstr, toBstr.Type);
        Assert.Equal(OwnershipState.Owned, toBstr.State);
    }

    [Fact]
    public void ScalarOutcome_Clear_releases_all_owned_Automation_payloads_and_ignores_ByRef_and_scalars()
    {
        // VT_BSTR
        ScalarOutcome bstrOutcome = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = AllocBstr("clear-me") });
        bstrOutcome.Clear();

        // VT_DISPATCH and VT_UNKNOWN
        using var dispObj = new TestObject();
        _ = OleAut.AddRef(dispObj.Pointer);
        Assert.Equal(2, dispObj.RefCount);
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = dispObj.Pointer }).Clear();
        Assert.Equal(1, dispObj.RefCount);

        using var unkObj = new TestObject();
        _ = OleAut.AddRef(unkObj.Pointer);
        Assert.Equal(2, unkObj.RefCount);
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unkObj.Pointer }).Clear();
        Assert.Equal(1, unkObj.RefCount);

        // VT_ARRAY | VT_I4 (note VarTypes.IsPlainScalar(VT_ARRAY | VT_I4) is true because it checks Base(vt)!)
        nint i4Psa = SafeArrays.Create(VarType.I4, (0, 3));
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = i4Psa }).Clear();

        // VT_ARRAY | VT_UNKNOWN: proves Clear() actually calls VariantClear/SafeArrayDestroy on arrays.
        using var elemObj = new TestObject();
        _ = OleAut.AddRef(elemObj.Pointer);
        Assert.Equal(2, elemObj.RefCount);
        nint objPsa = SafeArrays.Create(VarType.Unknown, (0, 1));
        *(nint*)SafeArrays.ElementPointer(objPsa, 0) = elemObj.Pointer;
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Unknown), Pointer = objPsa }).Clear();
        Assert.Equal(1, elemObj.RefCount);

        // VT_BYREF | VT_UNKNOWN must NOT release the borrowed referent.
        using var byRefObj = new TestObject();
        nint rawPtr = byRefObj.Pointer;
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.Unknown), Pointer = (nint)(&rawPtr) }).Clear();
        Assert.Equal(1, byRefObj.RefCount);

        // Plain scalars, VT_EMPTY, and failures are safe no-ops.
        ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = -7 }).Clear();
        ScalarOutcome.Of(default).Clear();
        ScalarOutcome.Fail(ScalarFailure.Ace(AceError.Overflow, 0, ScalarOperation.Add)).Clear();
    }

    [Fact]
    public void ValueCapture_CopyElementwise_catches_Overflow_and_AllocationFailed_and_releases_budget_reservations()
    {
        // 1. CopyElementwise OverflowException -> CaptureFailureKind.InvalidSource with 0 budget retained.
        nint overflowPsa = SafeArrays.Create(VarType.Unknown, (0, 0), (0, 0), (0, 0));
        SafeArrayBound* overflowBounds = (SafeArrayBound*)((byte*)overflowPsa + TargetDeclarations.WindowsX64.SafeArray.BoundsOffset);
        var budget1 = new AllocationBudget(1_000_000);
        try
        {
            // 10_000_000^3 = 10^21 overflows Int64 in SafeArrays.ElementCount without allocating element memory.
            overflowBounds[0].Count = 10_000_000;
            overflowBounds[1].Count = 10_000_000;
            overflowBounds[2].Count = 10_000_000;

            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Unknown), Pointer = overflowPsa };
            CaptureResult res = ValueCapture.Capture(&src, CaptureContract.ByValue, budget1);
            Assert.False(res.Succeeded);
            Assert.Equal(CaptureBranch.ElementwiseCallout, res.Branch);
            Assert.Equal(CaptureFailureKind.InvalidSource, res.Failure!.Kind);
            Assert.Equal(0, budget1.Reserved);
        }
        finally
        {
            overflowBounds[0].Count = 0;
            overflowBounds[1].Count = 0;
            overflowBounds[2].Count = 0;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(overflowPsa));
        }

        // 2. CopyElementwise SafeArrayCreate OOM (AutomationServiceException) -> CaptureFailureKind.AllocationFailed
        //    with all reserved budget released.
        nint oomPsa = SafeArrays.Create(VarType.Unknown, (0, 0), (0, 0));
        SafeArrayBound* oomBounds = (SafeArrayBound*)((byte*)oomPsa + TargetDeclarations.WindowsX64.SafeArray.BoundsOffset);
        var budget2 = new AllocationBudget(long.MaxValue);
        try
        {
            // 1_000_000 * 1_000_000 = 10^12 elements * 8 bytes = 8 TB: fits Int64, reserves budget, fails SafeArrayCreate.
            oomBounds[0].Count = 1_000_000;
            oomBounds[1].Count = 1_000_000;

            var src = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Unknown), Pointer = oomPsa };
            CaptureResult res = ValueCapture.Capture(&src, CaptureContract.ByValue, budget2);
            Assert.False(res.Succeeded);
            Assert.Equal(CaptureBranch.ElementwiseCallout, res.Branch);
            Assert.Equal(CaptureFailureKind.AllocationFailed, res.Failure!.Kind);
            Assert.Equal(0, budget2.Reserved);
        }
        finally
        {
            oomBounds[0].Count = 0;
            oomBounds[1].Count = 0;
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(oomPsa));
        }

        // 3. CopyNoForeignCode releases partial reservations on mid-copy failure (2-element VT_ARRAY|VT_BSTR exhausting
        //    budget on the second element) and handles 0-element arrays without crashing.
        nint bstrPsa = SafeArrays.Create(VarType.Bstr, (0, 2));
        *(nint*)SafeArrays.ElementPointer(bstrPsa, 0) = AllocBstr("short");
        *(nint*)SafeArrays.ElementPointer(bstrPsa, 1) = AllocBstr(new string('X', 200));
        var budgetMid = new AllocationBudget(96); // enough for SAFEARRAY descriptor (48B) + first BSTR (16B), too small for second (406B)
        using (OwnedVariant srcBstrArr = OwnedVariant.TakeArray(bstrPsa, VarType.Bstr))
        {
            CaptureResult resMid = ValueCapture.Capture(srcBstrArr.Pointer, CaptureContract.ByValue, budgetMid);
            Assert.False(resMid.Succeeded);
            Assert.Equal(CaptureBranch.NoForeignCode, resMid.Branch);
            Assert.Equal(CaptureFailureKind.BudgetExhausted, resMid.Failure!.Kind);
            Assert.Equal(0, budgetMid.Reserved);
        }

        nint emptyI4 = SafeArrays.Create(VarType.I4, (0, 0));
        var budget3 = new AllocationBudget(1024);
        using (OwnedVariant srcEmpty = OwnedVariant.TakeArray(emptyI4, VarType.I4))
        {
            CaptureResult resEmpty = ValueCapture.Capture(srcEmpty.Pointer, CaptureContract.ByValue, budget3);
            Assert.True(resEmpty.Succeeded);
            Assert.Equal(CaptureBranch.NoForeignCode, resEmpty.Branch);
            resEmpty.Value!.Dispose();
        }
    }

    [Fact]
    public void ScalarLiterals_sign_extends_VT_I4_consistently_in_TryNumber_and_TryNegateInt32Min()
    {
        // TryNegateInt32Min must sign-extend int.MinValue into Int64 (-2147483648L), not zero-extend (+2147483648L).
        Assert.True(ScalarLiterals.TryNegateInt32Min("2147483648", out NativeVariant min));
        Assert.Equal((ushort)VarType.I4, min.Vt);
        Assert.Equal(int.MinValue, (int)min.Int64);
        Assert.Equal((long)int.MinValue, min.Int64);

        // TryNumber exact-Int32 integral and decimal/exponent forms store consistent sign-extended Int64 values.
        foreach ((string spelling, int expected) in new[]
        {
            ("0", 0),
            ("42", 42),
            ("2147483647", int.MaxValue),
            ("0.0", 0),
            ("1.0", 1),
            ("1E3", 1000),
            ("2147483647.0", int.MaxValue),
        })
        {
            Assert.True(ScalarLiterals.TryNumber(spelling, out NativeVariant v));
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(expected, (int)v.Int64);
            Assert.Equal((long)expected, v.Int64);
        }
    }

    private static nint AllocBstr(string text) =>
        Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));
}
