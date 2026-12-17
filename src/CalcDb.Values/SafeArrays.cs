using CalcDb.Foundation;

namespace CalcDb.Values;

/// <summary>
/// SAFEARRAY creation and inspection through the documented public API (T-INT-40, FND-ARRAY). Bounds are given and
/// read in the API's dimension order (dimension 1 is the leftmost); the raw descriptor's reversed bound order is a
/// declaration fact (<see cref="SafeArrayLayout.BoundsInReverseOfApiOrder"/>) used only where the declaration check
/// has confirmed it.
/// </summary>
public static unsafe class SafeArrays
{
    /// <summary>Create an array of <paramref name="elementType"/> with (lower bound, count) per dimension, leftmost first.</summary>
    public static nint Create(VarType elementType, params ReadOnlySpan<(int Lower, int Count)> dimensions)
    {
        if (dimensions.Length == 0)
        {
            throw new ArgumentException("At least one dimension.", nameof(dimensions));
        }
        var bounds = stackalloc SafeArrayBound[dimensions.Length];
        for (int i = 0; i < dimensions.Length; i++)
        {
            if (dimensions[i].Count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(dimensions), "Counts are not negative.");
            }
            bounds[i] = new SafeArrayBound { Lower = dimensions[i].Lower, Count = (uint)dimensions[i].Count };
        }
        nint psa = OleAut.SafeArrayCreate((ushort)elementType, (uint)dimensions.Length, bounds);
        return psa != 0 ? psa : throw new AutomationServiceException("SafeArrayCreate", OleAut.E_OUTOFMEMORY);
    }

    /// <summary>The array's shape through the API: (lower, count) per dimension, leftmost first.</summary>
    public static (int Lower, int Count)[] Shape(nint psa)
    {
        if (psa == 0)
        {
            throw new ArgumentException("SAFEARRAY pointer is null.", nameof(psa));
        }
        uint dims = OleAut.SafeArrayGetDim(psa);
        if (dims == 0)
        {
            throw new ArgumentException("SAFEARRAY has zero dimensions.", nameof(psa));
        }
        var shape = new (int, int)[dims];
        for (uint d = 1; d <= dims; d++)
        {
            Check(OleAut.SafeArrayGetLBound(psa, d, out int lower));
            Check(OleAut.SafeArrayGetUBound(psa, d, out int upper));
            if (!TryComputeDimensionCount(lower, upper, out int count))
            {
                throw new OverflowException($"SAFEARRAY dimension {d} bounds [{lower}, {upper}] are out of Int32 element-count range.");
            }
            shape[d - 1] = (lower, count);
        }
        return shape;
    }

    /// <summary>
    /// Query the array's shape through the API without throwing on null pointers, zero dimensions, Automation errors,
    /// or overflowing/wrapped bounds (cElements &gt; Int32.MaxValue).
    /// </summary>
    public static bool TryGetShape(nint psa, out (int Lower, int Count)[] shape, out int hresult, out string? failure)
    {
        shape = [];
        hresult = OleAut.S_OK;
        failure = null;
        if (psa == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = "SAFEARRAY pointer is null.";
            return false;
        }
        uint dims = OleAut.SafeArrayGetDim(psa);
        if (dims == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = "SAFEARRAY has zero dimensions.";
            return false;
        }
        var result = new (int, int)[dims];
        for (uint d = 1; d <= dims; d++)
        {
            int hrL = OleAut.SafeArrayGetLBound(psa, d, out int lower);
            if (hrL != OleAut.S_OK)
            {
                hresult = hrL;
                failure = $"SafeArrayGetLBound failed for dimension {d} with {OleAut.Hr(hrL)}.";
                return false;
            }
            int hrU = OleAut.SafeArrayGetUBound(psa, d, out int upper);
            if (hrU != OleAut.S_OK)
            {
                hresult = hrU;
                failure = $"SafeArrayGetUBound failed for dimension {d} with {OleAut.Hr(hrU)}.";
                return false;
            }
            if (!TryComputeDimensionCount(lower, upper, out int count))
            {
                hresult = OleAut.DISP_E_OVERFLOW;
                failure = $"SAFEARRAY dimension {d} bounds [{lower}, {upper}] are out of Int32 element-count range.";
                return false;
            }
            result[d - 1] = (lower, count);
        }
        shape = result;
        return true;
    }

    internal static bool TryComputeDimensionCount(int lower, int upper, out int count)
    {
        long span = (long)upper - (long)lower + 1L;
        if (span < 0 || span > int.MaxValue)
        {
            count = 0;
            return false;
        }
        count = (int)span;
        return true;
    }

    /// <summary>The total element count, with checked arithmetic (an overflow is a refusal, not a wrap).</summary>
    public static long ElementCount((int Lower, int Count)[] shape)
    {
        if (shape.Length == 0)
        {
            return 0;
        }
        long total = 1;
        foreach ((_, int count) in shape)
        {
            if (count < 0)
            {
                throw new OverflowException($"SAFEARRAY dimension count {count} cannot be negative.");
            }
            total = checked(total * count);
        }
        return total;
    }

    /// <summary>The array's dimension count through SafeArrayGetDim.</summary>
    public static uint Dimensions(nint psa)
    {
        if (psa == 0)
        {
            throw new ArgumentException("SAFEARRAY pointer is null.", nameof(psa));
        }
        return OleAut.SafeArrayGetDim(psa);
    }

    /// <summary>The element at API indices (leftmost first), through SafeArrayPtrOfIndex.</summary>
    public static void* ElementPointer(nint psa, params ReadOnlySpan<int> indices)
    {
        // BUG-CRB-020: validate indices.Length against cDims before invoking SafeArrayPtrOfIndex
        // so a multi-dimensional SAFEARRAY never reads past the caller's indices buffer.
        uint dims = Dimensions(psa);
        if (dims == 0)
        {
            throw new ArgumentException("SAFEARRAY has zero dimensions.", nameof(psa));
        }
        if ((uint)indices.Length != dims)
        {
            throw new ArgumentException(
                $"SAFEARRAY has {dims} dimension(s), but {indices.Length} index value(s) were supplied.",
                nameof(indices));
        }
        fixed (int* p = indices)
        {
            void* element;
            Check(OleAut.SafeArrayPtrOfIndex(psa, p, &element));
            return element;
        }
    }

    public static VarType ElementType(nint psa)
    {
        Check(OleAut.SafeArrayGetVartype(psa, out ushort vt));
        return (VarType)vt;
    }

    private static void Check(int hr)
    {
        if (hr != OleAut.S_OK)
        {
            throw new AutomationServiceException("SAFEARRAY service", hr);
        }
    }

    /// <summary>
    /// Expected element byte stride on Windows x64 for a supported SAFEARRAY element <see cref="VarType"/>, or 0
    /// when the element type is invalid or unsupported for SAFEARRAY storage (BUG-CRB-103).
    /// </summary>
    public static uint ExpectedElementSize(VarType elementType)
    {
        if ((elementType & ~VarType.TypeMask) != 0)
        {
            return 0;
        }
        return elementType switch
        {
            VarType.I1 or VarType.UI1 => 1u,
            VarType.I2 or VarType.UI2 or VarType.Bool => 2u,
            VarType.I4 or VarType.UI4 or VarType.R4 or VarType.Error or VarType.Int or VarType.UInt => 4u,
            VarType.I8 or VarType.UI8 or VarType.R8 or VarType.Currency or VarType.Date => 8u,
            VarType.Bstr or VarType.Dispatch or VarType.Unknown => (uint)TargetDeclarations.WindowsX64.PointerSize,
            VarType.Decimal => (uint)TargetDeclarations.WindowsX64.Decimal.Size,
            VarType.Variant => (uint)TargetDeclarations.WindowsX64.Variant.ArrayStride,
            _ => 0u,
        };
    }

    /// <summary>
    /// Validate a SAFEARRAY descriptor's dimension count (<c>cDims &gt;= 1</c>), element stride
    /// (<c>SafeArrayGetElemsize</c>), declared <c>VARTYPE</c> (<c>SafeArrayGetVartype</c> when present or when
    /// <c>FADF_HAVEVARTYPE</c>/<c>FADF_HAVEIID</c>/typed feature flags are set), and bounds before reading or copying
    /// elements (BUG-CRB-103).
    /// </summary>
    internal static bool TryValidateDescriptor(
        nint psa,
        VarType expectedElement,
        out (int Lower, int Count)[] shape,
        out uint elementSize,
        out int hresult,
        out string? failure)
    {
        shape = [];
        elementSize = 0;
        hresult = OleAut.S_OK;
        failure = null;

        if (psa == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = "SAFEARRAY pointer is null.";
            return false;
        }
        uint expectedSize = ExpectedElementSize(expectedElement);
        if (expectedSize == 0)
        {
            hresult = OleAut.DISP_E_BADVARTYPE;
            failure = $"SAFEARRAY element type {expectedElement} has no supported element size.";
            return false;
        }
        if (OleAut.SafeArrayGetDim(psa) == 0)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = "SAFEARRAY has zero dimensions.";
            return false;
        }
        uint actualSize = OleAut.SafeArrayGetElemsize(psa);
        if (actualSize != expectedSize)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = $"SAFEARRAY element size {actualSize} does not match expected stride {expectedSize} for {expectedElement}.";
            return false;
        }
        if (!TryValidateVartype(psa, expectedElement, out hresult, out failure))
        {
            return false;
        }
        if (!TryGetShape(psa, out shape, out hresult, out failure))
        {
            return false;
        }
        elementSize = actualSize;
        return true;
    }

    internal static bool TryValidateVartype(nint psa, VarType expectedElement, out int hresult, out string? failure)
    {
        const ushort fadfRecord = 0x0020;
        const ushort fadfHaveIid = 0x0040;
        const ushort fadfHaveVartype = 0x0080;
        const ushort fadfBstr = 0x0100;
        const ushort fadfUnknown = 0x0200;
        const ushort fadfDispatch = 0x0400;
        const ushort fadfVariant = 0x0800;
        const ushort fadfTypedMask = fadfRecord | fadfHaveIid | fadfHaveVartype | fadfBstr | fadfUnknown | fadfDispatch | fadfVariant;

        ushort features = *(ushort*)((byte*)psa + TargetDeclarations.WindowsX64.SafeArray.FeaturesOffset);
        int vtHr = OleAut.SafeArrayGetVartype(psa, out ushort rawVt);
        if (vtHr == OleAut.S_OK)
        {
            if ((VarType)rawVt != expectedElement)
            {
                hresult = OleAut.E_INVALIDARG;
                failure = $"SAFEARRAY VARTYPE {(VarType)rawVt} does not match VARIANT element type {expectedElement}.";
                return false;
            }
            hresult = OleAut.S_OK;
            failure = null;
            return true;
        }
        bool requiresDeclaredType = expectedElement is VarType.Bstr or VarType.Unknown or VarType.Dispatch or VarType.Variant;
        if ((features & fadfTypedMask) != 0 || requiresDeclaredType)
        {
            hresult = OleAut.E_INVALIDARG;
            failure = requiresDeclaredType
                ? $"SAFEARRAY for {expectedElement} requires declared element type metadata (features=0x{features:X4}, SafeArrayGetVartype={OleAut.Hr(vtHr)})."
                : $"SAFEARRAY has typed feature flags 0x{features:X4} but SafeArrayGetVartype failed with {OleAut.Hr(vtHr)}.";
            return false;
        }
        hresult = OleAut.S_OK;
        failure = null;
        return true;
    }
}
