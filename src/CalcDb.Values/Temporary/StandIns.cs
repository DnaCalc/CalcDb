// TEMPORARY (owner decision 2026-11-20, docs/work/oleaut32-usage.md "Temporary C# stand-ins"): C# stand-ins for a small
// part of oleaut32, so the value layer builds and runs where no oleaut32 loads, until the cross-platform oleaut32-compatible
// library (the CalcVBA brief) exists. They are bound only where OleAutTable.TryPlatform fails: on Windows CalcDb always uses
// the real oleaut32, and the two allocators are never mixed in one process. They implement oleaut32's own signatures with
// the layouts of TargetDeclarations.WindowsX64. Anything they do not cover answers OleAut.NotAvailableOnPlatform, never an
// approximation. StandInComparisonTests runs the same calls through them and the real oleaut32 and compares the bytes.
// Removed when the cross-platform library replaces them.
using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values.Portable;

namespace CalcDb.Values.Temporary;

/// <summary>The temporary oleaut32 stand-ins (see the file header): BSTR, VARIANT lifetime, SAFEARRAY access, a few conversions.</summary>
internal static unsafe partial class StandIns
{
    // SAFEARRAY features (oaidl.h).
    private const ushort FadfFixedSize = 0x0010, FadfRecord = 0x0020, FadfHaveIid = 0x0040, FadfHaveVartype = 0x0080,
        FadfBstr = 0x0100, FadfUnknown = 0x0200, FadfDispatch = 0x0400, FadfVariant = 0x0800;

    private const ushort VariantAlphaBool = 0x0002;

    /// <summary>Bytes before a SAFEARRAY descriptor: room for an IID, whose last four bytes hold the element VARTYPE.</summary>
    private const int Hidden = 16;

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");

    private static readonly double[] DecimalDoublePow10 =
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9,
        1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19,
        1e20, 1e21, 1e22, 1e23, 1e24, 1e25, 1e26, 1e27, 1e28,
    ];

    /// <summary>The stand-ins as one table, for the binding and for the comparison test.</summary>
    public static OleAutTable Table { get; } = Build();

    private static OleAutTable Build() => new()
    {
        VariantInit = &VariantInit,
        VariantClear = &VariantClear,
        VariantCopy = &VariantCopy,
        VariantCopyInd = &VariantCopyInd,
        VariantChangeTypeEx = &VariantChangeTypeEx,
        VarAdd = &VarAdd,
        VarSub = &VarSub,
        VarMul = &VarMul,
        VarDiv = &VarDiv,
        VarIdiv = &VarIdiv,
        VarMod = &VarMod,
        VarPow = &VarPow,
        VarNeg = &VarNeg,
        VarAbs = &VarAbs,
        VarInt = &VarInt,
        VarFix = &VarFix,
        VarRound = &VarRound,
        VarCmp = &VarCmp,
        SysAllocStringByteLen = &SysAllocStringByteLen,
        SysStringByteLen = &SysStringByteLen,
        SysStringLen = &SysStringLen,
        SysFreeString = &SysFreeString,
        SafeArrayCreate = &SafeArrayCreate,
        SafeArrayDestroy = &SafeArrayDestroy,
        SafeArrayGetDim = &SafeArrayGetDim,
        SafeArrayGetElemsize = &SafeArrayGetElemsize,
        SafeArrayGetLBound = &SafeArrayGetLBound,
        SafeArrayGetUBound = &SafeArrayGetUBound,
        SafeArrayGetVartype = &SafeArrayGetVartype,
        SafeArrayLock = &SafeArrayLock,
        SafeArrayUnlock = &SafeArrayUnlock,
        SafeArrayPtrOfIndex = &SafeArrayPtrOfIndex,
        SafeArrayAccessData = &SafeArrayAccessData,
        SafeArrayUnaccessData = &SafeArrayUnaccessData,
        SafeArrayRedim = &SafeArrayRedim,
        VarDecFromStr = &VarDecFromStr,
        VarBstrFromDec = &VarBstrFromDec,
        CreateErrorInfo = &CreateErrorInfo,
        SetErrorInfo = &SetErrorInfo,
        CreateTypeLib2 = &CreateTypeLib2,
        LoadTypeLibEx = &LoadTypeLibEx,
        VarFormat = &VarFormat,
        VarFormatNumber = &VarFormatNumber,
        VarFormatCurrency = &VarFormatCurrency,
        VarFormatPercent = &VarFormatPercent,
        VarFormatDateTime = &VarFormatDateTime,
        VarWeekdayName = &VarWeekdayName,
        VarMonthName = &VarMonthName,
        VarUdateFromDate = &VarUdateFromDate,
        VarDateFromUdate = &VarDateFromUdate,
        VarDateFromStr = &VarDateFromStr,
        GetUserDefaultLCID = &GetUserDefaultLCID,
        GetLocaleInfoW = &GetLocaleInfoW,
        IsValidLocale = &IsValidLocale,
        LCMapStringA = &LCMapStringA,
        LCMapStringW = &LCMapStringW,
        WideCharToMultiByte = &WideCharToMultiByte,
        MultiByteToWideChar = &MultiByteToWideChar,
    };

    // ---- BSTR -----------------------------------------------------------------------------------------------------------

    /// <summary>A 32-bit byte count, the payload, then a two-byte terminator; the result points at the payload.</summary>
    [UnmanagedCallersOnly]
    private static nint SysAllocStringByteLen(byte* psz, uint len)
    {
        if (len > int.MaxValue - 16)
        {
            return 0;
        }
        byte* block = (byte*)NativeMemory.Alloc(len + 6);
        *(uint*)block = len;
        byte* payload = block + 4;
        if (psz is not null)
        {
            Buffer.MemoryCopy(psz, payload, len, len);
        }
        else
        {
            new Span<byte>(payload, (int)len).Clear();
        }
        payload[len] = 0;
        payload[len + 1] = 0;
        return (nint)payload;
    }

    [UnmanagedCallersOnly]
    private static uint SysStringByteLen(nint bstr) => ByteLen(bstr);

    [UnmanagedCallersOnly]
    private static uint SysStringLen(nint bstr) => ByteLen(bstr) / 2;

    [UnmanagedCallersOnly]
    private static void SysFreeString(nint bstr) => FreeBstr(bstr);

    private static uint ByteLen(nint bstr) => bstr == 0 ? 0 : *(uint*)(bstr - 4);

    private static void FreeBstr(nint bstr)
    {
        if (bstr != 0)
        {
            NativeMemory.Free((byte*)bstr - 4);
        }
    }

    private static nint CopyBstr(nint bstr)
    {
        if (bstr == 0)
        {
            return 0;
        }
        uint len = ByteLen(bstr);
        byte* block = (byte*)NativeMemory.Alloc(len + 6);
        Buffer.MemoryCopy((byte*)bstr - 4, block, len + 6, len + 6);
        return (nint)(block + 4);
    }

    private static nint BstrOf(ReadOnlySpan<char> text)
    {
        uint len = (uint)text.Length * 2;
        byte* block = (byte*)NativeMemory.Alloc(len + 6);
        *(uint*)block = len;
        text.CopyTo(new Span<char>(block + 4, text.Length));
        *(char*)(block + 4 + len) = '\0';
        return (nint)(block + 4);
    }

    // ---- VARIANT lifetime -----------------------------------------------------------------------------------------------

    /// <summary>oleaut32 writes all 24 bytes (StandInComparisonTests), not only the tag.</summary>
    [UnmanagedCallersOnly]
    private static void VariantInit(NativeVariant* v)
    {
        if (v is not null)
        {
            *v = default;
        }
    }

    [UnmanagedCallersOnly]
    private static int VariantClear(NativeVariant* v) => v is null ? OleAut.E_INVALIDARG : Clear(v);

    private static int Clear(NativeVariant* v)
    {
        var vt = (VarType)v->Vt;
        if ((vt & VarType.ByRef) != 0)
        {
            v->Vt = (ushort)VarType.Empty;
            return OleAut.S_OK;
        }
        if ((vt & VarType.Array) != 0)
        {
            if (v->Pointer != 0)
            {
                int hr = Destroy(v->Pointer);
                if (hr != OleAut.S_OK)
                {
                    return hr;
                }
                v->Pointer = 0;
            }
            v->Vt = (ushort)VarType.Empty;
            return OleAut.S_OK;
        }
        switch (vt)
        {
            case VarType.Bstr:
                FreeBstr(v->Pointer);
                v->Pointer = 0;
                break;
            case VarType.Unknown or VarType.Dispatch:
                if (v->Pointer != 0)
                {
                    _ = OleAut.Release(v->Pointer);
                    v->Pointer = 0;
                }
                break;
            case VarType.Record:
                return OleAut.NotAvailableOnPlatform;
            case VarType.Variant:
                return OleAut.DISP_E_BADVARTYPE;
            default:
                if (ElementSize(vt) == 0 && vt is not (VarType.Empty or VarType.Null))
                {
                    return OleAut.DISP_E_BADVARTYPE;
                }
                break;
        }
        v->Vt = (ushort)VarType.Empty;
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int VariantCopy(NativeVariant* dest, NativeVariant* src) =>
        dest is null || src is null ? OleAut.E_INVALIDARG : Copy(dest, src);

    private static int Copy(NativeVariant* dest, NativeVariant* src)
    {
        var vt = (VarType)src->Vt;
        // Check VT_RECORD before ElementSize(vt) == 0 so VariantCopy returns NotAvailableOnPlatform rather than DISP_E_BADVARTYPE (M-07).
        if (vt == VarType.Record)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (vt == VarType.Variant ||
            ((vt & VarType.ByRef) == 0 && (vt & VarType.Array) == 0 && vt is not (VarType.Empty or VarType.Null) && ElementSize(vt) == 0))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (dest == src)
        {
            return OleAut.S_OK;
        }
        // Stage owned payloads (SAFEARRAY copy / BSTR copy / COM AddRef) BEFORE Clear(dest)
        // so aliased or locked targets never trigger UAF or lose their existing payload on failure.
        NativeVariant copy = *src;
        if ((vt & VarType.ByRef) == 0)
        {
            if ((vt & VarType.Array) != 0)
            {
                if (src->Pointer != 0)
                {
                    int hr = CopyArray(src->Pointer, out nint array);
                    if (hr != OleAut.S_OK)
                    {
                        return hr;
                    }
                    copy.Pointer = array;
                }
            }
            else if (vt == VarType.Bstr)
            {
                copy.Pointer = CopyBstr(src->Pointer);
                if (src->Pointer != 0 && copy.Pointer == 0)
                {
                    return OleAut.E_OUTOFMEMORY;
                }
            }
            else if (vt is VarType.Unknown or VarType.Dispatch && src->Pointer != 0)
            {
                _ = OleAut.AddRef(src->Pointer);
            }
        }
        int clear = Clear(dest);
        if (clear != OleAut.S_OK)
        {
            if ((vt & VarType.ByRef) == 0)
            {
                _ = Clear(&copy);
            }
            return clear;
        }
        *dest = copy;
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int VariantCopyInd(NativeVariant* dest, NativeVariant* src)
    {
        if (dest is null || src is null)
        {
            return OleAut.E_INVALIDARG;
        }
        var vt = (VarType)src->Vt;
        if ((vt & VarType.ByRef) == 0)
        {
            return Copy(dest, src);
        }
        VarType target = vt & ~VarType.ByRef;
        void* reference = (void*)src->Pointer;
        if (reference is null)
        {
            return OleAut.E_INVALIDARG;
        }
        NativeVariant value = default;
        if (target == VarType.Variant)
        {
            var inner = (NativeVariant*)reference;
            if ((inner->Vt & (ushort)VarType.ByRef) != 0)
            {
                return OleAut.NotAvailableOnPlatform;
            }
            return Copy(dest, inner);
        }
        if ((target & VarType.Array) != 0)
        {
            // Stage array copy BEFORE Clear(dest) so self-aliased VT_BYREF | VT_ARRAY pointing at &dest->Pointer
            // never triggers UAF or corrupts a locked destination array (II-13 §9, T-INT-37).
            nint psa = *(nint*)reference;
            value.Vt = (ushort)target;
            if (psa != 0)
            {
                int hr = CopyArray(psa, out nint copied);
                if (hr != OleAut.S_OK)
                {
                    return hr;
                }
                value.Pointer = copied;
            }
            int clearArr = Clear(dest);
            if (clearArr != OleAut.S_OK)
            {
                _ = Clear(&value);
                return clearArr;
            }
            *dest = value;
            return OleAut.S_OK;
        }
        int size = ElementSize(target);
        if (target is VarType.Record or VarType.Decimal || size == 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        value.Vt = (ushort)target;
        Buffer.MemoryCopy(reference, &value.Int64, 8, size);
        // Stage owned payloads (BSTR copy / COM AddRef) BEFORE Clear(dest) so self-aliased
        // VT_BYREF | VT_BSTR or VT_BYREF | VT_DISPATCH/VT_UNKNOWN pointing at &dest->Pointer
        // never triggers a use-after-free (II-13 §9, T-INT-37).
        if (target == VarType.Bstr)
        {
            value.Pointer = CopyBstr(value.Pointer);
        }
        else if (target is VarType.Unknown or VarType.Dispatch && value.Pointer != 0)
        {
            _ = OleAut.AddRef(value.Pointer);
        }
        int clear = Clear(dest);
        if (clear != OleAut.S_OK)
        {
            _ = Clear(&value);
            return clear;
        }
        *dest = value;
        return OleAut.S_OK;
    }

    // ---- SAFEARRAY ------------------------------------------------------------------------------------------------------
    // Descriptor (TargetDeclarations.WindowsX64.SafeArray): cDims u16 @0, fFeatures u16 @2, cbElements u32 @4, cLocks u32
    // @8, pvData @16, then one (cElements, lLbound) per dimension @24, in reverse of the API's dimension order.

    private static ref ushort Dims(nint psa) => ref *(ushort*)psa;

    private static ref ushort Features(nint psa) => ref *(ushort*)(psa + 2);

    private static ref uint ElemSize(nint psa) => ref *(uint*)(psa + 4);

    private static ref uint Locks(nint psa) => ref *(uint*)(psa + 8);

    private static ref nint Data(nint psa) => ref *(nint*)(psa + 16);

    private static SafeArrayBound* Bounds(nint psa) => (SafeArrayBound*)(psa + 24);

    [UnmanagedCallersOnly]
    private static nint SafeArrayCreate(ushort vt, uint dims, SafeArrayBound* bounds) => Create((VarType)vt, dims, bounds);

    private static nint Create(VarType vt, uint dims, SafeArrayBound* bounds)
    {
        int size = ElementSize(vt);
        if (dims == 0 || dims > ushort.MaxValue || bounds is null || size == 0 || vt is VarType.Empty or VarType.Null or VarType.Record)
        {
            return 0;
        }
        UInt128 count = 1;
        for (uint i = 0; i < dims; i++)
        {
            if (bounds[i].Count > int.MaxValue)
            {
                return 0;
            }
            count *= bounds[i].Count;
            if (count > (UInt128)int.MaxValue || count * (uint)size > (UInt128)int.MaxValue)
            {
                return 0;
            }
        }
        long totalBytes = (long)(count * (uint)size);
        byte* block = (byte*)NativeMemory.AllocZeroed((nuint)(Hidden + 24 + (dims * 8)));
        nint psa = (nint)(block + Hidden);
        Dims(psa) = (ushort)dims;
        ElemSize(psa) = (uint)size;
        ushort features = vt switch
        {
            VarType.Unknown => FadfHaveIid | FadfUnknown,
            VarType.Dispatch => FadfHaveIid | FadfDispatch,
            VarType.Bstr => FadfHaveVartype | FadfBstr,
            VarType.Variant => FadfHaveVartype | FadfVariant,
            _ => FadfHaveVartype,
        };
        Features(psa) = features;
        if ((features & FadfHaveIid) != 0)
        {
            *(Guid*)block = vt == VarType.Dispatch ? IidIDispatch : IidIUnknown;
        }
        else
        {
            *(uint*)(psa - 4) = (uint)vt;
        }
        // The API gives bounds leftmost first; the descriptor keeps them in reverse.
        for (uint i = 0; i < dims; i++)
        {
            Bounds(psa)[dims - 1 - i] = bounds[i];
        }
        Data(psa) = (nint)NativeMemory.AllocZeroed((nuint)Math.Max(1L, totalBytes));
        return psa;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayDestroy(nint psa) => psa == 0 ? OleAut.S_OK : Destroy(psa);

    private static int Destroy(nint psa)
    {
        if (Dims(psa) == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        if (Locks(psa) > 0)
        {
            return OleAut.DISP_E_ARRAYISLOCKED;
        }
        if ((Features(psa) & FadfRecord) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        int hr = ClearElements(psa);
        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        NativeMemory.Free((void*)Data(psa));
        NativeMemory.Free((byte*)psa - Hidden);
        return OleAut.S_OK;
    }

    private static long Count(nint psa)
    {
        long count = 1;
        for (int i = 0; i < Dims(psa); i++)
        {
            count *= Bounds(psa)[i].Count;
        }
        return count;
    }

    private static int ClearElements(nint psa) => ClearElementRange(psa, 0, Count(psa));

    private static int ClearElementRange(nint psa, long startIndex, long endIndex)
    {
        ushort features = Features(psa);
        if ((features & FadfRecord) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        byte* data = (byte*)Data(psa);
        if (data is null && endIndex > startIndex)
        {
            return OleAut.E_INVALIDARG;
        }
        uint elemSize = ElemSize(psa);
        for (long i = startIndex; i < endIndex; i++)
        {
            byte* element = data + (i * elemSize);
            if ((features & FadfBstr) != 0)
            {
                FreeBstr(*(nint*)element);
                *(nint*)element = 0;
            }
            else if ((features & (FadfUnknown | FadfDispatch)) != 0)
            {
                if (*(nint*)element != 0)
                {
                    _ = OleAut.Release(*(nint*)element);
                    *(nint*)element = 0;
                }
            }
            else if ((features & FadfVariant) != 0)
            {
                int hr = Clear((NativeVariant*)element);
                if (hr != OleAut.S_OK)
                {
                    return hr;
                }
            }
        }
        return OleAut.S_OK;
    }

    private static int CopyArray(nint psa, out nint copy)
    {
        copy = 0;
        ushort features = Features(psa);
        if ((features & FadfRecord) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if ((features & (FadfHaveVartype | FadfHaveIid)) == 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        int dims = Dims(psa);
        if (dims == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        VarType vt = VartypeOf(psa);
        if (vt == VarType.Record)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        int expectedSize = ElementSize(vt);
        if (expectedSize == 0)
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        uint size = ElemSize(psa);
        if (size != (uint)expectedSize)
        {
            return OleAut.E_INVALIDARG;
        }
        long count = Count(psa);
        if (Data(psa) == 0 && count > 0)
        {
            return OleAut.E_INVALIDARG;
        }

        SafeArrayBound[]? rentedBounds = dims > 64 ? new SafeArrayBound[dims] : null;
        Span<SafeArrayBound> apiBounds = rentedBounds is not null ? rentedBounds : stackalloc SafeArrayBound[dims];
        for (int i = 0; i < dims; i++)
        {
            apiBounds[i] = Bounds(psa)[dims - 1 - i];
        }
        nint result;
        fixed (SafeArrayBound* apiPtr = apiBounds)
        {
            result = Create(vt, (uint)dims, apiPtr);
        }
        if (result == 0)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        byte* from = (byte*)Data(psa), to = (byte*)Data(result);
        for (long i = 0; i < count; i++)
        {
            byte* s = from + (i * size), d = to + (i * size);
            switch (vt)
            {
                case VarType.Bstr:
                    nint srcBstr = *(nint*)s;
                    nint copiedBstr = CopyBstr(srcBstr);
                    if (srcBstr != 0 && copiedBstr == 0)
                    {
                        _ = Destroy(result);
                        return OleAut.E_OUTOFMEMORY;
                    }
                    *(nint*)d = copiedBstr;
                    break;
                case VarType.Unknown or VarType.Dispatch:
                    *(nint*)d = *(nint*)s;
                    if (*(nint*)d != 0)
                    {
                        _ = OleAut.AddRef(*(nint*)d);
                    }
                    break;
                case VarType.Variant:
                    int hr = Copy((NativeVariant*)d, (NativeVariant*)s);
                    if (hr != OleAut.S_OK)
                    {
                        _ = Destroy(result);
                        return hr;
                    }
                    break;
                default:
                    Buffer.MemoryCopy(s, d, size, size);
                    break;
            }
        }
        copy = result;
        return OleAut.S_OK;
    }

    private static VarType VartypeOf(nint psa)
    {
        ushort features = Features(psa);
        if ((features & FadfHaveIid) != 0)
        {
            return *(Guid*)((byte*)psa - Hidden) == IidIDispatch ? VarType.Dispatch : VarType.Unknown;
        }
        return (features & FadfHaveVartype) != 0 ? (VarType)(*(uint*)(psa - 4)) : VarType.Empty;
    }

    [UnmanagedCallersOnly]
    private static uint SafeArrayGetDim(nint psa) => psa == 0 ? 0u : Dims(psa);

    [UnmanagedCallersOnly]
    private static uint SafeArrayGetElemsize(nint psa) => psa == 0 ? 0u : ElemSize(psa);

    [UnmanagedCallersOnly]
    private static int SafeArrayGetLBound(nint psa, uint dim, int* lower)
    {
        if (psa == 0 || lower is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (dim < 1 || dim > Dims(psa))
        {
            return OleAut.DISP_E_BADINDEX;
        }
        *lower = Bounds(psa)[Dims(psa) - dim].Lower;
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayGetUBound(nint psa, uint dim, int* upper)
    {
        if (psa == 0 || upper is null)
        {
            return OleAut.E_INVALIDARG;
        }
        if (dim < 1 || dim > Dims(psa))
        {
            return OleAut.DISP_E_BADINDEX;
        }
        SafeArrayBound b = Bounds(psa)[Dims(psa) - dim];
        *upper = (int)(b.Lower + b.Count - 1);
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayGetVartype(nint psa, ushort* vt)
    {
        if (psa == 0 || vt is null)
        {
            return OleAut.E_INVALIDARG;
        }
        VarType type = VartypeOf(psa);
        if (type == VarType.Empty)
        {
            return OleAut.E_INVALIDARG;
        }
        *vt = (ushort)type;
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayLock(nint psa)
    {
        if (psa == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        Locks(psa)++;
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayUnlock(nint psa) => Unlock(psa);

    private static int Unlock(nint psa)
    {
        if (psa == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        if (Locks(psa) == 0)
        {
            return OleAut.E_UNEXPECTED;
        }
        Locks(psa)--;
        return OleAut.S_OK;
    }

    /// <summary>
    /// The element of <paramref name="indices"/>: index i is API dimension i + 1 (the stored bound at cDims - 1 - i), and the
    /// leftmost dimension varies fastest, as oleaut32 addresses them (StandInComparisonTests).
    /// </summary>
    [UnmanagedCallersOnly]
    private static int SafeArrayPtrOfIndex(nint psa, int* indices, void** element)
    {
        if (psa == 0 || indices is null || element is null)
        {
            return OleAut.E_INVALIDARG;
        }
        long cell = 0, stride = 1;
        int dims = Dims(psa);
        for (int i = 0; i < dims; i++)
        {
            SafeArrayBound b = Bounds(psa)[dims - 1 - i];
            long offset = (long)indices[i] - b.Lower;
            if (offset < 0 || offset >= b.Count)
            {
                return OleAut.DISP_E_BADINDEX;
            }
            cell += offset * stride;
            stride *= b.Count;
        }
        *element = (byte*)Data(psa) + (cell * ElemSize(psa));
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayAccessData(nint psa, void** data)
    {
        if (psa == 0 || data is null)
        {
            return OleAut.E_INVALIDARG;
        }
        Locks(psa)++;
        *data = (void*)Data(psa);
        return OleAut.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int SafeArrayUnaccessData(nint psa) => Unlock(psa);

    [UnmanagedCallersOnly]
    private static int SafeArrayRedim(nint psa, SafeArrayBound* bound)
    {
        if (psa == 0 || bound is null)
        {
            return OleAut.E_INVALIDARG;
        }
        ushort dims = Dims(psa);
        if (dims == 0)
        {
            return OleAut.E_INVALIDARG;
        }
        ushort features = Features(psa);
        if ((features & FadfRecord) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if ((features & FadfFixedSize) != 0 || Locks(psa) > 0)
        {
            return OleAut.DISP_E_ARRAYISLOCKED;
        }
        if (bound->Count > int.MaxValue)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        UInt128 innerCount = 1;
        for (int i = 1; i < dims; i++)
        {
            innerCount *= Bounds(psa)[i].Count;
        }
        uint elemSize = ElemSize(psa);
        UInt128 oldTotal = innerCount * Bounds(psa)[0].Count;
        if (Data(psa) == 0 && oldTotal > 0)
        {
            return OleAut.E_INVALIDARG;
        }
        UInt128 newTotal = innerCount * bound->Count;
        if (newTotal > (UInt128)int.MaxValue || newTotal * elemSize > (UInt128)int.MaxValue)
        {
            return OleAut.E_OUTOFMEMORY;
        }
        if (newTotal == oldTotal)
        {
            Bounds(psa)[0] = *bound;
            return OleAut.S_OK;
        }
        if (newTotal < oldTotal)
        {
            int clearHr = ClearElementRange(psa, (long)newTotal, (long)oldTotal);
            if (clearHr != OleAut.S_OK)
            {
                return clearHr;
            }
        }
        long newBytes = (long)(newTotal * elemSize);
        long copyBytes = (long)(Math.Min((long)oldTotal, (long)newTotal) * elemSize);
        byte* newData = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(1L, newBytes));
        if (copyBytes > 0)
        {
            Buffer.MemoryCopy((void*)Data(psa), newData, newBytes, copyBytes);
        }
        NativeMemory.Free((void*)Data(psa));
        Data(psa) = (nint)newData;
        Bounds(psa)[0] = *bound;
        return OleAut.S_OK;
    }

    // ---- Conversions ----------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int VariantChangeTypeEx(NativeVariant* dest, NativeVariant* src, uint lcid, ushort flags, ushort vt)
    {
        if (dest is null || src is null)
        {
            return OleAut.E_INVALIDARG;
        }
        var target = (VarType)vt;
        var from = (VarType)src->Vt;
        if ((flags & ~VariantAlphaBool) != 0 || (from & (VarType.ByRef | VarType.Array)) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (IsKnownInvalidVarType(from) || IsKnownInvalidVarType(target))
        {
            return OleAut.DISP_E_BADVARTYPE;
        }
        if (!IsSupportedScalarVarType(from) || !IsSupportedScalarVarType(target))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (from == VarType.Decimal && !IsValidDecimal(src))
        {
            return OleAut.E_INVALIDARG;
        }

        NativeVariant result = default;
        result.Vt = vt;
        int hr;

        if (from == target)
        {
            if (from == VarType.Bstr)
            {
                result.Pointer = CopyBstr(src->Pointer);
            }
            else
            {
                result = *src;
            }
            hr = OleAut.S_OK;
        }
        else if (from == VarType.Null || target == VarType.Null)
        {
            return OleAut.DISP_E_TYPEMISMATCH;
        }
        else if (target == VarType.Empty)
        {
            hr = OleAut.S_OK;
        }
        else if (target == VarType.Bstr)
        {
            hr = ConvertToBstr(src, from, lcid, flags, &result);
        }
        else if (target == VarType.Date)
        {
            hr = ConvertToDate(src, from, lcid, &result);
        }
        else if (target == VarType.Decimal)
        {
            hr = ConvertToDecimal(src, from, lcid, &result);
        }
        else if (from == VarType.Bstr)
        {
            hr = ConvertFromBstr(src->Pointer, lcid, target, &result);
        }
        else if (from == VarType.Empty)
        {
            hr = FromDouble(0, target, &result);
        }
        else if (from == VarType.Decimal)
        {
            hr = ConvertFromDecimal(src, target, &result);
        }
        else if (from == VarType.Currency)
        {
            hr = target == VarType.Currency ? Assign(&result, src->Int64) : FromCurrency(src->Int64, target, &result);
        }
        else if (from == VarType.I8)
        {
            hr = FromInt64(src->Int64, target, &result);
        }
        else if (IsNumericOrDate(from))
        {
            hr = FromDouble(AsDouble(src), target, &result, from == VarType.Bool);
        }
        else
        {
            return OleAut.NotAvailableOnPlatform;
        }

        if (hr != OleAut.S_OK)
        {
            return hr;
        }
        int clear = Clear(dest);
        if (clear != OleAut.S_OK)
        {
            if (target == VarType.Bstr)
            {
                FreeBstr(result.Pointer);
            }
            return clear;
        }
        *dest = result;
        return OleAut.S_OK;
    }

    private static int ConvertToBstr(NativeVariant* src, VarType from, uint lcid, ushort flags, NativeVariant* result)
    {
        if (from == VarType.Empty)
        {
            result->Pointer = BstrOf(default);
            return OleAut.S_OK;
        }
        if (Integer(src, out long whole))
        {
            result->Pointer = BstrOf(whole.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return OleAut.S_OK;
        }
        if (from == VarType.Bool)
        {
            bool truth = *(short*)&src->Int64 != 0;
            string text = (flags & VariantAlphaBool) != 0
                ? (truth ? "True" : "False")
                : (truth ? "-1" : "0");
            result->Pointer = BstrOf(text);
            return OleAut.S_OK;
        }
        if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        switch (from)
        {
            case VarType.R4:
                {
                    float f = *(float*)&src->Int64;
                    if (!float.IsFinite(f))
                    {
                        return OleAut.NotAvailableOnPlatform;
                    }
                    result->Pointer = BstrOf(FormatFloatingForLocale(f, 7, profile.DecimalSep));
                    return OleAut.S_OK;
                }
            case VarType.R8:
                {
                    if (!double.IsFinite(src->Double))
                    {
                        return OleAut.NotAvailableOnPlatform;
                    }
                    result->Pointer = BstrOf(FormatFloatingForLocale(src->Double, 15, profile.DecimalSep));
                    return OleAut.S_OK;
                }
            case VarType.Currency:
                result->Pointer = BstrOf(FormatCurrencyForLocale(src->Int64, profile.DecimalSep));
                return OleAut.S_OK;
            case VarType.Decimal:
                {
                    DecimalValue dv = ReadVariantDecimal(src);
                    result->Pointer = BstrOf(FormatDecimalWithSeparator(dv.Scale, dv.Negative, dv.High32, dv.Low64, profile.DecimalSep));
                    return OleAut.S_OK;
                }
            case VarType.Date:
                {
                    if (!double.IsFinite(src->Double) || src->Double <= MinOaDateExclusive || src->Double >= MaxOaDateExclusive)
                    {
                        return OleAut.E_INVALIDARG;
                    }
                    result->Pointer = BstrOf(FormatDateForLocale(src->Double, in profile));
                    return OleAut.S_OK;
                }
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int ConvertToDate(NativeVariant* src, VarType from, uint lcid, NativeVariant* result)
    {
        if (from == VarType.Empty)
        {
            result->Double = 0.0;
            return OleAut.S_OK;
        }
        if (from == VarType.Bstr)
        {
            if (src->Pointer != 0 && (ByteLen(src->Pointer) & 1) != 0)
            {
                return OleAut.NotAvailableOnPlatform;
            }
            if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
            {
                return OleAut.NotAvailableOnPlatform;
            }
            int hr = ParseDateString(BstrSpanToNul(src->Pointer), in profile, 0, out double oaDate);
            if (hr == OleAut.S_OK)
            {
                result->Double = oaDate;
            }
            return hr;
        }
        double d;
        switch (from)
        {
            case VarType.Currency:
                d = src->Int64 / 10000.0;
                break;
            case VarType.Decimal:
                d = (double)ReadVariantDecimal(src).ToDecimal();
                break;
            case VarType.I8:
                d = src->Int64;
                break;
            default:
                d = AsDouble(src);
                break;
        }
        if (!double.IsFinite(d) || d <= MinOaDateExclusive || d >= MaxOaDateExclusive)
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        result->Double = d;
        return OleAut.S_OK;
    }

    private static int ConvertToDecimal(NativeVariant* src, VarType from, uint lcid, NativeVariant* result)
    {
        switch (from)
        {
            case VarType.Empty:
                WriteVariantDecimal(result, default);
                return OleAut.S_OK;
            case VarType.UI1:
                WriteVariantDecimal(result, new DecimalValue(0, false, 0, *(byte*)&src->Int64));
                return OleAut.S_OK;
            case VarType.I2 or VarType.Bool:
                WriteVariantDecimal(result, DecimalValue.FromDecimal(*(short*)&src->Int64));
                return OleAut.S_OK;
            case VarType.I4:
                WriteVariantDecimal(result, DecimalValue.FromDecimal(*(int*)&src->Int64));
                return OleAut.S_OK;
            case VarType.I8:
                WriteVariantDecimal(result, DecimalValue.FromDecimal(src->Int64));
                return OleAut.S_OK;
            case VarType.Currency:
                {
                    long cy = src->Int64;
                    bool neg = cy < 0;
                    ulong mag = neg ? unchecked((ulong)(-cy)) : (ulong)cy;
                    WriteVariantDecimal(result, new DecimalValue(4, neg, 0, mag));
                    return OleAut.S_OK;
                }
            case VarType.R4:
                {
                    if (!TrySingleToDecimalValue(*(float*)&src->Int64, out DecimalValue dv, out int hr))
                    {
                        return hr;
                    }
                    WriteVariantDecimal(result, dv);
                    return OleAut.S_OK;
                }
            case VarType.R8 or VarType.Date:
                {
                    if (!TryDoubleToDecimalValue(src->Double, out DecimalValue dv, out int hr))
                    {
                        return hr;
                    }
                    WriteVariantDecimal(result, dv);
                    return OleAut.S_OK;
                }
            case VarType.Bstr:
                {
                    if (src->Pointer != 0 && (ByteLen(src->Pointer) & 1) != 0)
                    {
                        return OleAut.NotAvailableOnPlatform;
                    }
                    if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
                    {
                        return OleAut.NotAvailableOnPlatform;
                    }
                    int hr = ParseLocaleDecimal(BstrSpanToNul(src->Pointer), in profile, out DecimalValue dv);
                    if (hr == OleAut.S_OK)
                    {
                        WriteVariantDecimal(result, dv);
                    }
                    return hr;
                }
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int ConvertFromDecimal(NativeVariant* src, VarType target, NativeVariant* result)
    {
        DecimalValue dv = ReadVariantDecimal(src);
        switch (target)
        {
            case VarType.R8:
                {
                    double mag = ((dv.High32 * 18446744073709551616.0) + dv.Low64) / DecimalDoublePow10[dv.Scale];
                    result->Double = dv.Negative ? -mag : mag;
                    return OleAut.S_OK;
                }
            case VarType.R4:
                {
                    double mag = ((dv.High32 * 18446744073709551616.0) + dv.Low64) / DecimalDoublePow10[dv.Scale];
                    return FromDouble(dv.Negative ? -mag : mag, VarType.R4, result);
                }
            case VarType.Bool:
                *(short*)&result->Int64 = (dv.High32 == 0 && dv.Low64 == 0) ? (short)0 : (short)-1;
                return OleAut.S_OK;
            case VarType.Currency:
                {
                    if (!DecimalToCurrency(dv.ToDecimal(), out long cy, out int hr))
                    {
                        return hr;
                    }
                    result->Int64 = cy;
                    return OleAut.S_OK;
                }
            case VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8:
                return FromDecimalToInteger(dv.ToDecimal(), target, result);
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int FromDecimalToInteger(decimal value, VarType target, NativeVariant* result)
    {
        decimal rounded;
        try
        {
            rounded = Math.Round(value, MidpointRounding.ToEven);
        }
        catch (OverflowException)
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        switch (target)
        {
            case VarType.UI1:
                if (rounded < byte.MinValue || rounded > byte.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(byte*)&result->Int64 = (byte)rounded;
                return OleAut.S_OK;
            case VarType.I2:
                if (rounded < short.MinValue || rounded > short.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(short*)&result->Int64 = (short)rounded;
                return OleAut.S_OK;
            case VarType.I4:
                if (rounded < int.MinValue || rounded > int.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(int*)&result->Int64 = (int)rounded;
                return OleAut.S_OK;
            case VarType.I8:
                if (rounded < long.MinValue || rounded > long.MaxValue) return OleAut.DISP_E_OVERFLOW;
                result->Int64 = (long)rounded;
                return OleAut.S_OK;
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int FromInt64(long value, VarType target, NativeVariant* result)
    {
        switch (target)
        {
            case VarType.I8:
                result->Int64 = value;
                return OleAut.S_OK;
            case VarType.UI1:
                if (value is < byte.MinValue or > byte.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(byte*)&result->Int64 = (byte)value;
                return OleAut.S_OK;
            case VarType.I2:
                if (value is < short.MinValue or > short.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(short*)&result->Int64 = (short)value;
                return OleAut.S_OK;
            case VarType.I4:
                if (value is < int.MinValue or > int.MaxValue) return OleAut.DISP_E_OVERFLOW;
                *(int*)&result->Int64 = (int)value;
                return OleAut.S_OK;
            case VarType.Currency:
                {
                    Int128 wide = (Int128)value * 10000;
                    if (wide < long.MinValue || wide > long.MaxValue) return OleAut.DISP_E_OVERFLOW;
                    result->Int64 = (long)wide;
                    return OleAut.S_OK;
                }
            case VarType.R4 or VarType.R8 or VarType.Bool:
                return FromDouble(value, target, result);
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    private static int ConvertFromBstr(nint bstr, uint lcid, VarType target, NativeVariant* result)
    {
        if (bstr != 0 && (ByteLen(bstr) & 1) != 0)
        {
            return OleAut.NotAvailableOnPlatform;
        }
        if (TryGetDigitsOnlyText(bstr, out ReadOnlySpan<char> digitsText))
        {
            return FromDigitsOnlyText(digitsText, target, result);
        }
        if (!TryGetLocaleProfile(lcid, out LocaleProfile profile))
        {
            return OleAut.NotAvailableOnPlatform;
        }
        ReadOnlySpan<char> span = BstrSpanToNul(bstr);
        int bufCap = Math.Max(16, span.Length + 2);
        char[]? rented = bufCap > 128 ? System.Buffers.ArrayPool<char>.Shared.Rent(bufCap) : null;
        Span<char> normBuf = rented is not null ? rented.AsSpan(0, bufCap) : stackalloc char[Math.Min(bufCap, 128)];
        try
        {
            if (!TryParseOleNumberText(span, in profile, allowBoolKeywords: target == VarType.Bool, normBuf, out ParsedNumber parsed, out int hr))
            {
                return hr;
            }
            if (parsed.Kind == ParsedNumberKind.BoolKeyword)
            {
                *(short*)&result->Int64 = parsed.BoolValue ? (short)-1 : (short)0;
                return OleAut.S_OK;
            }
            if (parsed.Kind == ParsedNumberKind.RadixUInt32)
            {
                return FromRadixUInt32(parsed.RadixBits, target, result);
            }
            ReadOnlySpan<char> norm = normBuf[..parsed.NormalizedLength];
            if (target is VarType.Currency or VarType.I8 or VarType.I4 or VarType.I2 or VarType.UI1)
            {
                int decHr = ParseInvariantDecimal(norm, out DecimalValue dv);
                if (decHr != OleAut.S_OK)
                {
                    return decHr;
                }
                if (target == VarType.Currency)
                {
                    if (!DecimalToCurrency(dv.ToDecimal(), out long cy, out int cyHr))
                    {
                        return cyHr;
                    }
                    result->Int64 = cy;
                    return OleAut.S_OK;
                }
                return FromDecimalToInteger(dv.ToDecimal(), target, result);
            }
            if (!double.TryParse(norm, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
            {
                return OleAut.DISP_E_TYPEMISMATCH;
            }
            if (!double.IsFinite(d))
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            return FromDouble(d, target, result);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static int FromRadixUInt32(uint bits, VarType target, NativeVariant* result)
    {
        if (target == VarType.I8)
        {
            // oleaut32 VarI8FromStr treats 32-bit hex/octal literals as unsigned (&H80000000 -> +2147483648, &HFFFFFFFF -> +4294967295).
            result->Int64 = bits;
            return OleAut.S_OK;
        }
        if (target == VarType.I2 && bits <= ushort.MaxValue)
        {
            *(short*)&result->Int64 = unchecked((short)(ushort)bits);
            return OleAut.S_OK;
        }
        return FromInt64(unchecked((int)bits), target, result);
    }

    private static int Assign(NativeVariant* v, long scaled)
    {
        v->Int64 = scaled;
        return OleAut.S_OK;
    }

    private static bool IsNumericOrDate(VarType vt) => vt is VarType.I2 or VarType.I4 or VarType.UI1 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date or VarType.Bool;

    private static double AsDouble(NativeVariant* v) => (VarType)v->Vt switch
    {
        VarType.I2 => *(short*)&v->Int64,
        VarType.I4 => *(int*)&v->Int64,
        VarType.UI1 => *(byte*)&v->Int64,
        VarType.R4 => *(float*)&v->Int64,
        VarType.R8 or VarType.Date => v->Double,
        VarType.Bool => *(short*)&v->Int64,
        _ => throw new InvalidOperationException(),
    };

    private static bool Integer(NativeVariant* v, out long value)
    {
        switch ((VarType)v->Vt)
        {
            case VarType.I2:
                value = *(short*)&v->Int64;
                return true;
            case VarType.I4:
                value = *(int*)&v->Int64;
                return true;
            case VarType.I8:
                value = v->Int64;
                return true;
            case VarType.UI1:
                value = *(byte*)&v->Int64;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryGetDigitsOnlyText(nint bstr, out ReadOnlySpan<char> text)
    {
        text = default;
        if (bstr == 0)
        {
            return false;
        }
        uint byteLen = ByteLen(bstr);
        if ((byteLen & 1) != 0)
        {
            return false;
        }
        ReadOnlySpan<char> chars = BstrSpanToNul(bstr);
        bool negative = chars.Length > 0 && chars[0] == '-';
        ReadOnlySpan<char> digits = negative ? chars[1..] : chars;
        if (digits.Length == 0)
        {
            return false;
        }
        foreach (char c in digits)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }
        text = chars;
        return true;
    }

    private static int FromDigitsOnlyText(ReadOnlySpan<char> text, VarType target, NativeVariant* result)
    {
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.AllowLeadingSign;
        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (target)
        {
            case VarType.I2:
                if (!short.TryParse(text, style, inv, out short i2))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                *(short*)&result->Int64 = i2;
                return OleAut.S_OK;
            case VarType.I4:
                if (!int.TryParse(text, style, inv, out int i4))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                *(int*)&result->Int64 = i4;
                return OleAut.S_OK;
            case VarType.I8:
                if (!long.TryParse(text, style, inv, out long i8))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                result->Int64 = i8;
                return OleAut.S_OK;
            case VarType.UI1:
                if (!long.TryParse(text, style, inv, out long ui1) || ui1 is < byte.MinValue or > byte.MaxValue)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                *(byte*)&result->Int64 = (byte)ui1;
                return OleAut.S_OK;
            case VarType.Currency:
                if (!long.TryParse(text, style, inv, out long whole)
                    || whole < long.MinValue / 10000L
                    || whole > long.MaxValue / 10000L)
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                result->Int64 = whole * 10000L;
                return OleAut.S_OK;
            case VarType.R8:
            case VarType.R4:
            case VarType.Bool:
                if (!double.TryParse(text, style, inv, out double parsed) || !double.IsFinite(parsed))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                return FromDouble(parsed, target, result);
            default:
                return OleAut.NotAvailableOnPlatform;
        }
    }

    /// <summary>A Double into a numeric type: integer targets round half to even (oleaut32's rule), overflow is an error.</summary>
    private static int FromDouble(double value, VarType target, NativeVariant* result, bool fromBool = false)
    {
        switch (target)
        {
            case VarType.R8:
                result->Double = value;
                return OleAut.S_OK;
            case VarType.R4:
                {
                    float f = (float)value;
                    if (double.IsFinite(value) && !float.IsFinite(f))
                    {
                        return OleAut.DISP_E_OVERFLOW;
                    }
                    *(float*)&result->Int64 = f;
                    return OleAut.S_OK;
                }
            case VarType.Bool:
                *(short*)&result->Int64 = value != 0 ? (short)-1 : (short)0;
                return OleAut.S_OK;
            case VarType.UI1 when fromBool:
                // VARIANT_TRUE to Byte is 255, not an overflow (StandInComparisonTests).
                *(byte*)&result->Int64 = (byte)(short)value;
                return OleAut.S_OK;
            case VarType.Currency:
                double scaled = Math.Round(value * 10000, MidpointRounding.ToEven);
                if (!(scaled >= long.MinValue && scaled < 9223372036854775807.0))
                {
                    return OleAut.DISP_E_OVERFLOW;
                }
                result->Int64 = (long)scaled;
                return OleAut.S_OK;
        }
        double rounded = Math.Round(value, MidpointRounding.ToEven);
        if (target == VarType.I8)
        {
            // oleaut32 VarI8FromR8 / VarI8FromR4 accept only [-2^62, +2^62) and return DISP_E_OVERFLOW outside
            // (verified in StandInComparisonTests; matches r-def-expr-sql/expr-bigint-stored-arith #364, #516, #554, #784).
            if (!(rounded >= MinOleI8FromDouble && rounded < MaxOleI8FromDoubleExclusive))
            {
                return OleAut.DISP_E_OVERFLOW;
            }
            result->Int64 = (long)rounded;
            return OleAut.S_OK;
        }
        (double min, double max) = target switch
        {
            VarType.I2 => (short.MinValue, short.MaxValue),
            VarType.I4 => (int.MinValue, int.MaxValue),
            VarType.UI1 => (byte.MinValue, byte.MaxValue),
            _ => throw new InvalidOperationException(),
        };
        if (!(rounded >= min && rounded <= max))
        {
            return OleAut.DISP_E_OVERFLOW;
        }
        switch (target)
        {
            case VarType.I2:
                *(short*)&result->Int64 = (short)rounded;
                break;
            case VarType.I4:
                *(int*)&result->Int64 = (int)rounded;
                break;
            default:
                *(byte*)&result->Int64 = (byte)rounded;
                break;
        }
        return OleAut.S_OK;
    }

    /// <summary>A Currency (scaled by 10,000) into another numeric type, rounding the exact scaled value half to even.</summary>
    private static int FromCurrency(long scaled, VarType target, NativeVariant* result)
    {
        if (target is VarType.R8 or VarType.R4 or VarType.Bool)
        {
            return FromDouble(scaled / 10000.0, target, result);
        }
        long whole = Math.DivRem(scaled, 10000, out long rest);
        if (target == VarType.I8 && rest < 0)
        {
            // oleaut32 VarI8FromCy rounds negative half-values away from zero (-0.5 -> -1, -2.5 -> -3).
            if (rest <= -5000)
            {
                whole--;
            }
        }
        else if (Math.Abs(rest) > 5000 || (Math.Abs(rest) == 5000 && (whole & 1) != 0))
        {
            whole += Math.Sign(rest);
        }
        return FromInt64(whole, target, result);
    }

    // ---- Not available here ---------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    private static int CreateErrorInfo(nint* createErrorInfo)
    {
        if (createErrorInfo is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *createErrorInfo = 0;
        return OleAut.NotAvailableOnPlatform;
    }

    [UnmanagedCallersOnly]
    private static int SetErrorInfo(uint reserved, nint errorInfo) => OleAut.NotAvailableOnPlatform;

    [UnmanagedCallersOnly]
    private static int CreateTypeLib2(int sysKind, char* file, nint* createTypeLib)
    {
        if (createTypeLib is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *createTypeLib = 0;
        return OleAut.NotAvailableOnPlatform;
    }

    [UnmanagedCallersOnly]
    private static int LoadTypeLibEx(char* file, int regKind, nint* typeLib)
    {
        if (typeLib is null)
        {
            return OleAut.E_INVALIDARG;
        }
        *typeLib = 0;
        return OleAut.NotAvailableOnPlatform;
    }

    /// <summary>No Windows user-default LCID off Windows; portable hosts pass their session LCID as a value.</summary>
    [UnmanagedCallersOnly]
    private static uint GetUserDefaultLCID() => 0;

    /// <summary>The element size of a SAFEARRAY or VARIANT arm of this type, 0 for a type that has none here.</summary>
    private static int ElementSize(VarType vt) => vt switch
    {
        VarType.I1 or VarType.UI1 => 1,
        VarType.I2 or VarType.UI2 or VarType.Bool => 2,
        VarType.I4 or VarType.UI4 or VarType.R4 or VarType.Int or VarType.UInt or VarType.Error => 4,
        VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date => 8,
        VarType.Bstr or VarType.Unknown or VarType.Dispatch => 8,
        VarType.Variant => 24,
        VarType.Decimal => 16,
        _ => 0,
    };

    private static ReadOnlySpan<char> BstrSpanToNul(nint bstr)
    {
        ReadOnlySpan<char> full = BstrSpan(bstr);
        int nul = full.IndexOf('\0');
        return nul >= 0 ? full[..nul] : full;
    }

    /// <summary>Structured off-Windows capability and refusal inventory (W-02/offwin-automation-inventory, M-07).</summary>
    internal static OffWindowsAutomationInventorySnapshot CapabilityInventory => OffWindowsAutomationInventory.Current;

    internal static ReadOnlySpan<uint> CanonicalProfiledLcids =>
    [
        0x007Fu, 0x0407u, 0x0409u, 0x040Cu, 0x0410u, 0x0413u, 0x0416u,
        0x0419u, 0x041Du, 0x041Fu, 0x0809u, 0x0C0Au, 0x1C09u,
    ];

    internal static ReadOnlySpan<uint> AliasProfiledLcids => [0x0000u, 0x0400u, 0x0800u, 0x040Au];

    internal static ReadOnlySpan<VarType> SupportedScalarTypes =>
    [
        VarType.Empty, VarType.Null, VarType.UI1, VarType.I2, VarType.I4, VarType.I8,
        VarType.R4, VarType.R8, VarType.Currency, VarType.Date, VarType.Bool,
        VarType.Decimal, VarType.Bstr,
    ];
}
