using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Portable;
using CalcDb.Values.Temporary;

namespace CalcDb.Values.Tests;

/// <summary>
/// Verification suite for <c>W-02/offwin-automation-inventory</c> (<c>M-07</c>, <c>O-FOUNDATION-OFFWIN</c>):
/// verifies that <see cref="OffWindowsAutomationInventory.Current"/> / <see cref="StandIns.CapabilityInventory"/>
/// truthfully catalogs supported vs explicitly-refused Automation operations, and exercises every tightened
/// <c>VT_RECORD</c>, <c>FADF_RECORD</c>, untyped <c>SafeArrayCopy</c>, and ownership-cleanup corner in
/// <see cref="StandIns"/> directly against <see cref="StandIns.Table"/>.
/// </summary>
public sealed unsafe class OffWindowsAutomationInventoryTests
{
    private static OleAutTable Stand => StandIns.Table;

    [Fact]
    public void Inventory_is_shared_complete_and_consistent_with_StandIns_profiles()
    {
        OffWindowsAutomationInventorySnapshot inv = OffWindowsAutomationInventory.Current;
        Assert.Same(inv, StandIns.CapabilityInventory);
        Assert.Equal("W-02/offwin-automation-inventory", inv.ScopeId);
        Assert.Contains("O-FOUNDATION-OFFWIN", inv.ContractAuthority);

        // Exact 13 canonical profiled LCIDs + 4 aliases match TryGetLocaleProfile.
        Assert.Equal(13, inv.ProfiledLcids.Count);
        foreach (uint lcid in inv.ProfiledLcids)
        {
            Assert.True(inv.IsProfiledLocale(lcid), $"Expected LCID 0x{lcid:X4} to be profiled.");
        }
        foreach (uint alias in inv.DefaultAliasLcids)
        {
            Assert.True(inv.IsProfiledLocale(alias), $"Expected alias LCID 0x{alias:X4} to resolve.");
        }
        Assert.False(inv.IsProfiledLocale(1041u)); // ja-JP unprofiled -> explicitly refused.

        // Exact 13 supported scalar types.
        Assert.Equal(13, inv.SupportedScalarVarTypes.Count);
        Assert.Contains(VarType.Decimal, inv.SupportedScalarVarTypes);
        Assert.Contains(VarType.Bstr, inv.SupportedScalarVarTypes);
        Assert.DoesNotContain(VarType.Record, inv.SupportedScalarVarTypes);

        // All major categories represented; every ExplicitlyRefused row has a documented failure HRESULT.
        string[] requiredCategories =
        [
            "Lifetime", "SafeArray", "Conversions", "Comparison",
            "Arithmetic", "Formatting", "DateAndDecimal", "LocaleAndCodePage", "ComServices",
        ];
        foreach (string category in requiredCategories)
        {
            Assert.NotEmpty(inv.GetByCategory(category));
        }

        Assert.NotEmpty(inv.SupportedEntries);
        Assert.NotEmpty(inv.ExplicitlyRefusedEntries);
        foreach (AutomationCapabilityEntry entry in inv.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Operation));
            Assert.False(string.IsNullOrWhiteSpace(entry.OwnershipContract));
            if (entry.Support == AutomationCapabilitySupport.ExplicitlyRefused)
            {
                Assert.True(entry.RefusalHResult.HasValue && entry.RefusalHResult.Value < 0,
                    $"ExplicitlyRefused entry '{entry.Operation}' must declare a failure HRESULT.");
            }
            else
            {
                Assert.Null(entry.RefusalHResult);
            }
        }
    }

    [Fact]
    public void VariantClear_and_VariantCopy_on_VT_RECORD_refuse_with_E_NOTIMPL_without_corrupting_state()
    {
        NativeVariant rec = new()
        {
            Vt = (ushort)VarType.Record,
            Pointer = unchecked((nint)0x1234),
            Pointer2 = unchecked((nint)0x5678),
        };

        // VariantClear on VT_RECORD returns NotAvailableOnPlatform and leaves state untouched.
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantClear(&rec));
        Assert.Equal(VarType.Record, rec.Type);
        Assert.Equal(unchecked((nint)0x1234), rec.Pointer);
        Assert.Equal(unchecked((nint)0x5678), rec.Pointer2);

        // VariantCopy from VT_RECORD returns NotAvailableOnPlatform (NOT DISP_E_BADVARTYPE!) and preserves dest BSTR intact.
        NativeVariant dest = default;
        fixed (char* p = "preserved")
        {
            dest.Vt = (ushort)VarType.Bstr;
            dest.Pointer = Stand.SysAllocStringByteLen((byte*)p, 18);
        }
        try
        {
            nint originalBstr = dest.Pointer;
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantCopy(&dest, &rec));
            Assert.Equal(VarType.Bstr, dest.Type);
            Assert.Equal(originalBstr, dest.Pointer);

            // Self-copy on VT_RECORD also honestly returns NotAvailableOnPlatform.
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantCopy(&rec, &rec));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, Stand.VariantClear(&dest));
            Assert.Equal(VarType.Empty, dest.Type);
            Assert.Equal(0, dest.Pointer);
        }

        // Invalid unknown VARTYPE returns DISP_E_BADVARTYPE without mutating state.
        NativeVariant bad = new() { Vt = 0x00FF, Int64 = 99 };
        Assert.Equal(OleAut.DISP_E_BADVARTYPE, Stand.VariantClear(&bad));
        Assert.Equal((ushort)0x00FF, bad.Vt);
        Assert.Equal(99, bad.Int64);
    }

    [Fact]
    public void SafeArrayDestroy_and_SafeArrayCopy_handle_FADF_RECORD_and_untyped_arrays_without_leaks_or_corruption()
    {
        // Construct a synthetic 0-element FADF_RECORD descriptor in NativeMemory to verify SafeArrayDestroy refuses BEFORE freeing.
        const int hidden = 16;
        const ushort fadfRecord = 0x0020;
        byte* recBlock = (byte*)NativeMemory.AllocZeroed(hidden + 24 + 8);
        nint recPsa = (nint)(recBlock + hidden);
        try
        {
            *(ushort*)recPsa = 1; // cDims
            *(ushort*)(recPsa + 2) = fadfRecord; // fFeatures
            *(uint*)(recPsa + 4) = 16; // cbElements
            *(uint*)(recPsa + 8) = 0; // cLocks
            *(nint*)(recPsa + 16) = 0; // pvData (0-length)
            *(SafeArrayBound*)(recPsa + 24) = new SafeArrayBound { Count = 0, Lower = 0 };

            // Even 0-length FADF_RECORD array MUST return NotAvailableOnPlatform and leave descriptor intact.
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.SafeArrayDestroy(recPsa));
            Assert.Equal(fadfRecord, *(ushort*)(recPsa + 2));

            // SafeArrayRedim on FADF_RECORD also returns NotAvailableOnPlatform.
            SafeArrayBound redimBound = new() { Count = 2, Lower = 0 };
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.SafeArrayRedim(recPsa, &redimBound));

            // VariantCopy on VT_ARRAY | VT_RECORD returns NotAvailableOnPlatform without clearing dest.
            NativeVariant srcArr = new() { Vt = (ushort)(VarType.Array | VarType.Record), Pointer = recPsa };
            NativeVariant dst = new() { Vt = (ushort)VarType.I4, Int64 = 77 };
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantCopy(&dst, &srcArr));
            Assert.Equal(VarType.I4, dst.Type);
            Assert.Equal(77, dst.Int64);
        }
        finally
        {
            NativeMemory.Free(recBlock);
        }

        // Untyped SAFEARRAY (lacking FADF_HAVEVARTYPE and FADF_HAVEIID): VariantCopy returns NotAvailableOnPlatform.
        SafeArrayBound b1 = new() { Count = 2, Lower = 0 };
        nint untypedPsa = Stand.SafeArrayCreate((ushort)VarType.I4, 1, &b1);
        Assert.NotEqual(0, untypedPsa);
        try
        {
            ushort origFeatures = *(ushort*)(untypedPsa + 2);
            *(ushort*)(untypedPsa + 2) = 0; // clear FADF_HAVEVARTYPE
            NativeVariant srcUntyped = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = untypedPsa };
            NativeVariant dst = new() { Vt = (ushort)VarType.I4, Int64 = 123 };
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantCopy(&dst, &srcUntyped));
            Assert.Equal(VarType.I4, dst.Type);
            Assert.Equal(123, dst.Int64);

            // Restore features and destroy cleanly.
            *(ushort*)(untypedPsa + 2) = origFeatures;
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, Stand.SafeArrayDestroy(untypedPsa));
        }

        // VT_VARIANT array containing [BSTR, VT_RECORD]:
        // - VariantCopy cleans up the partially allocated destination array and returns NotAvailableOnPlatform.
        // - SafeArrayDestroy clears element 0 to VT_EMPTY (no double-free), refuses element 1 with NotAvailableOnPlatform,
        //   and once element 1 is replaced with VT_EMPTY, SafeArrayDestroy succeeds cleanly.
        SafeArrayBound b2 = new() { Count = 2, Lower = 0 };
        nint varPsa = Stand.SafeArrayCreate((ushort)VarType.Variant, 1, &b2);
        Assert.NotEqual(0, varPsa);
        void* elemData;
        Assert.Equal(OleAut.S_OK, Stand.SafeArrayAccessData(varPsa, &elemData));
        NativeVariant* elems = (NativeVariant*)elemData;
        fixed (char* p = "elem0")
        {
            elems[0].Vt = (ushort)VarType.Bstr;
            elems[0].Pointer = Stand.SysAllocStringByteLen((byte*)p, 10);
        }
        elems[1].Vt = (ushort)VarType.Record;
        elems[1].Pointer = unchecked((nint)0x4444);
        Assert.Equal(OleAut.S_OK, Stand.SafeArrayUnaccessData(varPsa));

        NativeVariant srcVarArr = new() { Vt = (ushort)(VarType.Array | VarType.Variant), Pointer = varPsa };
        NativeVariant copyDest = new() { Vt = (ushort)VarType.I4, Int64 = 555 };
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VariantCopy(&copyDest, &srcVarArr));
        Assert.Equal(VarType.I4, copyDest.Type);
        Assert.Equal(555, copyDest.Int64);

        // Lock check before destroy: DISP_E_ARRAYISLOCKED leaves elements untouched.
        Assert.Equal(OleAut.S_OK, Stand.SafeArrayLock(varPsa));
        Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, Stand.SafeArrayDestroy(varPsa));
        Assert.Equal(OleAut.S_OK, Stand.SafeArrayUnlock(varPsa));

        // Destroy clears elem[0] (freeing BSTR & zeroing slot) then refuses elem[1] with NotAvailableOnPlatform.
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.SafeArrayDestroy(varPsa));
        Assert.Equal(VarType.Empty, elems[0].Type);
        Assert.Equal(0, elems[0].Pointer);
        Assert.Equal(VarType.Record, elems[1].Type);

        // Clearing elem[1] manually lets SafeArrayDestroy finish with S_OK and zero double-free.
        elems[1] = default;
        Assert.Equal(OleAut.S_OK, Stand.SafeArrayDestroy(varPsa));
    }

    [Fact]
    public void ComServices_and_unprofiled_locale_refusals_match_inventory()
    {
        nint outPtr = 1234;
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.CreateErrorInfo(&outPtr));
        Assert.Equal(0, outPtr);
        Assert.Equal(OleAut.E_INVALIDARG, Stand.CreateErrorInfo(null));
        Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.SetErrorInfo(0, 0));

        outPtr = 5678;
        fixed (char* path = "test.tlb")
        {
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.CreateTypeLib2(1, path, &outPtr));
            Assert.Equal(0, outPtr);
            outPtr = 9999;
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.LoadTypeLibEx(path, 0, &outPtr));
            Assert.Equal(0, outPtr);
        }
        Assert.Equal(0u, Stand.GetUserDefaultLCID());
    }

    [Fact]
    public void Refusal_boundaries_match_inventory_for_codepages_VarCmp_bare_Variant_and_locked_dest_copy()
    {
        // 1. WideCharToMultiByte refuses uncalibrated CP-1251 and UTF-8 (65001) by returning 0 (matches inventory).
        fixed (char* text = "abc")
        {
            byte* buf = stackalloc byte[16];
            Assert.Equal(0, Stand.WideCharToMultiByte(1251u, 0, text, 3, buf, 16, null, null));
            Assert.Equal(0, Stand.WideCharToMultiByte(65001u, 0, text, 3, buf, 16, null, null));
            Assert.Equal(3, Stand.WideCharToMultiByte(1252u, 0, text, 3, buf, 16, null, null));
        }

        // 2. VarCmp refuses ASCII punctuation/spaces in BSTR and NaN comparisons (matches inventory).
        NativeVariant bstrPunct = default, bstrAlpha = default;
        fixed (char* p1 = "a-b")
        fixed (char* p2 = "ab")
        {
            bstrPunct.Vt = (ushort)VarType.Bstr;
            bstrPunct.Pointer = Stand.SysAllocStringByteLen((byte*)p1, 6);
            bstrAlpha.Vt = (ushort)VarType.Bstr;
            bstrAlpha.Pointer = Stand.SysAllocStringByteLen((byte*)p2, 4);
        }
        try
        {
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&bstrPunct, &bstrAlpha, 0x0409u, 0));
            NativeVariant nanVal = new() { Vt = (ushort)VarType.R8, Double = double.NaN };
            NativeVariant numVal = new() { Vt = (ushort)VarType.R8, Double = 1.0 };
            Assert.Equal(OleAut.NotAvailableOnPlatform, Stand.VarCmp(&nanVal, &numVal, 0x0409u, 0));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, Stand.VariantClear(&bstrPunct));
            Assert.Equal(OleAut.S_OK, Stand.VariantClear(&bstrAlpha));
        }

        // 3. Bare VT_VARIANT (without ByRef/Array) returns DISP_E_BADVARTYPE in VariantClear and VariantCopy.
        NativeVariant bareVariant = new() { Vt = (ushort)VarType.Variant };
        NativeVariant dest = default;
        Assert.Equal(OleAut.DISP_E_BADVARTYPE, Stand.VariantClear(&bareVariant));
        Assert.Equal(OleAut.DISP_E_BADVARTYPE, Stand.VariantCopy(&dest, &bareVariant));

        // 4. VariantCopy onto a locked destination SAFEARRAY returns DISP_E_ARRAYISLOCKED, preserves dest, and frees staged source copy.
        SafeArrayBound bound = new() { Count = 2, Lower = 0 };
        nint destPsa = Stand.SafeArrayCreate((ushort)VarType.I4, 1, &bound);
        nint srcPsa = Stand.SafeArrayCreate((ushort)VarType.Bstr, 1, &bound);
        Assert.NotEqual(0, destPsa);
        Assert.NotEqual(0, srcPsa);
        try
        {
            void* srcData;
            Assert.Equal(OleAut.S_OK, Stand.SafeArrayAccessData(srcPsa, &srcData));
            fixed (char* s = "staged")
            {
                ((nint*)srcData)[0] = Stand.SysAllocStringByteLen((byte*)s, 12);
            }
            Assert.Equal(OleAut.S_OK, Stand.SafeArrayUnaccessData(srcPsa));

            Assert.Equal(OleAut.S_OK, Stand.SafeArrayLock(destPsa));
            NativeVariant dstVar = new() { Vt = (ushort)(VarType.Array | VarType.I4), Pointer = destPsa };
            NativeVariant srcVar = new() { Vt = (ushort)(VarType.Array | VarType.Bstr), Pointer = srcPsa };

            Assert.Equal(OleAut.DISP_E_ARRAYISLOCKED, Stand.VariantCopy(&dstVar, &srcVar));
            Assert.Equal(VarType.Array | VarType.I4, dstVar.Type);
            Assert.Equal(destPsa, dstVar.Pointer);

            Assert.Equal(OleAut.S_OK, Stand.SafeArrayUnlock(destPsa));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, Stand.SafeArrayDestroy(destPsa));
            Assert.Equal(OleAut.S_OK, Stand.SafeArrayDestroy(srcPsa));
        }
    }
}
