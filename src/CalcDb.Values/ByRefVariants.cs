using System.Runtime.InteropServices;

using CalcDb.Foundation;

namespace CalcDb.Values;

/// <summary>
/// Helpers for <c>VT_BYREF</c> lvalue inspection, canonical alias detection, indirect copy, and ownership-safe
/// writeback (W-02/native-declarations-values; II-13 §9, T-INT-37). Writebacks always stage or retain the replacement
/// before clearing the target lvalue so aliased or self-referential <c>ByRef</c> locations never double-free or lose an
/// obligation when a locked target refuses to clear.
/// </summary>
public static unsafe class ByRefVariants
{
    /// <summary>
    /// Construct an owned <c>VT_BYREF | targetType</c> wrapper pointing at <paramref name="targetAddress"/>.
    /// Disposing this wrapper clears only the wrapper cell; it never frees the target lvalue.
    /// </summary>
    public static OwnedVariant CreateReference(VarType targetType, nint targetAddress)
    {
        if (VarTypes.IsByRef(targetType) || targetType is VarType.Empty or VarType.Null)
        {
            throw new ArgumentException($"Invalid ByRef target type: {targetType}.", nameof(targetType));
        }
        if (targetAddress == 0)
        {
            throw new ArgumentException("A ByRef referent address must be non-null.", nameof(targetAddress));
        }
        var cell = new NativeVariant
        {
            Vt = (ushort)(VarType.ByRef | targetType),
            Pointer = targetAddress,
        };
        return OwnedVariant.Adopt(cell);
    }

    /// <summary>
    /// Returns the referent address when <paramref name="variant"/> is a non-null <c>VT_BYREF</c>, or <c>null</c>
    /// otherwise.
    /// </summary>
    public static nint? CanonicalReferentAddress(NativeVariant* variant)
    {
        if (variant is null || !VarTypes.IsByRef(variant->Type) || variant->Pointer == 0)
        {
            return null;
        }
        return variant->Pointer;
    }

    /// <summary>
    /// Returns <c>true</c> when two <c>VT_BYREF</c> cells reference overlapping memory intervals
    /// <c>[a, a + widthA) ∩ [b, b + widthB) != ∅</c> across all referent types using overflow-safe <c>nuint</c>
    /// arithmetic (BUG-CRB-103).
    /// </summary>
    public static bool AreAliased(NativeVariant* first, NativeVariant* second)
    {
        if (first is null || second is null || !VarTypes.IsByRef(first->Type) || !VarTypes.IsByRef(second->Type))
        {
            return false;
        }
        nint a = first->Pointer;
        nint b = second->Pointer;
        if (a == 0 || b == 0)
        {
            return false;
        }
        nuint ua = (nuint)a;
        nuint ub = (nuint)b;
        if (ua == ub)
        {
            return true;
        }
        nuint widthA = ReferentWidth(first->Type);
        nuint widthB = ReferentWidth(second->Type);
        return ua < ub ? (ub - ua) < widthA : (ua - ub) < widthB;
    }

    /// <summary>
    /// One bounded level of dereferencing for <c>VT_BYREF</c> (scalars, <c>DECIMAL</c>, <c>BSTR</c>,
    /// <c>SAFEARRAY</c>, interfaces, and <c>VARIANT</c>). Non-<c>ByRef</c> inputs are returned as-is; nested
    /// <c>ByRef</c> beyond one level is refused.
    /// </summary>
    public static bool TryDereference(NativeVariant* source, out NativeVariant dereferenced, out string? failureDetail)
    {
        dereferenced = default;
        failureDetail = null;
        if (source is null)
        {
            failureDetail = "A null source VARIANT pointer.";
            return false;
        }
        if (!VarTypes.IsByRef(source->Type))
        {
            dereferenced = *source;
            return true;
        }

        VarType referentType = source->Type & ~VarType.ByRef;
        nint referent = source->Pointer;
        if (referent == 0)
        {
            failureDetail = "A ByRef source with a null referent.";
            return false;
        }
        if (referentType == VarType.Variant)
        {
            NativeVariant* inner = (NativeVariant*)referent;
            if (VarTypes.IsByRef(inner->Type))
            {
                failureDetail = "Nested ByRef beyond one level is not dereferenced.";
                return false;
            }
            dereferenced = *inner;
            return true;
        }

        NativeVariant local = default;
        if (VarTypes.IsArray(referentType) || VarTypes.Base(referentType) is VarType.Bstr or VarType.Dispatch or VarType.Unknown)
        {
            local.Pointer = *(nint*)referent;
        }
        else if (VarTypes.Base(referentType) == VarType.Decimal)
        {
            Buffer.MemoryCopy((void*)referent, &local, 16, 16);
        }
        else if (ScalarWidth(referentType) is int width and > 0)
        {
            Buffer.MemoryCopy((void*)referent, &local.Int64, 8, width);
        }
        else
        {
            failureDetail = $"ByRef {referentType} has no by-value snapshot recipe.";
            return false;
        }
        local.Vt = (ushort)referentType;
        dereferenced = local;
        return true;
    }

    /// <summary>Indirect copy through <c>VariantCopyInd</c> into a fresh <see cref="OwnedVariant"/>.</summary>
    public static OwnedVariant CopyIndirect(NativeVariant* source)
    {
        ArgumentNullException.ThrowIfNull(source);
        NativeVariant copy = default;
        OleAut.VariantInit(&copy);
        int hr = OleAut.VariantCopyInd(&copy, source);
        if (hr != OleAut.S_OK)
        {
            throw new AutomationServiceException("VariantCopyInd", hr);
        }
        return OwnedVariant.Adopt(copy);
    }

    /// <summary>
    /// Write <paramref name="newValue"/> into the lvalue addressed by <paramref name="targetRef"/>, staging or retaining
    /// the replacement before clearing the previous target payload so aliased or locked targets never double-free or leak.
    /// </summary>
    public static bool TryWriteBack(NativeVariant* targetRef, NativeVariant* newValue, uint lcid, bool coerce, out int hresult)
    {
        if (targetRef is null || newValue is null || !VarTypes.IsByRef(targetRef->Type) || targetRef->Pointer == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            return false;
        }

        VarType targetType = targetRef->Type & ~VarType.ByRef;
        nint targetPtr = targetRef->Pointer;

        if (!TryDereference(newValue, out NativeVariant effective, out _))
        {
            hresult = VarTypes.IsByRef(newValue->Type) && newValue->Pointer == 0
                ? OleAut.E_INVALIDARG
                : OleAut.DISP_E_BADVARTYPE;
            return false;
        }

        if (targetType == VarType.Variant)
        {
            NativeVariant staged = default;
            OleAut.VariantInit(&staged);
            if (VarTypes.IsArray(effective.Type) && effective.Pointer == 0)
            {
                staged = effective;
            }
            else
            {
                int copyHr = OleAut.VariantCopyInd(&staged, &effective);
                if (copyHr != OleAut.S_OK)
                {
                    hresult = copyHr;
                    return false;
                }
            }
            NativeVariant* dest = (NativeVariant*)targetPtr;
            int clearHr = OleAut.VariantClear(dest);
            if (clearHr != OleAut.S_OK)
            {
                _ = OleAut.VariantClear(&staged);
                hresult = clearHr;
                return false;
            }
            *dest = staged;
            hresult = OleAut.S_OK;
            return true;
        }

        if (targetType == VarType.Bstr)
        {
            nint replacementBstr;
            if (effective.Type == VarType.Bstr)
            {
                if (effective.Pointer == 0)
                {
                    replacementBstr = 0;
                }
                else
                {
                    uint len = OleAut.SysStringByteLen(effective.Pointer);
                    byte one = 0;
                    replacementBstr = OleAut.SysAllocStringByteLen(len == 0 ? &one : (byte*)effective.Pointer, len);
                    if (replacementBstr == 0)
                    {
                        hresult = OleAut.E_OUTOFMEMORY;
                        return false;
                    }
                }
            }
            else if (coerce)
            {
                NativeVariant staged = default;
                OleAut.VariantInit(&staged);
                int hr = OleAut.VariantChangeTypeEx(&staged, &effective, lcid, 0, (ushort)VarType.Bstr);
                if (hr < 0)
                {
                    hresult = hr;
                    return false;
                }
                replacementBstr = staged.Pointer;
            }
            else
            {
                hresult = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }

            nint oldBstr = *(nint*)targetPtr;
            if (oldBstr != 0)
            {
                OleAut.SysFreeString(oldBstr);
            }
            *(nint*)targetPtr = replacementBstr;
            hresult = OleAut.S_OK;
            return true;
        }

        if (VarTypes.IsArray(targetType))
        {
            if (effective.Type != targetType)
            {
                hresult = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }
            if (effective.Pointer == 0)
            {
                nint oldNullPsa = *(nint*)targetPtr;
                if (oldNullPsa != 0)
                {
                    int destroyNullHr = OleAut.SafeArrayDestroy(oldNullPsa);
                    if (destroyNullHr != OleAut.S_OK)
                    {
                        hresult = destroyNullHr;
                        return false;
                    }
                }
                *(nint*)targetPtr = 0;
                hresult = OleAut.S_OK;
                return true;
            }
            NativeVariant staged = default;
            OleAut.VariantInit(&staged);
            int copyHr = OleAut.VariantCopyInd(&staged, &effective);
            if (copyHr != OleAut.S_OK)
            {
                hresult = copyHr;
                return false;
            }
            nint oldPsa = *(nint*)targetPtr;
            if (oldPsa != 0)
            {
                int destroyHr = OleAut.SafeArrayDestroy(oldPsa);
                if (destroyHr != OleAut.S_OK)
                {
                    _ = OleAut.VariantClear(&staged);
                    hresult = destroyHr;
                    return false;
                }
            }
            *(nint*)targetPtr = staged.Pointer;
            hresult = OleAut.S_OK;
            return true;
        }

        if (VarTypes.IsObject(targetType))
        {
            nint newObj;
            if (effective.Type == targetType)
            {
                newObj = effective.Pointer;
                if (newObj != 0)
                {
                    _ = OleAut.AddRef(newObj);
                }
            }
            else if (coerce)
            {
                NativeVariant staged = default;
                OleAut.VariantInit(&staged);
                int hr = OleAut.VariantChangeTypeEx(&staged, &effective, lcid, 0, (ushort)targetType);
                if (hr < 0)
                {
                    hresult = hr;
                    return false;
                }
                newObj = staged.Pointer;
            }
            else
            {
                hresult = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }

            nint oldObj = *(nint*)targetPtr;
            if (oldObj != 0)
            {
                _ = OleAut.Release(oldObj);
            }
            *(nint*)targetPtr = newObj;
            hresult = OleAut.S_OK;
            return true;
        }

        if (targetType == VarType.Decimal)
        {
            NativeVariant staged;
            if (effective.Type == VarType.Decimal)
            {
                staged = effective;
            }
            else if (coerce)
            {
                OleAut.VariantInit(&staged);
                int hr = OleAut.VariantChangeTypeEx(&staged, &effective, lcid, 0, (ushort)VarType.Decimal);
                if (hr < 0)
                {
                    hresult = hr;
                    return false;
                }
            }
            else
            {
                hresult = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }
            Buffer.MemoryCopy(&staged, (void*)targetPtr, 16, 16);
            *(ushort*)targetPtr = 0; // DECIMAL.wReserved
            hresult = OleAut.S_OK;
            return true;
        }

        if (ScalarWidth(targetType) is int width and > 0)
        {
            NativeVariant staged;
            if (effective.Type == targetType)
            {
                staged = effective;
            }
            else if (coerce)
            {
                OleAut.VariantInit(&staged);
                int hr = OleAut.VariantChangeTypeEx(&staged, &effective, lcid, 0, (ushort)targetType);
                if (hr < 0)
                {
                    _ = OleAut.VariantClear(&staged);
                    hresult = hr;
                    return false;
                }
            }
            else
            {
                hresult = OleAut.DISP_E_TYPEMISMATCH;
                return false;
            }
            Buffer.MemoryCopy(&staged.Int64, (void*)targetPtr, width, width);
            hresult = OleAut.S_OK;
            return true;
        }

        hresult = OleAut.DISP_E_BADVARTYPE;
        return false;
    }

    /// <summary>
    /// Move <paramref name="newValue"/> directly into <paramref name="targetRef"/> when types match without duplicating
    /// owned <c>BSTR</c>/<c>SAFEARRAY</c>/<c>VARIANT</c> payloads, or copy/coerce when types differ. On failure,
    /// <paramref name="newValue"/> remains owned by the caller.
    /// </summary>
    public static bool TryWriteBackMoving(NativeVariant* targetRef, OwnedVariant newValue, uint lcid, bool coerce, out int hresult)
    {
        ArgumentNullException.ThrowIfNull(newValue);
        if (targetRef is null || !VarTypes.IsByRef(targetRef->Type) || targetRef->Pointer == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            return false;
        }
        if (newValue.State == OwnershipState.CleanupPending)
        {
            throw new InvalidOperationException("A value whose cleanup failed cannot be transferred; settle it first.");
        }

        VarType targetType = targetRef->Type & ~VarType.ByRef;
        nint targetPtr = targetRef->Pointer;
        nint sourceAddr = (nint)newValue.Pointer;

        if (targetType == VarType.Variant && !VarTypes.IsByRef(newValue.Type))
        {
            NativeVariant* dest = (NativeVariant*)targetPtr;
            bool overlapsCell = targetPtr == sourceAddr
                || (nuint)(targetPtr - sourceAddr) < (nuint)sizeof(NativeVariant)
                || (nuint)(sourceAddr - targetPtr) < (nuint)sizeof(NativeVariant);
            bool sameNonRefCountedHandle = !overlapsCell
                && dest->Type == newValue.Type
                && (dest->Type == VarType.Bstr || VarTypes.IsArray(dest->Type))
                && dest->Pointer != 0
                && dest->Pointer == newValue.Pointer->Pointer;
            if (overlapsCell || sameNonRefCountedHandle)
            {
                // Detach into a stack temporary before writing back so self-aliased cells/handles are never freed.
                NativeVariant moved;
                newValue.TransferTo(&moved);
                *dest = moved;
                hresult = OleAut.S_OK;
                return true;
            }
            int clearHr = OleAut.VariantClear(dest);
            if (clearHr != OleAut.S_OK)
            {
                hresult = clearHr;
                return false;
            }
            newValue.TransferTo(dest);
            hresult = OleAut.S_OK;
            return true;
        }

        if (targetType == VarType.Bstr && newValue.Type == VarType.Bstr)
        {
            bool selfCell = (nuint)(targetPtr - sourceAddr) < (nuint)sizeof(NativeVariant);
            nint oldBstr = *(nint*)targetPtr;
            nint movedBstr = newValue.TransferBstr();
            if (!selfCell && oldBstr != 0 && oldBstr != movedBstr)
            {
                OleAut.SysFreeString(oldBstr);
            }
            *(nint*)targetPtr = movedBstr;
            hresult = OleAut.S_OK;
            return true;
        }

        if (VarTypes.IsArray(targetType) && newValue.Type == targetType)
        {
            bool selfCell = (nuint)(targetPtr - sourceAddr) < (nuint)sizeof(NativeVariant);
            nint oldPsa = *(nint*)targetPtr;
            nint newPsa = newValue.Pointer->Pointer;
            if (!selfCell && oldPsa != 0 && oldPsa != newPsa)
            {
                int destroyHr = OleAut.SafeArrayDestroy(oldPsa);
                if (destroyHr != OleAut.S_OK)
                {
                    hresult = destroyHr;
                    return false;
                }
            }
            NativeVariant moved;
            newValue.TransferTo(&moved);
            *(nint*)targetPtr = moved.Pointer;
            hresult = OleAut.S_OK;
            return true;
        }

        if (VarTypes.IsObject(targetType) && newValue.Type == targetType)
        {
            // COM interface pointers are reference-counted: when targetPtr aliases newValue's own cell there is
            // only one reference (in-place no-release transfer), whereas a distinct target slot owns its own
            // reference that must be released when overwritten even if it points to the same COM object.
            bool selfCell = (nuint)(targetPtr - sourceAddr) < (nuint)sizeof(NativeVariant);
            nint oldObj = *(nint*)targetPtr;
            NativeVariant moved;
            newValue.TransferTo(&moved);
            *(nint*)targetPtr = moved.Pointer;
            if (!selfCell && oldObj != 0)
            {
                _ = OleAut.Release(oldObj);
            }
            hresult = OleAut.S_OK;
            return true;
        }

        return TryWriteBack(targetRef, newValue.Pointer, lcid, coerce, out hresult);
    }

    internal static int ScalarWidth(VarType type) => VarTypes.Base(type) switch
    {
        VarType.I1 or VarType.UI1 => 1,
        VarType.I2 or VarType.UI2 or VarType.Bool => 2,
        VarType.I4 or VarType.UI4 or VarType.R4 or VarType.Error or VarType.Int or VarType.UInt => 4,
        VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date => 8,
        VarType.Empty or VarType.Null => 0,
        _ => -1,
    };

    /// <summary>Byte width of the lvalue addressed by a <c>VT_BYREF | T</c> tag on Windows x64.</summary>
    internal static nuint ReferentWidth(VarType byRefType)
    {
        VarType referentType = byRefType & ~VarType.ByRef;
        if (VarTypes.IsArray(referentType))
        {
            return (nuint)sizeof(nint);
        }
        VarType baseType = VarTypes.Base(referentType);
        if (baseType == VarType.Variant)
        {
            return (nuint)sizeof(NativeVariant);
        }
        if (baseType == VarType.Decimal)
        {
            return (nuint)TargetDeclarations.WindowsX64.Decimal.Size;
        }
        if (baseType is VarType.Bstr or VarType.Dispatch or VarType.Unknown)
        {
            return (nuint)sizeof(nint);
        }
        int scalar = ScalarWidth(baseType);
        return scalar > 0 ? (nuint)scalar : 1;
    }
}
